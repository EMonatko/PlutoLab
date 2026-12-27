using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PlutoLab.Core;

public sealed record ViewMarker(int Channel, double Hz, double LevelDb);
public sealed record Snapshot(
    DeviceCaps Caps, bool Running, bool TxAllowed, string LastError, AnalyzerSettings Analyzer, AcquisitionInfo? Info,
    double[]? FrequencyHz, double?[][]? LevelsDb, int[] PeakIndex, bool Overload, double AgeSeconds, bool Calibrated,
    double TxLoHz, double TxRateHz, GenChannel[] Channels, OutputState[] Outputs, SweepReport Sweep);

/// <summary>
/// Local protocol (current user only; named pipe on Windows, Unix socket elsewhere). One request line:
/// "SA &lt;scpi&gt;", "SG &lt;scpi&gt;", "SNAP" or "OFF". One reply line of JSON.
/// </summary>
public static class Ipc
{
    public const string DefaultName = "plutolab-instrument";
    public sealed record Reply(string? Data, string[] Errors);

    public static Snapshot Snapshot(Instrument i)
    {
        var d = i.Data;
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
            i.TxLoHz, i.TxRateHz, [.. i.Channels], [.. i.Outputs], i.SweepState);
    }

    public static async Task ServeAsync(Instrument instrument, CancellationToken ct, string name = DefaultName)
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
                try { await HandleAsync(instrument, pipe, ct); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
                finally { await pipe.DisposeAsync(); slots.Release(); }
            }, ct);
        }
    }

    private static async Task HandleAsync(Instrument instrument, Stream stream, CancellationToken ct)
    {
        var sa = new ScpiSession(instrument, ScpiPersonality.Analyzer);
        var sg = new ScpiSession(instrument, ScpiPersonality.Generator);
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, true) { AutoFlush = true };
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length > 4096) break;
            Reply reply;
            try
            {
                if (line == "SNAP") reply = new(JsonSerializer.Serialize(Snapshot(instrument)), []);
                else if (line == "OFF") { instrument.AllOff(); reply = new(null, []); }
                else if (line.Length > 3 && line[..3] is "SA " or "SG ")
                {
                    var session = line[0] == 'S' && line[1] == 'A' ? sa : sg;
                    var bytes = session.Execute(line[3..]);
                    var errors = new List<string>();
                    while (session.ErrorCount > 0) errors.Add(Encoding.ASCII.GetString(session.Execute("SYST:ERR?")!));
                    reply = new(bytes is null ? null : Encoding.Latin1.GetString(bytes), [.. errors]);
                }
                else reply = new(null, ["-113,\"Undefined request\""]);
            }
            catch (Exception e) when (e is not OperationCanceledException) { reply = new(null, [$"-200,\"{e.Message}\""]); }
            await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), ct);
        }
    }

    /// <summary>SCPI over TCP. Newline-terminated messages; only queries are answered.</summary>
    public static async Task ServeScpiAsync(Instrument instrument, ScpiPersonality personality, IPEndPoint endpoint,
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
                    try { await HandleScpiAsync(new ScpiSession(instrument, personality), client.GetStream(), ct); }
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

/// <summary>Panel-side client. One request at a time; reconnects on the next call after a failure.</summary>
public sealed class InstrumentClient(string name = Ipc.DefaultName) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public async Task<Ipc.Reply> SendAsync(string request, int timeoutMs = 30_000)
    {
        await _gate.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            if (_pipe is not { IsConnected: true })
            {
                _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await _pipe.ConnectAsync(2000, cts.Token);
                _reader = new StreamReader(_pipe, Encoding.UTF8, false, 65536, true);
                _writer = new StreamWriter(_pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            }
            await _writer!.WriteLineAsync(request.ReplaceLineEndings(" ").AsMemory(), cts.Token);
            var line = await _reader!.ReadLineAsync(cts.Token) ?? throw new IOException("Host closed the connection.");
            return JsonSerializer.Deserialize<Ipc.Reply>(line)!;
        }
        catch { if (_pipe is not null) await _pipe.DisposeAsync(); _pipe = null; throw; }
        finally { _gate.Release(); }
    }

    public async Task<Snapshot> SnapshotAsync() => JsonSerializer.Deserialize<Snapshot>((await SendAsync("SNAP")).Data!)!;

    public async ValueTask DisposeAsync() { if (_pipe is not null) await _pipe.DisposeAsync(); }
}
