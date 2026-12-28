using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.App.Services;
using PlutoLab.Core;
using PlutoLab.Core.SelfCalibration;

namespace PlutoLab.App.ViewModels;

/// <summary>The loopback self-calibration wizard. The run itself lives in the instrument host.</summary>
public sealed partial class SelfCalViewModel : ObservableObject
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ConnectionService _connection;
    private SelfCalConfig _config = new();
    private DeviceCaps? _caps;
    private DateTime _polled;
    private int _polledDone;
    private DateTime _started;

    [ObservableProperty] private string _deviceInfo = "No device.";
    [ObservableProperty] private string _diagram = "";
    [ObservableProperty] private int _txChannel = 1;
    [ObservableProperty] private int _rxChannel = 1;
    [ObservableProperty] private IReadOnlyList<int> _txChannels = [1];
    [ObservableProperty] private IReadOnlyList<int> _rxChannels = [1];
    [ObservableProperty] private string _cableLoss = "";
    [ObservableProperty] private int _averages = 8;
    [ObservableProperty] private int _fftSize = 4096;
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private int _warmUpSeconds;
    [ObservableProperty] private string _estimate = "";
    [ObservableProperty] private string _state = "Idle";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private string _results = "No result yet.";
    [ObservableProperty] private IReadOnlyList<string> _profiles = [];
    [ObservableProperty] private string? _selectedProfile;
    [ObservableProperty] private string _activeProfile = "none";
    [ObservableProperty] private IReadOnlyList<ValidationPoint> _points = [];

    public SelfCalViewModel(ConnectionService connection)
    {
        _connection = connection;
        EngineeringInputViewModel Field(string label, string tip, Quantity q, Limits limits,
            Func<SelfCalConfig, double> get, Func<SelfCalConfig, double, SelfCalConfig> set)
        {
            EngineeringInputViewModel? field = null;
            field = new(label, tip, q, v =>
            {
                _config = set(_config, v);
                field!.Update(v, limits);
                Confirmed = false;                 // a changed setup has to be confirmed again
                Describe();
                return Task.CompletedTask;
            });
            field.Update(get(_config), limits);
            return field;
        }
        var hz = new Limits(70e6, 6e9, 1, 1e6);
        var db = new Limits(0, 90, 0.25, 1);
        var gain = new Limits(-3, 71, 1, 1);
        Connection =
        [
            Field("External attenuator", "Fixed attenuator between TX and RX", Quantity.Decibel, new(0, 90, 0.1, 1), c => c.ExternalAttenDb, (c, v) => c with { ExternalAttenDb = v }),
        ];
        Sweeps =
        [
            Field("Start frequency", "First calibrated frequency", Quantity.Frequency, hz, c => c.StartHz, (c, v) => c with { StartHz = v }),
            Field("Stop frequency", "Last calibrated frequency", Quantity.Frequency, hz, c => c.StopHz, (c, v) => c with { StopHz = v }),
            Field("Frequency step", "Spacing of flatness points", Quantity.Frequency, new(1e3, 1e9, 1, 1e6), c => c.StepHz, (c, v) => c with { StepHz = v }),
            Field("RX gain from", "Lowest manual gain", Quantity.Decibel, gain, c => c.GainMinDb, (c, v) => c with { GainMinDb = v }),
            Field("RX gain to", "Highest manual gain", Quantity.Decibel, gain, c => c.GainMaxDb, (c, v) => c with { GainMaxDb = v }),
            Field("RX gain step", "Spacing of gain points", Quantity.Decibel, new(1, 40, 1, 1), c => c.GainStepDb, (c, v) => c with { GainStepDb = v }),
            Field("TX attenuation from", "Strongest output", Quantity.Decibel, db, c => c.AttenMinDb, (c, v) => c with { AttenMinDb = v }),
            Field("TX attenuation to", "Weakest output", Quantity.Decibel, db, c => c.AttenMaxDb, (c, v) => c with { AttenMaxDb = v }),
            Field("TX attenuation step", "Spacing of attenuation points", Quantity.Decibel, new(0.5, 40, 0.25, 1), c => c.AttenStepDb, (c, v) => c with { AttenStepDb = v }),
        ];
        Signal =
        [
            Field("Sample rate", "RX and TX sample rate", Quantity.Frequency, new(2_083_333, 61_440_000, 1, 1e6), c => c.SampleRateHz, (c, v) => c with { SampleRateHz = v }),
            Field("RF bandwidth", "Analog filter bandwidth", Quantity.Frequency, new(200e3, 56e6, 1, 1e6), c => c.BandwidthHz, (c, v) => c with { BandwidthHz = v }),
            Field("CW offset", "Keeps the tone away from DC", Quantity.Frequency, new(10e3, 10e6, 1, 100e3), c => c.OffsetHz, (c, v) => c with { OffsetHz = v }),
        ];
        Describe();
    }

    public IReadOnlyList<EngineeringInputViewModel> Connection { get; }
    public IReadOnlyList<EngineeringInputViewModel> Sweeps { get; }
    public IReadOnlyList<EngineeringInputViewModel> Signal { get; }
    public IReadOnlyList<int> FftSizes { get; } = [1024, 2048, 4096, 8192, 16384];

    partial void OnTxChannelChanged(int value) { Confirmed = false; Describe(); }
    partial void OnRxChannelChanged(int value) { Confirmed = false; Describe(); }
    partial void OnAveragesChanged(int value) => Describe();
    partial void OnFftSizeChanged(int value) => Describe();
    partial void OnCableLossChanged(string value) { Confirmed = false; }

    /// <summary>"MHz:dB; MHz:dB" as measured for the cable and connectors.</summary>
    public static CableLossPoint[] ParseCableLoss(string text) =>
        text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(item =>
            item.Split(':', StringSplitOptions.TrimEntries) is [var f, var l]
            && double.TryParse(f, NumberStyles.Float, Inv, out var mhz) && double.TryParse(l, NumberStyles.Float, Inv, out var db) && db >= 0
                ? new CableLossPoint(mhz * 1e6, db)
                : throw new FormatException($"Cable loss entry '{item}' is not MHz:dB.")).ToArray();

    private SelfCalConfig Current() => _config with
    {
        TxChannel = TxChannel, RxChannel = RxChannel, Averages = Averages, FftSize = FftSize, WarmUpSeconds = WarmUpSeconds,
        CableLoss = ParseCableLoss(CableLoss), OperatorConfirmed = Confirmed,
    };

    private void Describe()
    {
        Diagram = $"Pluto TX{TxChannel}  ──►  [ {_config.ExternalAttenDb.ToString("0.#", Inv)} dB fixed attenuator ]  ──►  SMA cable  ──►  RX{RxChannel}";
        try
        {
            var c = _config with { Averages = Averages, FftSize = FftSize };
            int n = SelfCalibrationService.Measurements(c);
            double s = n * (c.Averages * c.FftSize / c.SampleRateHz + (_caps?.Simulated == false ? 0.15 : 0.005));
            Estimate = $"About {n} measurements, roughly {Math.Max(1, Math.Ceiling(s))} s (more if ranges have to be overlapped).";
        }
        catch (ArgumentException e) { Estimate = e.Message; }
    }

    [RelayCommand]
    private async Task Start()
    {
        SelfCalConfig config;
        try { config = Current(); }
        catch (FormatException e) { _connection.Report(e.Message); return; }
        _started = DateTime.Now;
        await Send("START " + JsonSerializer.Serialize(config));
        Confirmed = false;
    }

    [RelayCommand] private Task Pause() => Send("PAUSE");
    [RelayCommand] private Task Resume() => Send("RESUME");
    [RelayCommand] private Task Abort() => Send("ABORT");
    [RelayCommand] private Task Activate() => SelectedProfile is { } id ? Send("ACTIVATE " + id) : Task.CompletedTask;
    [RelayCommand] private Task Rollback() => Send("ROLLBACK");

    [RelayCommand]
    private async Task Show()
    {
        if (SelectedProfile is not { } id) return;
        if (await _connection.SendAsync("CAL SHOW " + id) is { Length: > 0 } json && JsonSerializer.Deserialize<SelfCalProfile>(json) is { } p)
            Present(p);
    }

    private async Task Send(string request)
    {
        if (await _connection.SendAsync("CAL " + request) is { Length: > 0 } json) Apply(json);
    }

    /// <summary>Called from the shell's refresh loop while the page is visible or a run is active.</summary>
    public async Task Update(Snapshot s)
    {
        if (_caps != s.Caps)
        {
            _caps = s.Caps;
            TxChannels = Enumerable.Range(1, s.Caps.TxCount).ToArray();
            RxChannels = Enumerable.Range(1, s.Caps.RxCount).ToArray();
            (TxChannel, RxChannel) = (Math.Min(TxChannel, s.Caps.TxCount), Math.Min(RxChannel, s.Caps.RxCount));
            Describe();
        }
        if (DateTime.UtcNow - _polled < TimeSpan.FromMilliseconds(500)) return;
        _polled = DateTime.UtcNow;
        // Polled directly so a routine status read does not clear the message line.
        if (await _connection.QueryAsync("CAL STATUS") is { Length: > 0 } json) Apply(json);
    }

    private void Apply(string json)
    {
        var s = JsonSerializer.Deserialize<CalStatus>(json)!;
        State = s.State.ToString();
        IsActive = s.State is CalState.Running or CalState.Paused;
        IsPaused = s.State == CalState.Paused;
        Progress = s.Total > 0 ? 100.0 * s.Done / s.Total : 0;
        var left = IsActive && s.Done > 0 && _started != default
            ? $", about {Math.Ceiling((DateTime.Now - _started).TotalSeconds / s.Done * (s.Total - s.Done))} s left" : "";
        ProgressText = s.Total > 0 ? $"{s.Done}/{s.Total} measurements{left}" : "";
        Message = s.Message;
        Log = string.Join(Environment.NewLine, s.Log);
        if (_caps is { } caps)
            DeviceInfo = $"{caps.Model} · firmware {caps.Firmware} · {caps.RxCount}R{caps.TxCount}T · " +
                         (s.TemperatureC is { } t ? t.ToString("0.0", Inv) + " °C" : "temperature not available") +
                         (caps.Simulated ? " · SIMULATION" : "");
        if (!Profiles.SequenceEqual(s.Profiles))
        {
            var keep = SelectedProfile;
            Profiles = s.Profiles;
            SelectedProfile = keep is not null && s.Profiles.Contains(keep) ? keep : s.Profiles.FirstOrDefault();
        }
        ActiveProfile = s.ActiveProfile ?? "none";
        if (s.Result is { } r && (s.State == CalState.Completed && _polledDone != r.Created.GetHashCode()))
        {
            _polledDone = r.Created.GetHashCode();
            Present(r);
        }
    }

    private void Present(SelfCalProfile p)
    {
        var lines = p.Validation.Select(v => string.Create(Inv,
            $"{v.Category}: {(v.Passed ? "PASS" : "FAIL")}  max {v.MaxAbsDb:0.00} dB (uncorrected {v.MaxAbsUncorrectedDb:0.00}), mean {v.MeanDb:0.00}, std {v.StdDevDb:0.00}, limit {v.ToleranceDb:0.0}, failed {v.Failed}/{v.Points}"));
        var drift = p.CombinedDrift is { } d
            ? string.Create(Inv, $"Combined drift {d.DbPerKelvin:0.000} dB/K, valid {d.MinC:0.0}…{d.MaxC:0.0} °C")
            : "Temperature drift: not determined (the temperature changed too little).";
        Results = string.Join(Environment.NewLine,
        [
            $"{p.Id} · {p.ChannelMapping} · {(p.Simulated ? "SIMULATION" : "hardware")}",
            .. lines,
            string.Create(Inv, $"Repeatability {p.RepeatabilityDb:0.000} dB (std of the reference measurement)"),
            drift,
            p.Reference is { } m ? string.Create(Inv,
                $"Combined loopback at {Units.Hz(m.FrequencyHz)}: image {m.ImageDbc:0} dBc, carrier leakage {m.LeakageDbc:0} dBc, 2nd harmonic {m.HarmonicDbc:0} dBc, DC {m.DcDbfs:0} dBFS, noise/bin {m.NoiseDbfs:0} dBFS") : "",
            "Relative corrections only. Absolute dBm: not available without an independent reference.",
        ]);
        Points = p.ValidationPoints;
    }
}
