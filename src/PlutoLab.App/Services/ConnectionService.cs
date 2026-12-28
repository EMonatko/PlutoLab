using System.Text.Json;
using PlutoLab.Core;

namespace PlutoLab.App.Services;

public enum ConnectionKind { Simulated, Local, Remote }

public interface IClientFactory
{
    IInstrumentClient Create(ConnectionKind kind, string address, int port, string? token);
}

public sealed class ClientFactory : IClientFactory
{
    public IInstrumentClient Create(ConnectionKind kind, string address, int port, string? token) => kind switch
    {
        ConnectionKind.Local => new LocalInstrumentClient(),
        ConnectionKind.Remote => new RemoteInstrumentClient(address, port, token),
        _ => new SimulatedInstrumentClient(),
    };
}

/// <summary>The application's single connection. Every view model sends through here.</summary>
public sealed class ConnectionService(IClientFactory factory) : IAsyncDisposable
{
    private IInstrumentClient? _client;

    public string Description => _client?.Description ?? "Not connected";
    public string Message { get; private set; } = "";
    public event Action? MessageChanged;

    public async Task OpenAsync(ConnectionKind kind, string address = "127.0.0.1", int port = RemoteInstrumentClient.DefaultPort, string? token = null)
    {
        var old = _client;
        _client = factory.Create(kind, address, port, token);
        if (old is not null) await old.DisposeAsync();
        Report("");
    }

    /// <summary>Sends one request and reports the last error. Returns null on failure.</summary>
    public async Task<string?> SendAsync(string request)
    {
        if (_client is null) return null;
        try
        {
            var reply = await _client.SendAsync(request);
            if (reply.Errors.Length > 0) Report(reply.Errors[^1]);
            else if (!request.Contains('?')) Report("");
            return reply.Data;
        }
        catch (Exception e) { Report("Connection: " + e.Message); return null; }
    }

    /// <summary>A routine status read: errors are reported, success leaves the message line alone.</summary>
    public async Task<string?> QueryAsync(string request)
    {
        if (_client is null) return null;
        var reply = await _client.SendAsync(request);
        if (reply.Errors.Length > 0) Report(reply.Errors[^1]);
        return reply.Data;
    }

    public async Task<bool> AllOffAsync()
    {
        try
        {
            if (_client is null) throw new IOException("not connected");
            var reply = await _client.SendAsync("OFF");
            if (reply.Errors.Length > 0) throw new IOException(reply.Errors[^1]);
            Report("All RF off.");
            return true;
        }
        catch (Exception e) { Report("ALL RF OFF NOT CONFIRMED: " + e.Message); return false; }
    }

    /// <summary>Null snapshot: no device. Throws when the host cannot be reached.</summary>
    public Task<Snapshot?> SnapshotAsync(bool iq = false) => _client is null ? Task.FromResult<Snapshot?>(null) : _client.SnapshotAsync(iq: iq);

    public void Report(string message) { Message = message; MessageChanged?.Invoke(); }

    public async ValueTask DisposeAsync() { if (_client is not null) await _client.DisposeAsync(); }
}

/// <summary>Versioned settings. Only connection choices are stored, never RF state or the token.</summary>
public sealed record AppSettings(int Version = 1, ConnectionKind Kind = ConnectionKind.Simulated,
    string Address = "127.0.0.1", int Port = RemoteInstrumentClient.DefaultPort, string DeviceUri = "ip:192.168.2.1")
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlutoLab", "settings.json");

    public static AppSettings Load(string path)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) is { Version: 1 } s ? s : new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this));
    }
}
