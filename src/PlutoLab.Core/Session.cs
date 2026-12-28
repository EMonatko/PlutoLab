using System.Text;
using System.Text.Json;
using PlutoLab.Core.Diagnostics;
using PlutoLab.Core.SelfCalibration;

namespace PlutoLab.Core;

/// <summary>
/// The one owner of the hardware connection. A device factory is injected so Core stays independent of libiio.
/// Switching devices turns all output off and never restores it.
/// </summary>
public sealed class HardwareSession : IDisposable
{
    public const string Simulator = "sim";
    private readonly Func<string, IPlutoDevice> _open;
    private readonly bool _allowTx;
    private readonly object _gate = new();
    private Instrument? _current;

    public HardwareSession(Func<string, IPlutoDevice>? open = null, bool allowTx = false)
    {
        _open = open ?? (uri => throw new IOException($"No hardware driver available for '{uri}'."));
        _allowTx = allowTx;
    }

    public string Uri { get; private set; } = "";
    /// <summary>Where self-calibration profiles are kept; set before first use.</summary>
    public string CalibrationDirectory { get; set; } = CalibrationProfileRepository.DefaultDirectory;
    private SelfCalibrationService? _selfCal;
    public SelfCalibrationService SelfCalibration
    {
        get { lock (_gate) return _selfCal ??= new SelfCalibrationService(new CalibrationProfileRepository(CalibrationDirectory)); }
    }
    public StressRunner Diagnostics { get; } = new();
    public string DiagnosticsDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlutoLab", "stress-results");
    public bool Connected { get { lock (_gate) return _current is not null; } }
    public Instrument Current
    {
        get { lock (_gate) return _current ?? throw new InvalidOperationException("No device is connected."); }
    }

    public Instrument Connect(string uri)
    {
        uri = uri.Trim();
        if (uri != Simulator && !uri.StartsWith("ip:") && !uri.StartsWith("usb:"))
            throw new ArgumentException("Device must be 'sim', 'usb:...' or 'ip:address'.");
        lock (_gate)
        {
            EnsureFree();
            // Open the new device first: a failed connect leaves the old one untouched.
            var device = uri == Simulator ? new SimulatedPluto(new SimOptions { LoopbackLossDb = 20, Impairments = SimImpairments.Typical() }) : _open(uri);
            Disconnect();
            Uri = uri;
            return _current = new Instrument(device, _allowTx);
        }
    }

    private void EnsureFree()
    {
        if (_current?.ReservedBy is { } owner) throw new InvalidOperationException($"The instrument is reserved by {owner}.");
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            _current?.Dispose();
            _current = null;
            Uri = "";
        }
    }

    public void Dispose() => Disconnect();
}

/// <summary>One client's view of the session. Every transport (in-process, pipe, TCP) goes through this.</summary>
public sealed class RequestHandler
{
    private readonly HardwareSession _session;
    private readonly ScpiSession _sa, _sg;

    public RequestHandler(HardwareSession session)
    {
        _session = session;
        _sa = new ScpiSession(() => session.Current, ScpiPersonality.Analyzer);
        _sg = new ScpiSession(() => session.Current, ScpiPersonality.Generator);
    }

    /// <summary>"START {json}", "STATUS", "PAUSE", "RESUME", "ABORT", "ACTIVATE id", "ROLLBACK", "SHOW id".</summary>
    private string Calibrate(string request)
    {
        var cal = _session.SelfCalibration;
        int space = request.IndexOf(' ');
        var (verb, argument) = space < 0 ? (request, "") : (request[..space], request[(space + 1)..]);
        switch (verb)
        {
            case "START":
                cal.Start(_session.Current, JsonSerializer.Deserialize<SelfCalConfig>(argument) ?? throw new ArgumentException("Empty configuration."));
                break;
            case "PAUSE": cal.Pause(); break;
            case "RESUME": cal.Resume(); break;
            case "ABORT": cal.Abort(); break;
            case "ACTIVATE": cal.Repository.Activate(argument, _session.Current.Caps); break;
            case "ROLLBACK": cal.Repository.Rollback(); break;
            case "SHOW": return JsonSerializer.Serialize(cal.Repository.Load(argument) with { Raw = [] });
            case "STATUS": break;
            default: throw new ArgumentException("Unknown calibration request.");
        }
        double? temperature = null;
        try { temperature = _session.Current.TemperatureC; }
        catch (Exception e) when (e is InvalidOperationException or IOException) { }
        return JsonSerializer.Serialize(cal.Status() with { TemperatureC = temperature });
    }

    /// <summary>"START {json}", "STATUS", "PAUSE", "RESUME", "ABORT". Runs on the connected device under a reservation.</summary>
    private string Diagnose(string request)
    {
        var runner = _session.Diagnostics;
        int space = request.IndexOf(' ');
        var (verb, argument) = space < 0 ? (request, "") : (request[..space], request[(space + 1)..]);
        switch (verb)
        {
            case "START":
                var options = JsonSerializer.Deserialize<StressOptions>(argument) ?? throw new ArgumentException("Empty configuration.");
                var instrument = _session.Current;
                options.Check(instrument.Caps);
                var reservation = instrument.Reserve("diagnostics", options.Mode != StressMode.RxOnly);
                try
                {
                    // The reservation stays the owner: workloads get a view of it that closes nothing.
                    runner.Start(options, instrument.Caps, () => new GuardedDevice(reservation, true, false, new Counters()), false,
                        _session.DiagnosticsDirectory, instrument.Caps.Simulated ? "not used" : "host driver", "host", reservation.Dispose, reservation.Aborted);
                }
                catch { reservation.Dispose(); throw; }
                break;
            case "PAUSE": runner.Pause(); break;
            case "RESUME": runner.Resume(); break;
            case "ABORT": runner.Abort(); break;
            case "STATUS": break;
            default: throw new ArgumentException("Unknown diagnostics request.");
        }
        return JsonSerializer.Serialize(runner.Status());
    }

    public Ipc.Reply Handle(string line)
    {
        try
        {
            if (line is "SNAP" or "SNAP IQ")
            {
                if (!_session.Connected) return new(null, []);
                var instrument = _session.Current;
                var data = instrument.Data;                       // one frame for trace and marker
                var snapshot = Ipc.Snapshot(instrument, data) with { Markers = _sa.ReadMarkers(data) };
                if (line == "SNAP IQ" && data?.Iq is { } iq)
                    snapshot = snapshot with { Iq = iq.Select(c => c.SelectMany(z => new[] { (float)z.Real, (float)z.Imaginary }).ToArray()).ToArray() };
                return new(JsonSerializer.Serialize(snapshot), []);
            }
            if (line.StartsWith("CAL ", StringComparison.Ordinal)) return new(Calibrate(line[4..]), []);
            if (line.StartsWith("DIAG ", StringComparison.Ordinal)) return new(Diagnose(line[5..]), []);
            if (line == "OFF") { if (_session.Connected) _session.Current.AllOff(); return new(null, []); }
            if (line.StartsWith("CONNECT ", StringComparison.Ordinal)) { _session.Connect(line[8..]); return new(null, []); }
            if (line == "DISCONNECT") { _session.Disconnect(); return new(null, []); }
            if (line.Length > 3 && (line.StartsWith("SA ", StringComparison.Ordinal) || line.StartsWith("SG ", StringComparison.Ordinal)))
            {
                var scpi = line[1] == 'A' ? _sa : _sg;
                var bytes = scpi.Execute(line[3..]);
                var errors = new List<string>();
                while (scpi.ErrorCount > 0) errors.Add(Encoding.ASCII.GetString(scpi.Execute("SYST:ERR?")!));
                return new(bytes is null ? null : Encoding.Latin1.GetString(bytes), [.. errors]);
            }
            return new(null, ["-113,\"Undefined request\""]);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return new(null, [$"-200,\"{e.Message.Replace('"', '\'')}\""]); }
    }
}
