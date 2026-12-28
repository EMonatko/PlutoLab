using CommunityToolkit.Mvvm.ComponentModel;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

public enum DisplayMode { Spectrum, Waterfall, SpectrumWaterfall, ZeroSpan, IqTime, Constellation }

public sealed record DisplayModeChoice(DisplayMode Mode, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Newest row last. Min and Max are the colour scale.</summary>
public sealed record WaterfallFrame(double[] Axis, WaterfallRow[] Rows, double Min, double Max, string Palette, double Seconds);

public sealed partial class WaterfallViewModel : ObservableObject
{
    public static IReadOnlyList<string> PaletteNames { get; } = ["Viridis", "Turbo", "Inferno", "Grayscale"];
    private readonly WaterfallHistory _history = new();
    private string _unit = "dBFS";

    [ObservableProperty] private WaterfallFrame? _frame;
    [ObservableProperty] private string _palette = "Viridis";
    [ObservableProperty] private bool _autoScale = true;
    [ObservableProperty] private bool _paused;
    [ObservableProperty] private int _channel = 1;
    [ObservableProperty] private string _info = "";

    public WaterfallViewModel()
    {
        History = new("History", "How far back the waterfall reaches. At most 1000 rows are kept.", Quantity.Time,
            v => { _history.Duration = TimeSpan.FromSeconds(v); return Task.CompletedTask; });
        Min = new("Color minimum", "Level shown with the darkest color. Turn automatic scaling off to use it.", Quantity.Dbfs,
            v => { _min = v; AutoScale = false; return Task.CompletedTask; });
        Max = new("Color maximum", "Level shown with the brightest color.", Quantity.Dbfs,
            v => { _max = v; AutoScale = false; return Task.CompletedTask; });
        Refresh();
    }

    private double _min = -100, _max;
    public EngineeringInputViewModel History { get; }
    public EngineeringInputViewModel Min { get; }
    public EngineeringInputViewModel Max { get; }
    public int Rows => _history.Count;
    public IReadOnlyList<string> Palettes => PaletteNames;

    partial void OnPausedChanged(bool value) => _history.Paused = value;
    partial void OnChannelChanged(int value) { _history.Clear(); Publish(); }
    partial void OnPaletteChanged(string value) => Publish();
    partial void OnAutoScaleChanged(bool value) => Publish();

    public void Clear() { _history.Clear(); Publish(); }
    public string ToCsv() => _history.Count == 0 ? "" : _history.ToCsv(_unit);

    public void Add(Snapshot s)
    {
        if (s.LevelsDb is { } levels && s.FrequencyHz is { } axis && s.Analyzer.SpanHz > 0 && s.FrameId != 0)
        {
            _unit = s.Calibrated ? "dBm" : "dBFS";
            int c = Math.Clamp(Channel, 1, levels.Length);
            var a = s.Analyzer;
            var key = FormattableString.Invariant($"{a.CenterHz}|{a.SpanHz}|{a.RbwHz}|{a.VbwHz}|{a.Gain1Db}|{a.Gain2Db}|{a.TraceMode}|{a.Detector}|{a.Window}|{c}|{_unit}");
            var time = new DateTimeOffset(s.FrameId, TimeSpan.Zero);
            // Detected points move within their bucket from frame to frame; history needs one fixed axis.
            var fixedAxis = Enumerable.Range(0, axis.Length).Select(i => a.StartHz + a.SpanHz * i / Math.Max(1, axis.Length - 1)).ToArray();
            if (_history.Add(time, fixedAxis, levels[c - 1], key)) Publish();
        }
        Refresh();
    }

    private void Publish()
    {
        if (_history.Count == 0) { Frame = null; Info = ""; return; }
        var (min, max) = AutoScale ? _history.AutoRange() : (_min, Math.Max(_max, _min + 1));
        (_min, _max) = (min, max);
        var rows = _history.Rows.ToArray();
        Frame = new WaterfallFrame(_history.Axis, rows, min, max, Palette, _history.Duration.TotalSeconds);
        Info = $"RX{Channel} · {rows.Length} rows · {rows[0].Time.LocalDateTime:HH:mm:ss} – {rows[^1].Time.LocalDateTime:HH:mm:ss}"
               + (Paused ? " · PAUSED" : "");
    }

    private void Refresh()
    {
        History.Update(_history.Duration.TotalSeconds, new Limits(1, 3600, 1, 5));
        Min.Update(Math.Round(_min), new Limits(-250, 100, 1, 5));
        Max.Update(Math.Round(_max), new Limits(-250, 100, 1, 5));
    }
}
