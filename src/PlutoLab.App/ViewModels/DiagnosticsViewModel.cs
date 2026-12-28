using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.App.Services;
using PlutoLab.Core;
using PlutoLab.Core.Diagnostics;

namespace PlutoLab.App.ViewModels;

/// <summary>Starts and watches a stress run on the instrument host's device.</summary>
public sealed partial class DiagnosticsViewModel(ConnectionService connection) : ObservableObject
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private DateTime _polled;
    private string? _reportPath;

    [ObservableProperty] private StressMode _mode = StressMode.Simulation;
    [ObservableProperty] private string _profile = "smoke";
    [ObservableProperty] private decimal _duration;
    [ObservableProperty] private decimal _scale = 1;
    [ObservableProperty] private decimal _seed = 1;
    [ObservableProperty] private decimal _attenuation = 30;
    [ObservableProperty] private string _serial = "";
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _state = "Idle";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _results = "";
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private bool _hasReport;
    [ObservableProperty] private IReadOnlyList<StressSample> _history = [];

    public IReadOnlyList<StressMode> Modes { get; } = [StressMode.Simulation, StressMode.RxOnly, StressMode.Loopback];
    public IReadOnlyList<string> ProfileNames { get; } = [.. StressOptions.Profiles.Keys];
    public bool IsLoopback => Mode == StressMode.Loopback;

    partial void OnModeChanged(StressMode value) { Confirmed = false; OnPropertyChanged(nameof(IsLoopback)); }

    [RelayCommand]
    private async Task Start()
    {
        var options = new StressOptions
        {
            Mode = Mode, Profile = Profile, DurationSeconds = (double)Duration, IterationScale = (double)Scale, Seed = (int)Seed,
            ExternalAttenDb = (double)Attenuation, ExpectedSerial = Serial.Trim(), OperatorConfirmed = Confirmed,
        };
        await Send("START " + JsonSerializer.Serialize(options));
        Confirmed = false;
    }

    [RelayCommand] private Task Pause() => Send("PAUSE");
    [RelayCommand] private Task Resume() => Send("RESUME");
    [RelayCommand] private Task Abort() => Send("ABORT");
    [RelayCommand] private Task EmergencyStop() => connection.AllOffAsync();

    [RelayCommand]
    private void OpenReport()
    {
        if (_reportPath is null) return;
        if (File.Exists(_reportPath)) Process.Start(new ProcessStartInfo(_reportPath) { UseShellExecute = true });
        else connection.Report("The report is on the instrument host: " + _reportPath);
    }

    private async Task Send(string request)
    {
        if (await connection.SendAsync("DIAG " + request) is { Length: > 0 } json) Apply(json);
    }

    public async Task Update(Snapshot s)
    {
        if (DateTime.UtcNow - _polled < TimeSpan.FromSeconds(1)) return;
        _polled = DateTime.UtcNow;
        if (await connection.QueryAsync("DIAG STATUS") is { Length: > 0 } json) Apply(json);
    }

    private void Apply(string json)
    {
        var s = JsonSerializer.Deserialize<StressStatus>(json)!;
        State = s.State.ToString();
        IsActive = s.State is StressState.Running or StressState.Paused;
        IsPaused = s.State == StressState.Paused;
        Progress = s.Target > 0 ? Math.Min(100, 100.0 * s.Done / s.Target) : 0;
        var last = s.History.Length > 0 ? s.History[^1] : null;
        Summary = string.Create(Inv, $"{(s.Current.Length > 0 ? $"{s.Current}: {s.Done}/{s.Target} · " : "")}passed {s.Passed} · failed {s.Failed} · elapsed {s.ElapsedSeconds:0} s · at most {s.RemainingSeconds:0} s left") +
                  (last is null ? "" : string.Create(Inv, $"\nCPU {last.CpuPercent:0}% · memory {last.PrivateMb:0} MB · {last.SamplesPerSecond / 1e6:0.00} MS/s · {(last.TemperatureC is { } t ? t.ToString("0.0", Inv) + " °C" : "temperature n/a")} · failures {last.Failures}"));
        Results = string.Join('\n', s.Results.Select(r => $"{r.Verdict,-8} {r.Name}  {r.Done}/{r.Target}  failures {r.Failures}  " +
            string.Join(", ", r.Metrics.Select(m => string.Create(Inv, $"{m.Key} {m.Value:0.##}")))));
        Log = string.Join('\n', s.Log);
        History = s.History;
        _reportPath = s.ReportPath;
        HasReport = s.ReportPath is not null;
    }
}
