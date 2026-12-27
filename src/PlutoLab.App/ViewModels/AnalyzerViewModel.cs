using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using PlutoLab.App.Services;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

/// <summary>Plot data in the axis unit (Hz, or seconds in zero span). NaN is a gap.</summary>
public sealed record PlotFrame(double[] X, double[][] Traces, double Top, double PerDiv, string Unit, bool TimeAxis, double? MarkerX);

public sealed partial class AnalyzerViewModel : ObservableObject
{
    private readonly ConnectionService _connection;
    private readonly EngineeringInputViewModel _center, _span, _ref, _scale, _rbw, _vbw, _gain;
    private Snapshot? _last;
    private int _view;                          // 0 both, 1 RX1, 2 RX2
    private bool _delta;

    [ObservableProperty] private PlotFrame? _frame;
    [ObservableProperty] private string _markerText = "M1 —";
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
        Fields = [_center, _span, _ref, _scale, _rbw, _vbw, _gain];
        Actions =
        [
            new("Run", () => Sa("INIT:CONT ON")), new("Single", () => Sa("INIT")), new("Hold", () => Sa("INIT:CONT OFF")),
            new("Clear / write", () => Sa("TRAC:TYPE WRIT")), new("Max hold", () => Sa("TRAC:TYPE MAXH")),
            new("Average", () => Sa("TRAC:TYPE AVER")),
            new("RX1 / RX2 / both", () => { _view = (_view + 1) % 3; return Task.CompletedTask; }),
            new("Peak search", () => Marker("MAX")), new("Next peak", () => Marker("MAX:NEXT")),
            new("◀ Peak", () => Marker("MAX:LEFT")), new("Peak ▶", () => Marker("MAX:RIGH")),
            new("Delta on/off", async () => { _delta = !_delta; await Marker(_delta ? "MODE DELT" : "MODE POS"); }),
            new("Marker → center", () => Marker("CENT")),
        ];
    }

    public IReadOnlyList<EngineeringInputViewModel> Fields { get; }
    public IReadOnlyList<ActionViewModel> Actions { get; }

    private static string N(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    private Task Sa(string command) => _connection.SendAsync("SA " + command);
    private Task Marker(string what) => Sa("CALC:MARK1:" + what);

    public Task PlaceMarker(double hz) =>
        _last?.Analyzer.SpanHz > 0 ? Marker(FormattableString.Invariant($"X {hz:0}HZ")) : Task.CompletedTask;

    /// <summary>Left/right step one displayed bin.</summary>
    public Task StepMarker(int direction)
    {
        if (Frame is not { MarkerX: { } x, X.Length: > 1 } f) return Task.CompletedTask;
        return PlaceMarker(x + direction * (f.X[1] - f.X[0]));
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
        double? marker = null;
        if (s.Marker is { } m)
        {
            if (m.Delta) MarkerText = $"ΔM1  {Units.Hz(m.Hz)}   {m.LevelDb:0.00} dB";
            else { marker = m.Hz; MarkerText = $"M1  {Units.Hz(m.Hz)}   {m.LevelDb:0.00} {unit}"; }
        }
        else MarkerText = "M1 —";

        if (s.LevelsDb is { } levels && s.FrequencyHz is { } axis)
        {
            var shown = levels.Where((_, c) => _view == 0 || _view == c + 1 || levels.Length == 1)
                .Select(l => l.Select(v => v ?? double.NaN).ToArray()).ToArray();
            Frame = new PlotFrame(axis, shown, a.RefLevelDb, a.DbPerDiv, unit, a.SpanHz == 0, marker);
        }
        else Frame = null;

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
