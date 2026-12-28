using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using PlutoLab.App.Services;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

/// <summary>Plot data in the axis unit (Hz, or seconds in zero span). NaN is a gap.</summary>
public sealed record PlotFrame(double[] X, double[][] Traces, double Top, double PerDiv, string Unit, bool TimeAxis)
{
    /// <summary>RX channel (1-based) of each trace, so colours stay with their channel.</summary>
    public int[] Channels { get; init; } = [1];
    public PlotMarker[] Markers { get; init; } = [];
    public bool CursorLines { get; init; }
    /// <summary>Draw points only, on equal I/Q axes (constellation).</summary>
    public bool Points { get; init; }
    public PlotNote[] Notes { get; init; } = [];
}

public sealed record PlotNote(double X, double Y, string Text);

public sealed partial class AnalyzerViewModel : ObservableObject
{
    private readonly ConnectionService _connection;
    private readonly EngineeringInputViewModel _center, _span, _start, _stop, _points, _ref, _scale, _rbw, _vbw, _gain;
    private double _channelBandwidth = 1e6;
    private readonly Queue<long> _frames = new();
    private Snapshot? _last;
    private int _view;                          // 0 both, 1 RX1, 2 RX2
    private readonly HashSet<int> _hidden = [];
    private bool _refreshing;
    private (int n, double x)? _drag;
    private bool _dragging;

    [ObservableProperty] private PlotFrame? _frame;
    [ObservableProperty] private string _markerText = "M1 —";
    [ObservableProperty] private MarkerRowViewModel? _selectedRow;
    [ObservableProperty] private int _activeMarker = 1;
    [ObservableProperty] private int _activeChannel = 1;
    [ObservableProperty] private bool _cursorLines;
    [ObservableProperty] private DisplayModeChoice _display = Modes[0];
    [ObservableProperty] private bool _showPlot = true;
    [ObservableProperty] private bool _showWaterfall;
    private double _spanBeforeZero = 4e6;

    public static IReadOnlyList<DisplayModeChoice> Modes { get; } =
    [
        new(DisplayMode.Spectrum, "Spectrum"), new(DisplayMode.Waterfall, "Waterfall"),
        new(DisplayMode.SpectrumWaterfall, "Spectrum + waterfall"), new(DisplayMode.ZeroSpan, "Zero span"),
        new(DisplayMode.IqTime, "IQ time domain"), new(DisplayMode.Constellation, "IQ constellation"),
    ];
    public IReadOnlyList<DisplayModeChoice> DisplayModes => Modes;
    public WaterfallViewModel Waterfall { get; } = new();
    public bool NeedsIq => Display.Mode is DisplayMode.IqTime or DisplayMode.Constellation;

    partial void OnDisplayChanged(DisplayModeChoice? oldValue, DisplayModeChoice newValue)
    {
        ShowWaterfall = newValue.Mode is DisplayMode.Waterfall or DisplayMode.SpectrumWaterfall;
        ShowPlot = newValue.Mode != DisplayMode.Waterfall;
        if (newValue.Mode == DisplayMode.ZeroSpan && _last?.Analyzer.SpanHz > 0)
        {
            _spanBeforeZero = _last.Analyzer.SpanHz;
            _ = Sa("FREQ:SPAN 0");
        }
        else if (oldValue?.Mode == DisplayMode.ZeroSpan && _last?.Analyzer.SpanHz == 0)
            _ = Sa($"FREQ:SPAN {N(_spanBeforeZero)}");
    }

    /// <summary>Time or constellation view of the samples that made the current spectrum.</summary>
    private PlotFrame? IqFrame(Snapshot s)
    {
        if (s.Iq is not { Length: > 0 } all || s.Info is not { } info) return null;
        int channel = Math.Clamp(ActiveChannel, 1, all.Length);
        var iq = all[channel - 1];
        int n = iq.Length / 2;
        var i = Enumerable.Range(0, n).Select(k => (double)iq[2 * k]).ToArray();
        var q = Enumerable.Range(0, n).Select(k => (double)iq[2 * k + 1]).ToArray();
        double peak = Math.Max(0.001, i.Concat(q).Max(Math.Abs));
        double top = Math.Min(1, peak * 1.2), perDiv = top / 5;
        if (Display.Mode == DisplayMode.Constellation)
            return new PlotFrame(i, [q], 1.1, 0.22, $"Q (full scale), RX{channel}", false) { Channels = [channel], Points = true };
        int shown = Math.Min(n, 512);
        var t = Enumerable.Range(0, shown).Select(k => k / info.SampleRateHz).ToArray();
        return new PlotFrame(t, [i[..shown], q[..shown]], top, perDiv, $"I (yellow) / Q (blue), RX{channel}", true) { Channels = [1, 2] };
    }
    [ObservableProperty] private string _info = "No data — press Run or Single";

    public AnalyzerViewModel(ConnectionService connection)
    {
        _connection = connection;
        _center = new("Center", "Middle of the displayed frequency range.", Quantity.Frequency, v => Sa($"FREQ:CENT {N(v)}"));
        _span = new("Span", "Width of the displayed range. Zero span shows level against time at the center frequency.",
            Quantity.Frequency, v => Sa($"FREQ:SPAN {N(v)}"), "Zero span") { ManualDefault = 4e6 };
        _ref = new("Reference level", "Level at the top of the graph (display only; it does not change the receiver).",
            Quantity.Dbfs, v => Sa($"DISP:WIND:TRAC:Y:RLEV {N(v)}"));
        _scale = new("Scale per division", "Vertical size of one graph division.", Quantity.Decibel, v => Sa($"DISP:WIND:TRAC:Y:PDIV {N(v)}"));
        _rbw = new("RBW", "Resolution bandwidth. Auto uses span / 1000. The actual value depends on the FFT size.",
            Quantity.Frequency, v => Sa($"BAND {N(v)}"), "Auto");
        _vbw = new("VBW", "Video bandwidth: smooths the trace between acquisitions.", Quantity.Frequency, v => Sa($"BAND:VID {N(v)}"), "Off")
            { ManualDefault = 1e3 };
        _gain = new("RX gain", "Manual receiver gain, applied to every RX channel. The range depends on the frequency band.",
            Quantity.Decibel, async v =>
            {
                await Sa($"INP1:GAIN {N(v)}");
                if (_last?.Caps.RxCount > 1) await Sa($"INP2:GAIN {N(v)}");
            });
        _start = new("Start", "Left edge of the display.", Quantity.Frequency, v => Sa($"FREQ:STAR {N(v)}"));
        _stop = new("Stop", "Right edge of the display.", Quantity.Frequency, v => Sa($"FREQ:STOP {N(v)}"));
        _points = new("Display points", "Trace points sent to the screen and to TRACe:DATA?.", Quantity.Frequency, _ => Task.CompletedTask);
        ChannelBandwidth = new("Channel bandwidth", "Width integrated around the center frequency.", Quantity.Frequency,
            v => { _channelBandwidth = v; return Task.CompletedTask; });
        ChannelBandwidth.Update(_channelBandwidth, new Limits(1000, 100e6, 1, 100e3));
        Fields = [_center, _span, _start, _stop, _ref, _scale, _rbw, _vbw, _gain];
        Actions =
        [
            new("Run", () => Sa("INIT:CONT ON")), new("Single", () => Sa("INIT")), new("Hold", () => Sa("INIT:CONT OFF")),
            new("Clear / write", () => Sa("TRAC:TYPE WRIT")), new("Max hold", () => Sa("TRAC:TYPE MAXH")),
            new("Average", () => Sa("TRAC:TYPE AVER")),
            new("Min hold", () => Sa("TRAC:TYPE MINH")),
            new("RX1 / RX2 / both", () => { _view = (_view + 1) % 3; return Task.CompletedTask; }),
        ];
        MarkerActions =
        [
            new("Add", AddMarker),
            new("Delete", () => Marker("STAT OFF")),
            new("All off", () => Sa("CALC:MARK:AOFF")),
            new("Peak search", () => Marker("MAX")), new("Next peak", () => Marker("MAX:NEXT")),
            new("◀ Peak", () => Marker("MAX:LEFT")), new("Peak ▶", () => Marker("MAX:RIGH")),
            new("Delta on/off", () => Marker(Current?.RefHz is null ? "MODE DELT" : "MODE POS")),
            new("→ Center", () => Marker("CENT")), new("→ Ref level", () => Marker("RLEV")),
        ];
    }

    public IReadOnlyList<EngineeringInputViewModel> Fields { get; }
    public EngineeringInputViewModel Center => _center;
    public EngineeringInputViewModel Span => _span;
    public EngineeringInputViewModel Start => _start;
    public EngineeringInputViewModel Stop => _stop;
    public EngineeringInputViewModel RefLevel => _ref;
    public EngineeringInputViewModel Scale => _scale;
    public EngineeringInputViewModel Rbw => _rbw;
    public EngineeringInputViewModel Vbw => _vbw;
    public EngineeringInputViewModel Gain => _gain;
    public EngineeringInputViewModel ChannelBandwidth { get; }
    public IEnumerable<ActionViewModel> SweepActions => Actions.Where(a => a.Label is "Run" or "Single" or "Hold");
    public IEnumerable<ActionViewModel> TraceActions => Actions.Where(a => a.Label is "Clear / write" or "Max hold" or "Min hold" or "Average" or "RX1 / RX2 / both");

    public IReadOnlyList<string> Windows { get; } = ["Rectangular", "Hann", "Blackman-Harris", "Flat top"];
    public IReadOnlyList<string> Detectors { get; } = ["Positive peak", "Negative peak", "Sample", "RMS"];
    private static readonly string[] WindowCommands = ["RECT", "HANN", "BHAR", "FLAT"], DetectorCommands = ["POS", "NEG", "SAMP", "RMS"];
    [ObservableProperty] private int _windowIndex = 1;
    [ObservableProperty] private int _detectorIndex;
    [ObservableProperty] private string _sweepText = "—";
    [ObservableProperty] private string _calibrationText = "Uncalibrated: levels are dBFS";
    [ObservableProperty] private string _measurement = "";
    [ObservableProperty] private string _statusFlags = "";
    [ObservableProperty] private bool _hasWarning;

    partial void OnWindowIndexChanged(int value) { if (!_refreshing && value >= 0) _ = Sa("PLUT:WIND " + WindowCommands[value]); }
    partial void OnDetectorIndexChanged(int value) { if (!_refreshing && value >= 0) _ = Sa("DET " + DetectorCommands[value]); }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task MeasureChannelPower()
    {
        var text = await _connection.SendAsync("SA PLUT:MEAS:CHP? " + N(_channelBandwidth));
        var unit = "dBFS (not calibrated)";
        Measurement = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v < 9e37
            ? $"Channel power {v:0.00} {unit} in {Units.Hz(_channelBandwidth)}"
            : "Channel power is not valid: the channel is outside the span, or the input clips.";
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task MeasureOccupiedBandwidth()
    {
        var text = await _connection.SendAsync("SA PLUT:MEAS:OBW?");
        Measurement = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v < 9e37
            ? $"Occupied bandwidth (99 %) {Units.Hz(v)}" : "Occupied bandwidth is not valid for this trace.";
    }

    private void UpdateStatus(Snapshot s)
    {
        var a = s.Analyzer;
        _refreshing = true;
        WindowIndex = a.Window switch { WindowKind.Rectangular => 0, WindowKind.BlackmanHarris => 2, WindowKind.FlatTop => 3, _ => 1 };
        DetectorIndex = a.Detector switch { Detector.NegativePeak => 1, Detector.Sample => 2, Detector.Rms => 3, _ => 0 };
        _refreshing = false;
        _start.Update(a.StartHz, new Limits(Math.Max(0, s.Caps.LoMinHz - 25e6), a.StopHz - 1000, 1, _span.Value > 0 ? Math.Max(1, a.SpanHz / 10) : 1e6));
        _stop.Update(a.StopHz, new Limits(a.StartHz + 1000, s.Caps.LoMaxHz + 25e6, 1, Math.Max(1, a.SpanHz / 10)));

        // Acquisition rate: distinct frames seen in the last two seconds.
        long now = DateTime.UtcNow.Ticks;
        if (s.FrameId != 0 && (_frames.Count == 0 || _frames.Last() != s.FrameId)) _frames.Enqueue(s.FrameId);
        while (_frames.Count > 0 && now - _frames.Peek() > TimeSpan.TicksPerSecond * 2) _frames.Dequeue();
        SweepText = s.Info is { } i ? $"Sweep time {i.SweepMs:0} ms · FFT {i.FftSize} · {a.Points} points" : "Sweep time —";
        CalibrationText = s.Calibrated ? "Calibrated: levels are dBm at the profile's reference plane" : "Uncalibrated: levels are dBFS";

        var flags = new List<string>();
        if (s.Overload) flags.Add("ADC OVERLOAD / CLIPPING");
        if (s.Info is { Failed: > 0 } failed) flags.Add($"{failed.Failed} SWEEP SEGMENTS FAILED");
        if (s.Info is not null && s.AgeSeconds > 3) flags.Add("STALE");
        HasWarning = flags.Count > 0;
        if (s.Info is { } info)
        {
            flags.Add($"Sample rate {Units.Hz(info.SampleRateHz)}");
            flags.Add($"RBW {Units.Hz(info.EnbwHz)}");
            flags.Add($"{_frames.Count / 2.0:0.#} acquisitions/s");
        }
        flags.Add(s.Calibrated ? "CAL" : "UNCAL");
        StatusFlags = string.Join("  ·  ", flags);
    }
    public IReadOnlyList<ActionViewModel> Actions { get; }
    public IReadOnlyList<ActionViewModel> MarkerActions { get; }
    public ObservableCollection<MarkerRowViewModel> Markers { get; } = [];
    public ObservableCollection<int> ChannelNumbers { get; } = [1];
    private ViewMarker? Current => _last?.Markers?.FirstOrDefault(m => m.Number == ActiveMarker);

    private static string N(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    private Task Sa(string command) => _connection.SendAsync("SA " + command);
    private Task Marker(string what) => Sa($"CALC:MARK{ActiveMarker}:{what}");

    private async Task AddMarker()
    {
        var used = _last?.Markers?.Select(m => m.Number).ToHashSet() ?? [];
        int free = Enumerable.Range(1, 12).FirstOrDefault(n => !used.Contains(n));
        if (free == 0) { MarkerText = "All 12 markers are in use."; return; }
        int channel = ActiveChannel;
        ActiveMarker = free;
        _hidden.Remove(free);
        await Sa($"CALC:MARK{free}:TRAC {channel}");
        await Sa($"CALC:MARK{free}:STAT ON");
    }

    /// <summary>Moves the active marker to an axis position (Hz, or seconds in zero span).</summary>
    public Task PlaceMarker(double x) => Marker("X " + N(x));

    public void Select(int number) => ActiveMarker = number;

    /// <summary>Sends only the newest position while dragging, one command at a time.</summary>
    public async Task DragMarker(int number, double x)
    {
        _drag = (number, x);
        if (_dragging) return;
        _dragging = true;
        try
        {
            while (_drag is { } d)
            {
                _drag = null;
                await Sa($"CALC:MARK{d.n}:X {N(d.x)}");
            }
        }
        finally { _dragging = false; }
    }

    /// <summary>Left/right step one displayed point.</summary>
    public Task StepMarker(int direction)
    {
        if (Current is not { } m || Frame is not { X.Length: > 1 } f) return Task.CompletedTask;
        return PlaceMarker(f.X[Math.Clamp(m.Index + direction, 0, f.X.Length - 1)]);
    }

    partial void OnSelectedRowChanged(MarkerRowViewModel? value)
    {
        if (!_refreshing && value is not null) ActiveMarker = value.Number;
    }

    partial void OnActiveChannelChanged(int value)
    {
        if (!_refreshing && value > 0 && Current is { } m && m.Channel != value) _ = Marker($"TRAC {value}");
    }

    private void Show(int number, bool shown) { if (shown) _hidden.Remove(number); else _hidden.Add(number); }

    private void UpdateMarkers(Snapshot s, string unit)
    {
        var markers = s.Markers ?? [];
        bool zeroSpan = s.Analyzer.SpanHz == 0;
        string Position(double v) => zeroSpan ? $"{(v * 1000).ToString("0.###", CultureInfo.InvariantCulture)} ms" : Units.Hz(v);
        string Db(double? v) => v?.ToString("0.00", CultureInfo.InvariantCulture) ?? "gap";
        string Mode() => s.Analyzer.TraceMode switch { TraceMode.MaxHold => "Max hold", TraceMode.MinHold => "Min hold", TraceMode.Average => "Average", _ => "Clear/write" };

        _refreshing = true;
        while (ChannelNumbers.Count < s.Caps.RxCount) ChannelNumbers.Add(ChannelNumbers.Count + 1);
        while (ChannelNumbers.Count > s.Caps.RxCount) ChannelNumbers.RemoveAt(ChannelNumbers.Count - 1);
        for (int i = Markers.Count - 1; i >= 0; i--)
            if (markers.All(m => m.Number != Markers[i].Number)) Markers.RemoveAt(i);
        foreach (var m in markers)
        {
            var row = Markers.FirstOrDefault(r => r.Number == m.Number);
            if (row is null)
                Markers.Insert(Markers.Count(r => r.Number < m.Number), row = new MarkerRowViewModel(m.Number, Show) { IsShown = !_hidden.Contains(m.Number) });
            row.Trace = $"RX{m.Channel} · {Mode()}" + (_view != 0 && _view != m.Channel && s.Caps.RxCount > 1 ? " (not displayed)" : "");
            row.Frequency = Position(m.Hz) + (m.InView ? "" : " (off screen)");
            row.Level = !m.InView ? "—" : $"{Db(m.LevelDb)} {unit}";
            row.Delta = m.RefHz is { } r ? $"Δ {Position(m.Hz - r)}  {Db(m.LevelDb - m.RefLevelDb)} dB" : "";
        }
        SelectedRow = Markers.FirstOrDefault(r => r.Number == ActiveMarker);
        if (Current is { } c && ChannelNumbers.Contains(c.Channel)) ActiveChannel = c.Channel;
        if (ActiveChannel < 1 || ActiveChannel > s.Caps.RxCount) ActiveChannel = 1;
        _refreshing = false;

        var active = Markers.FirstOrDefault(r => r.Number == ActiveMarker);
        MarkerText = active is null ? $"M{ActiveMarker} —"
            : active.Delta.Length > 0 ? $"Δ{active.Name}  {active.Delta[2..]}"
            : $"{active.Name}  {active.Frequency}   {active.Level}";
    }

    private PlotMarker[] PlotMarkers(Snapshot s, double[] x, double[][] traces, int[] channels, string unit)
    {
        var list = new List<PlotMarker>();
        foreach (var m in s.Markers ?? [])
        {
            int t = Array.IndexOf(channels, m.Channel);
            if (t < 0 || _hidden.Contains(m.Number)) continue;
            void Add(int index, string label, bool reference)
            {
                if (index >= x.Length || !double.IsFinite(traces[t][index])) return;
                list.Add(new PlotMarker(m.Number, m.Channel, x[index], traces[t][index], label, m.Number == ActiveMarker, reference));
            }
            var row = Markers.First(r => r.Number == m.Number);
            if (m.RefIndex is { } ri) Add(ri, $"M{m.Number} ref", true);
            if (m.InView)
                Add(m.Index, $"M{m.Number} RX{m.Channel}  {row.Frequency}\n" + (row.Delta.Length > 0 ? row.Delta : row.Level), false);
        }
        return [.. list];
    }

    public void Update(Snapshot s)
    {
        _last = s;
        var a = s.Analyzer;
        var info = s.Info;
        _center.Update(a.CenterHz, InstrumentLimits.Center(s.Caps, a.SpanHz));
        _span.Update(a.SpanHz, InstrumentLimits.Span(s.Caps, a.SpanHz));
        _ref.Update(a.RefLevelDb, InstrumentLimits.RefLevel(a.DbPerDiv));
        _scale.Update(a.DbPerDiv, InstrumentLimits.Scale());
        _rbw.ManualDefault = info?.EnbwHz ?? 1e3;
        _rbw.Update(a.RbwHz, InstrumentLimits.Rbw(info?.SampleRateHz, info?.Swept ?? false, a.RbwHz),
            info is null ? "" : "Actual " + Units.Hz(info.EnbwHz));
        _vbw.Update(a.VbwHz, InstrumentLimits.Vbw(a.VbwHz));
        _gain.Update(a.Gain1Db, InstrumentLimits.RxGain(s.Caps));

        string unit = s.Calibrated ? "dBm (cal)" : "dBFS";
        UpdateStatus(s);
        UpdateMarkers(s, s.Calibrated ? "dBm" : "dBFS");

        if (s.LevelsDb is { } levels && s.FrequencyHz is { } axis)
        {
            var channels = Enumerable.Range(1, levels.Length).Where(c => _view == 0 || _view == c || levels.Length == 1).ToArray();
            var shown = channels.Select(c => levels[c - 1].Select(v => v ?? double.NaN).ToArray()).ToArray();
            Frame = new PlotFrame(axis, shown, a.RefLevelDb, a.DbPerDiv, unit, a.SpanHz == 0)
            {
                Channels = channels, CursorLines = CursorLines,
                Markers = PlotMarkers(s, axis, shown, channels, s.Calibrated ? "dBm" : "dBFS"),
            };
        }
        else Frame = null;
        if (NeedsIq)
        {
            Frame = IqFrame(s);
            if (Frame is null) MarkerText = "IQ samples need one direct acquisition (not a stitched sweep).";
        }
        Waterfall.Add(s);

        Info = s.LastError.Length > 0 ? s.LastError
            : s.Info is not { } i ? "No data — press Run or Single"
            : $"RBW {Units.Hz(i.EnbwHz)} · rate {Units.Hz(i.SampleRateHz)} · FFT {i.FftSize} · " +
              (i.Swept ? $"SWEPT {i.Segments} segments ({i.Failed} failed)" : "simultaneous") +
              $" · {i.SweepMs:0} ms" + (s.Overload ? " · OVERLOAD" : "") + (s.AgeSeconds > 3 ? " · STALE" : "");
    }

    public string ToCsv()
    {
        if (_last is not { LevelsDb: { } levels, FrequencyHz: { } f } s) return "";
        var b = new StringBuilder();
        b.AppendLine($"# device={s.Caps.Model}").AppendLine($"# simulated={s.Caps.Simulated}").AppendLine($"# calibrated={s.Calibrated}")
         .AppendLine(FormattableString.Invariant($"# center_hz={s.Analyzer.CenterHz}")).AppendLine(FormattableString.Invariant($"# span_hz={s.Analyzer.SpanHz}"));
        b.AppendLine((s.Analyzer.SpanHz == 0 ? "time_s," : "frequency_hz,") + string.Join(",", levels.Select((_, c) => $"rx{c + 1}")));
        for (int i = 0; i < f.Length; i++)
            b.AppendLine(f[i].ToString("0.#########", CultureInfo.InvariantCulture) + "," +
                         string.Join(",", levels.Select(l => l[i]?.ToString(CultureInfo.InvariantCulture) ?? "")));
        return b.ToString();
    }
}
