using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PlutoLab.Core;

/// <summary>What a UI or script needs from an instrument, wherever it runs.</summary>
public interface IInstrumentClient : IAsyncDisposable
{
    string Description { get; }
    Task<Ipc.Reply> SendAsync(string request, CancellationToken ct = default);
}

public static class InstrumentClientExtensions
{
    /// <summary>Null when the host is reachable but no device is connected.</summary>
    public static async Task<Snapshot?> SnapshotAsync(this IInstrumentClient client, CancellationToken ct = default, bool iq = false)
    {
        var r = await client.SendAsync(iq ? "SNAP IQ" : "SNAP", ct);
        if (r.Errors.Length > 0) throw new IOException(r.Errors[0]);
        return r.Data is null ? null : JsonSerializer.Deserialize<Snapshot>(r.Data);
    }
}

/// <summary>Simulator inside this process. It can never open hardware.</summary>
public sealed class SimulatedInstrumentClient : IInstrumentClient
{
    private readonly HardwareSession _session = new();
    private readonly RequestHandler _handler;
    private readonly SemaphoreSlim _gate = new(1);

    public SimulatedInstrumentClient()
    {
        _session.Connect(HardwareSession.Simulator);
        _handler = new RequestHandler(_session);
    }

    public string Description => "Simulation (in this application)";

    public async Task<Ipc.Reply> SendAsync(string request, CancellationToken ct = default)
    {
        if (request.StartsWith("CONNECT ", StringComparison.Ordinal) && request[8..].Trim() != HardwareSession.Simulator)
            return new(null, ["-200,\"Hardware needs a local or remote host\""]);
        // All RF Off must not queue behind a long acquisition.
        if (request == "OFF") return await Task.Run(() => _handler.Handle(request), ct);
        await _gate.WaitAsync(ct);
        try { return await Task.Run(() => _handler.Handle(request), ct); }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync() { _session.Dispose(); return ValueTask.CompletedTask; }
}

/// <summary>Line protocol over a stream. One request at a time; reconnects on the next call after a failure.</summary>
public abstract class StreamInstrumentClient : IInstrumentClient
{
    private readonly SemaphoreSlim _gate = new(1);
    private Stream? _stream;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public abstract string Description { get; }
    protected abstract Task<Stream> OpenAsync(CancellationToken ct);
    protected virtual string? Token => null;

    public async Task<Ipc.Reply> SendAsync(string request, CancellationToken ct = default)
    {
        // All RF Off uses its own connection so it never waits for another request.
        if (request == "OFF")
        {
            await using var urgent = Clone();
            return await urgent.ExchangeAsync(request, ct);
        }
        return await ExchangeAsync(request, ct);
    }

    protected abstract StreamInstrumentClient Clone();

    private async Task<Ipc.Reply> ExchangeAsync(string request, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        await _gate.WaitAsync(cts.Token);
        try
        {
            if (_stream is null)
            {
                _stream = await OpenAsync(cts.Token);
                _reader = new StreamReader(_stream, Encoding.UTF8, false, 65536, true);
                _writer = new StreamWriter(_stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                if (Token is { } token)
                {
                    var auth = await RoundTripAsync("AUTH " + token, cts.Token);
                    if (auth.Errors.Length > 0) throw new UnauthorizedAccessException("The host rejected the token.");
                }
            }
            return await RoundTripAsync(request, cts.Token);
        }
        catch { await CloseAsync(); throw; }
        finally { _gate.Release(); }
    }

    private async Task<Ipc.Reply> RoundTripAsync(string request, CancellationToken ct)
    {
        await _writer!.WriteLineAsync(request.ReplaceLineEndings(" ").AsMemory(), ct);
        var line = await _reader!.ReadLineAsync(ct) ?? throw new IOException("Host closed the connection.");
        return JsonSerializer.Deserialize<Ipc.Reply>(line)!;
    }

    private async Task CloseAsync()
    {
        if (_stream is not null) await _stream.DisposeAsync();
        _stream = null;
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}

/// <summary>Host on this PC, over the current-user pipe (Unix socket on Linux).</summary>
public sealed class LocalInstrumentClient(string name = Ipc.DefaultName) : StreamInstrumentClient
{
    public override string Description => "Local host";
    protected override StreamInstrumentClient Clone() => new LocalInstrumentClient(name);

    protected override async Task<Stream> OpenAsync(CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(2000, ct); }
        catch { await pipe.DisposeAsync(); throw; }
        return pipe;
    }
}

/// <summary>Host on another PC, over TCP.</summary>
public sealed class RemoteInstrumentClient(string address, int port, string? token) : StreamInstrumentClient
{
    public const int DefaultPort = 5027;
    public override string Description => $"Remote host {address}:{port}";
    protected override string? Token => string.IsNullOrEmpty(token) ? null : token;
    protected override StreamInstrumentClient Clone() => new RemoteInstrumentClient(address, port, token);

    protected override async Task<Stream> OpenAsync(CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(3000);
            await tcp.ConnectAsync(address, port, timeout.Token);
        }
        catch { tcp.Dispose(); throw; }
        return tcp.GetStream();                       // the stream owns the socket
    }
}
