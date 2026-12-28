using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PlutoLab.Core;

/// <summary>
/// A marker read from the same frame as the trace. Index is the displayed point; Hz is seconds in zero span.
/// RefHz is set for a delta marker. A level is null where the trace has a gap.
/// </summary>
public sealed record ViewMarker(int Number, int Channel, int Index, double Hz, double? LevelDb, bool InView,
    double? RefHz = null, int? RefIndex = null, double? RefLevelDb = null);
public sealed record Snapshot(
    DeviceCaps Caps, bool Running, bool TxAllowed, string LastError, AnalyzerSettings Analyzer, AcquisitionInfo? Info,
    double[]? FrequencyHz, double?[][]? LevelsDb, int[] PeakIndex, bool Overload, double AgeSeconds, bool Calibrated,
    double TxLoHz, double TxRateHz, GenChannel[] Channels, OutputState[] Outputs, SweepReport Sweep, ViewMarker[]? Markers = null)
{
    public long FrameId { get; init; }
    /// <summary>I,Q pairs per channel; only sent when asked for with "SNAP IQ".</summary>
    public float[][]? Iq { get; init; }
}

/// <summary>
/// Local protocol (current user only; named pipe on Windows, Unix socket elsewhere). One request line:
/// "SA &lt;scpi&gt;", "SG &lt;scpi&gt;", "SNAP", "OFF", "CONNECT &lt;sim|uri&gt;" or "DISCONNECT". One reply line of JSON.
/// </summary>
public static class Ipc
{
    public const string DefaultName = "plutolab-instrument";
    public sealed record Reply(string? Data, string[] Errors);

    public static Snapshot Snapshot(Instrument i) => Snapshot(i, i.Data);

    public static Snapshot Snapshot(Instrument i, AnalyzerData? d)
    {
        double[]? f = null;
        double?[][]? levels = null;
        var peaks = new List<int>();
        bool calibrated = false;
        if (d is not null)
        {
            var s = i.Analyzer;
            var shown = d.Traces.Select(t => Trace.Detect(t!, s.Points, s.Detector)).ToArray();
            f = shown[0].FrequencyHz;
            levels = shown.Select((t, c) => Enumerable.Range(0, t.Length).Select(k =>
            {
                if (double.IsNaN(t.Power[k])) return (double?)null;
                var cal = s.SpanHz > 0 ? i.Calibration?.Lookup(i.Caps, $"RX{c + 1}", t.FrequencyHz[k], c == 0 ? s.Gain1Db : s.Gain2Db, DateTimeOffset.UtcNow).Db : null;
                calibrated |= c == 0 && cal is not null;
                return Math.Round(t.LevelDb(k) + (cal ?? 0), 2);
            }).ToArray()).ToArray();
            peaks.AddRange(shown.Select(Markers.Peak));
        }
        return new Snapshot(i.Caps, i.Running, i.TxAllowed, i.LastError, i.Analyzer, d?.Info, f, levels, [.. peaks],
            d?.Overload ?? false, d is null ? -1 : (DateTimeOffset.UtcNow - d.Time).TotalSeconds, calibrated,
            i.TxLoHz, i.TxRateHz, [.. i.Channels], [.. i.Outputs], i.SweepState) { FrameId = d?.Time.UtcTicks ?? 0 };
    }

    public static async Task ServeAsync(HardwareSession session, CancellationToken ct, string name = DefaultName)
    {
        var slots = new SemaphoreSlim(8);
        while (!ct.IsCancellationRequested)
        {
            await slots.WaitAsync(ct);
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(ct); }
            catch { await pipe.DisposeAsync(); throw; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(session, pipe, null, ct); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
                finally { await pipe.DisposeAsync(); slots.Release(); }
            }, ct);
        }
    }

    /// <summary>
    /// The same protocol over TCP for a second PC. When a token is set the first line must be "AUTH token".
    /// Traffic is not encrypted: use only on a trusted network.
    /// </summary>
    public static async Task ServeTcpAsync(HardwareSession session, IPEndPoint endpoint, string? token,
        CancellationToken ct, Action<int>? listening = null)
    {
        if (!IPAddress.IsLoopback(endpoint.Address) && (token is null || token.Length < 8))
            throw new ArgumentException("Network access needs a token of at least 8 characters.");
        var listener = new TcpListener(endpoint);
        listener.Start(8);
        listening?.Invoke(((IPEndPoint)listener.LocalEndpoint).Port);
        var slots = new SemaphoreSlim(8);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await HandleAsync(session, client.GetStream(), token, ct); }
                    catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
                    finally { client.Dispose(); slots.Release(); }
                }, ct);
            }
        }
        finally { listener.Stop(); }
    }

    private static async Task HandleAsync(HardwareSession session, Stream stream, string? token, CancellationToken ct)
    {
        var handler = new RequestHandler(session);
        bool authorised = token is null;
        var reader = new BoundedLines(stream, 16 * 1024);
        using var login = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!authorised) login.CancelAfter(TimeSpan.FromSeconds(10));      // unauthenticated clients cannot hold a slot
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, true) { AutoFlush = true };
        while (await reader.ReadAsync(authorised ? ct : login.Token) is { } line)
        {
            if (line.Length > 4096) break;
            Reply reply;
            if (line.StartsWith("AUTH ", StringComparison.Ordinal))
            {
                authorised = token is null || System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(line[5..]), Encoding.UTF8.GetBytes(token));
                reply = authorised ? new(null, []) : new(null, ["-203,\"Command protected\""]);
                if (!authorised) await Task.Delay(1000, ct);                  // slows guessing
            }
            else reply = authorised ? handler.Handle(line) : new(null, ["-203,\"Command protected\""]);
            await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), ct);
        }
    }

    /// <summary>Lines of at most <paramref name="max"/> bytes; a longer one ends the stream instead of being buffered.</summary>
    private sealed class BoundedLines(Stream stream, int max)
    {
        private readonly byte[] _buffer = new byte[max];
        private int _count;

        public async Task<string?> ReadAsync(CancellationToken ct)
        {
            while (true)
            {
                int end = Array.IndexOf(_buffer, (byte)'\n', 0, _count);
                if (end >= 0)
                {
                    var line = Encoding.UTF8.GetString(_buffer, 0, end).TrimEnd('\r').TrimStart('\uFEFF');
                    _count -= end + 1;
                    Array.Copy(_buffer, end + 1, _buffer, 0, _count);
                    return line;
                }
                if (_count == _buffer.Length) return null;
                int n = await stream.ReadAsync(_buffer.AsMemory(_count), ct);
                if (n == 0) return null;
                _count += n;
            }
        }
    }

    /// <summary>SCPI over TCP. Newline-terminated messages; only queries are answered.</summary>
    public static async Task ServeScpiAsync(HardwareSession hardware, ScpiPersonality personality, IPEndPoint endpoint,
        CancellationToken ct, Action<int>? listening = null)
    {
        var listener = new TcpListener(endpoint);
        listener.Start(8);
        listening?.Invoke(((IPEndPoint)listener.LocalEndpoint).Port);
        var slots = new SemaphoreSlim(8);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { await HandleScpiAsync(new ScpiSession(() => hardware.Current, personality), client.GetStream(), ct); }
                    catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
                    finally { client.Dispose(); slots.Release(); }
                }, ct);
            }
        }
        finally { listener.Stop(); }
    }

    private static async Task HandleScpiAsync(ScpiSession session, NetworkStream s, CancellationToken ct)
    {
        var buffer = new byte[1024];
        var line = new List<byte>();
        bool overflow = false;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromMinutes(10));
            int n = await s.ReadAsync(buffer, idle.Token);
            if (n == 0) return;
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Count < 4096) line.Add(buffer[i]); else overflow = true;
                    continue;
                }
                var text = Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\r');
                line.Clear();
                if (overflow) { session.PushError(-223, "Too much data"); overflow = false; continue; }
                var reply = session.Execute(text);
                if (reply is null) continue;
                await s.WriteAsync(reply, ct);
                await s.WriteAsync("\n"u8.ToArray(), ct);
            }
        }
    }
}
