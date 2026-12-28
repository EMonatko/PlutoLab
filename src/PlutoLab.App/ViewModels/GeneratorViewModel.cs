using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.App.Services;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

public enum PreviewMode { Spectrum, Time, Envelope, IqSamples, Constellation }

/// <summary>One titled set of inputs, shown only for the waveforms it applies to.</summary>
public sealed partial class InputGroupViewModel(string title, string note, Func<string, bool> applies, params EngineeringInputViewModel[] fields) : ObservableObject
{
    public string Title { get; } = title;
    public string Note { get; } = note;
    public bool HasNote => Note.Length > 0;
    public IReadOnlyList<EngineeringInputViewModel> Fields { get; } = fields;
    [ObservableProperty] private bool _isVisible;
    public void Show(string kind) => IsVisible = applies(kind);
}

public sealed partial class ChannelViewModel : ObservableObject
{
    public static IReadOnlyList<string> AllKinds { get; } =
        ["CW", "TTONE", "AM", "FM", "PM", "PULSE", "BPSK", "QPSK", "PSK8", "QAM16", "QAM64", "QAM256", "FSK", "GFSK", "MTONE", "CHIRP", "NOISE", "ARB"];

    private readonly ConnectionService _connection;
    private readonly int _n;
    private readonly EngineeringInputViewModel _frequency, _offset, _amplitude, _atten, _phase, _spacing, _tone2, _tone2Phase,
        _rate, _depth, _deviation, _phaseDev, _width, _period, _prf, _duty, _delay, _symbolRate, _rollOff, _bandwidth,
        _sweepStart, _sweepStop, _sweepPoints, _sweepDwell;
    private Snapshot? _last;
    private Complex[]? _arbitrary;
    private string _key = "";
    private bool _updating;
    private double _start = 2.4e9, _stop = 2.41e9, _points = 11, _dwell = 0.1;

    [ObservableProperty] private string _state = "OFF";
    [ObservableProperty] private string _enableText = "";
    [ObservableProperty] private bool _canEnable;
    [ObservableProperty] private bool _isOn;
    [ObservableProperty] private string? _kind;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _warning = "";
    [ObservableProperty] private PlotFrame? _preview;
    [ObservableProperty] private PreviewMode _previewMode;
    [ObservableProperty] private bool _sweepLog;
    [ObservableProperty] private bool _sweepDown;
    [ObservableProperty] private string _sweepStatus = "";

    public ChannelViewModel(ConnectionService connection, int n)
    {
        (_connection, _n) = (connection, n);
        EngineeringInputViewModel Send(string label, string tip, Quantity q, string command) => new(label, tip, q, v => Sg($"{command} {N(v)}"));
        EngineeringInputViewModel Keep(string label, string tip, Quantity q, Action<double> set) => new(label, tip, q, v => { set(v); ShowSweep(); return Task.CompletedTask; });

        _frequency = Send("Frequency", "Output frequency = shared TX LO + this channel's digital offset. Changing it moves the LO.", Quantity.Frequency, $"SOUR{n}:FREQ");
        _offset = Send("Digital offset", "Offset from the shared TX LO. The limit depends on the TX sample rate.", Quantity.Frequency, $"PLUT:SOUR{n}:OFFS");
        _amplitude = Send("Amplitude", "Digital level relative to DAC full scale. Not a calibrated output power.", Quantity.Dbfs, $"PLUT:SOUR{n}:AMPL");
        _atten = Send("Attenuation", "Hardware output attenuation in 0.25 dB steps. Higher means a weaker output.", Quantity.Decibel, $"PLUT:SOUR{n}:ATT");
        _phase = Send("Phase", "Starting phase of the waveform.", Quantity.Angle, $"PLUT:SOUR{n}:PHAS");
        _spacing = Send("Tone spacing", "Distance between neighbouring tones.", Quantity.Frequency, $"PLUT:SOUR{n}:SPAC");
        _tone2 = Send("Second tone level", "Level of the upper tone relative to the lower one.", Quantity.Decibel, $"PLUT:SOUR{n}:TONE2:LEV");
        _tone2Phase = Send("Second tone phase", "Phase of the upper tone relative to the lower one.", Quantity.Angle, $"PLUT:SOUR{n}:TONE2:PHAS");
        _rate = Send("Modulation rate", "Frequency of the sine that modulates the carrier.", Quantity.Frequency, $"PLUT:SOUR{n}:MOD:RATE");
        _depth = new("Modulation depth", "AM depth.", Quantity.Percent, v => Sg($"PLUT:SOUR{n}:MOD:DEPT {N(v / 100)}"));
        _deviation = Send("Frequency deviation", "Peak deviation for FM; ± deviation for FSK and GFSK.", Quantity.Frequency, $"PLUT:SOUR{n}:MOD:DEV");
        _phaseDev = Send("Phase deviation", "Peak phase deviation.", Quantity.Angle, $"PLUT:SOUR{n}:MOD:PHAS");
        _width = Send("Pulse width", "Time the carrier is on in each period.", Quantity.Time, $"PLUT:SOUR{n}:PULS:WIDT");
        _period = Send("Pulse period", "Repetition interval.", Quantity.Time, $"PLUT:SOUR{n}:PULS:PER");
        _prf = new("Repetition frequency", "1 / period. Setting it changes the period.", Quantity.Frequency, v => Sg($"PLUT:SOUR{n}:PULS:PER {N(1 / v)}"));
        _duty = new("Duty cycle", "Width / period. Setting it changes the width.", Quantity.Percent,
            v => Sg($"PLUT:SOUR{n}:PULS:WIDT {N(PulseTiming.WidthFromDuty(Current?.PeriodS ?? 1e-3, v))}"));
        _delay = Send("Pulse delay", "Time from the start of the period to the rising edge.", Quantity.Time, $"PLUT:SOUR{n}:PULS:DEL");
        _symbolRate = Send("Symbol rate", "Symbols per second. Samples per symbol follow from the TX sample rate.", Quantity.Frequency, $"PLUT:SOUR{n}:SRAT");
        _rollOff = new("Roll-off", "Root-raised-cosine excess bandwidth.", Quantity.Percent, v => Sg($"PLUT:SOUR{n}:FILT:ROLL {N(v / 100)}"));
        _bandwidth = Send("Bandwidth", "Occupied width of noise or chirp.", Quantity.Frequency, $"PLUT:SOUR{n}:BWID");
        _sweepStart = Keep("Start frequency", "First step of the sweep.", Quantity.Frequency, v => _start = v);
        _sweepStop = Keep("Stop frequency", "Last step of the sweep.", Quantity.Frequency, v => _stop = v);
        _sweepPoints = Keep("Points", "Number of steps, ends included.", Quantity.Percent, v => _points = v);
        _sweepDwell = Keep("Dwell time", "Time on each step. The host reports missed deadlines.", Quantity.Time, v => _dwell = v);

        static bool Digital(string k) => k is "BPSK" or "QPSK" or "PSK8" or "QAM16" or "QAM64" or "QAM256";
        Groups =
        [
            new("Frequency", "", _ => true, _frequency, _offset),
            new("Amplitude", "", _ => true, _amplitude, _atten, _phase),
            new("Two-tone", "", k => k == "TTONE", _spacing, _tone2, _tone2Phase),
            new("Multitone", "8 equal tones with low-crest phases.", k => k == "MTONE", _spacing),
            new("AM", "Modulating waveform: sine only.", k => k == "AM", _rate, _depth),
            new("FM", "Modulating waveform: sine only.", k => k == "FM", _rate, _deviation),
            new("PM", "Modulating waveform: sine only.", k => k == "PM", _rate, _phaseDev),
            new("Pulse", "Continuous pulse train. Burst count and rise/fall shaping are not supported.", k => k == "PULSE", _width, _period, _prf, _duty, _delay),
            new("Digital modulation", "Filter: root-raised-cosine. Data: PRBS9, fixed.", Digital, _symbolRate, _rollOff),
            new("FSK", "Filter: none (FSK) or Gaussian BT 0.5 (GFSK). Data: PRBS9, fixed.", k => k is "FSK" or "GFSK", _symbolRate, _deviation),
            new("Noise", "Gaussian, seeded and repeating.", k => k == "NOISE", _bandwidth),
            new("Chirp", "Linear sweep inside one buffer.", k => k == "CHIRP", _bandwidth),
        ];
        SweepFields = [_sweepStart, _sweepStop, _sweepPoints, _sweepDwell];
        EnableText = $"Enable TX{n}";
    }

    private static string N(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    private GenChannel? Current => _last?.Channels[_n - 1];
    public string Title => $"TX{_n}";
    public string Color => _n == 1 ? "#FFE05A" : "#43C8FF";
    public IReadOnlyList<InputGroupViewModel> Groups { get; }
    public IReadOnlyList<EngineeringInputViewModel> SweepFields { get; }
    /// <summary>Inputs that apply to the selected waveform.</summary>
    public IReadOnlyList<EngineeringInputViewModel> Fields => Groups.Where(g => g.IsVisible).SelectMany(g => g.Fields).ToArray();
    public IReadOnlyList<string> Kinds => AllKinds;
    public IReadOnlyList<PreviewMode> PreviewModes { get; } = Enum.GetValues<PreviewMode>();
    public bool IsArbitrary => Kind == "ARB";

    private Task Sg(string command) => _connection.SendAsync("SG " + command);

    partial void OnKindChanged(string? value)
    {
        OnPropertyChanged(nameof(IsArbitrary));
        if (value is not null) foreach (var g in Groups) g.Show(value);
        if (!_updating && value is not null) _ = Sg($"PLUT:SOUR{_n}:FUNC {value}");
    }

    partial void OnPreviewModeChanged(PreviewMode value) { _key = ""; if (_last is not null) Draw(_last); }

    [RelayCommand] private Task Toggle() => Sg($"OUTP{_n} {(State == "OFF" ? "ON" : "OFF")}");

    /// <summary>Steps this channel once through the list. This turns the output on.</summary>
    [RelayCommand]
    private async Task RunSweep()
    {
        var (from, to) = SweepDown ? (_stop, _start) : (_start, _stop);
        await Sg($"SOUR{_n}:FREQ:STAR {N(from)};:SOUR{_n}:FREQ:STOP {N(to)};:SOUR{_n}:SWE:POIN {N(Math.Round(_points))}");
        await Sg($"SOUR{_n}:SWE:DWEL {N(_dwell)};:SOUR{_n}:SWE:SPAC {(SweepLog ? "LOG" : "LIN")}");
        await Sg($"SOUR{_n}:SWE:EXEC");
    }

    [RelayCommand] private Task StopSweep() => Sg("ABOR");

    /// <summary>Sends "i,q" CSV rows to the host, which keeps them as this channel's waveform.</summary>
    public async Task Import(TextReader csv)
    {
        Complex[] iq;
        try { iq = Waveforms.ImportCsv(csv, _last?.TxRateHz ?? 4e6).Iq; }
        catch (InvalidDataException e) { _connection.Report(e.Message); return; }
        await Sg($"PLUT:SOUR{_n}:ARB:CLE");
        foreach (var chunk in iq.Chunk(100))
            await Sg($"PLUT:SOUR{_n}:ARB:APP " + string.Join(",", chunk.SelectMany(z => new[] { N(z.Real), N(z.Imaginary) })));
        _arbitrary = iq;
        _key = "";
        await Sg($"PLUT:SOUR{_n}:ARB:COMM");
    }

    private void ShowSweep()
    {
        var lo = _last?.Caps.LoMinHz ?? 325e6;
        var hi = _last?.Caps.LoMaxHz ?? 3.8e9;
        _sweepStart.Update(_start, new Limits(lo, hi, 1, 1e6));
        _sweepStop.Update(_stop, new Limits(lo, hi, 1, 1e6));
        _sweepPoints.Update(_points, new Limits(2, 10_000, 1, 1));
        _sweepDwell.Update(_dwell, new Limits(0.001, 3600, 0.001, 0.01),
            _points > 1 ? $"Step {Units.Hz(Math.Abs(_stop - _start) / (_points - 1))}{(SweepLog ? " (average)" : "")}" : "");
    }

    partial void OnSweepLogChanged(bool value) => ShowSweep();

    public void Update(Snapshot s)
    {
        _last = s;
        var g = s.Channels[_n - 1];
        var output = s.Outputs[_n - 1];
        _updating = true;
        Kind = g.Kind;
        _updating = false;
        _frequency.Update(s.TxLoHz + g.OffsetHz, InstrumentLimits.TxFrequency(s.Caps, g));
        _offset.Update(g.OffsetHz, InstrumentLimits.TxOffset(s.TxRateHz, g));
        _amplitude.Update(g.AmplitudeDbfs, InstrumentLimits.TxAmplitude());
        _atten.Update(g.AttenDb, InstrumentLimits.TxAttenuation(s.Caps));
        _phase.Update(g.PhaseDeg, InstrumentLimits.Phase());
        _spacing.Update(g.SpacingHz, InstrumentLimits.Spacing(s.TxRateHz, g));
        _tone2.Update(g.Tone2Db, new Limits(-60, 0, 0.1, 1));
        _tone2Phase.Update(g.Tone2PhaseDeg, InstrumentLimits.Phase());
        _rate.Update(g.RateHz, new Limits(1, s.TxRateHz * 0.45, 1, 1000));
        _depth.Update(g.Depth * 100, new Limits(0, 100, 0.1, 5));
        _deviation.Update(g.DeviationHz, new Limits(1, s.TxRateHz * 0.45, 1, 1000));
        _phaseDev.Update(g.PhaseDevDeg, new Limits(0, 360, 0.1, 5));
        var pulse = new PulseTiming(g.PeriodS, g.WidthS, g.PulseDelayS);
        double sample = 1 / s.TxRateHz, longest = Waveforms.MaxSamples / s.TxRateHz;
        _width.Update(g.WidthS, new Limits(sample, Math.Max(sample, g.PeriodS - g.PulseDelayS - sample), 1e-9, g.WidthS / 10));
        _period.Update(g.PeriodS, new Limits(Math.Max(16 * sample, g.WidthS + g.PulseDelayS + sample), longest, 1e-9, g.PeriodS / 10));
        _prf.Update(pulse.PrfHz, new Limits(1 / longest, 1 / Math.Max(16 * sample, g.WidthS + g.PulseDelayS + sample), 0.001, pulse.PrfHz / 10));
        _duty.Update(pulse.DutyPercent, new Limits(100 * sample / g.PeriodS, 100 * (g.PeriodS - g.PulseDelayS - sample) / g.PeriodS, 0.001, 1));
        _delay.Update(g.PulseDelayS, new Limits(0, Math.Max(0, g.PeriodS - g.WidthS - sample), 1e-9, g.PeriodS / 100));
        _symbolRate.Update(g.SymbolRate, new Limits(s.TxRateHz / 2000, s.TxRateHz / 2, 1, 1000),
            $"{Math.Round(s.TxRateHz / g.SymbolRate)} samples/symbol");
        _rollOff.Update(g.RollOff * 100, new Limits(1, 100, 1, 5));
        _bandwidth.Update(g.BandwidthHz, new Limits(1, s.TxRateHz * 0.9, 1, 10e3));
        ShowSweep();

        State = output.ToString().ToUpperInvariant();
        IsOn = output != OutputState.Off;
        EnableText = output == OutputState.Off ? $"Enable TX{_n}" : $"Disable TX{_n}";
        CanEnable = s.TxAllowed || output != OutputState.Off;
        SweepStatus = s.Sweep.Total == 0 ? "" :
            $"{(s.Sweep.Running ? "Running" : "Stopped")} {s.Sweep.Done}/{s.Sweep.Total}, {s.Sweep.MissedDeadlines} missed" + (s.Sweep.Error is { } e ? $" · {e}" : "");
        Draw(s);
    }

    private void Draw(Snapshot s)
    {
        var g = s.Channels[_n - 1];
        var key = $"{g}|{s.TxRateHz}|{s.TxAllowed}|{PreviewMode}|{_arbitrary?.GetHashCode()}";
        if (key == _key) return;
        _key = key;
        Waveform w;
        try { w = Instrument.Render(g, s.TxRateHz, _arbitrary); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { Preview = null; Note = e.Message; Warning = ""; return; }

        double fs = w.SampleRateHz;
        Preview = PreviewFrames.Build(w, g, PreviewMode, _n);
        Note = $"Calculated from the settings, not measured · crest {w.CrestDb:0.00} dB · rate {Units.Hz(fs)} · "
               + $"duration {Engineering.Display(Quantity.Time, w.Iq.Length / fs)} (repeats) · absolute power not calibrated"
               + (s.TxAllowed ? "" : " · live TX disabled by host");
        double peak = w.Iq.Max(z => Math.Max(Math.Abs(z.Real), Math.Abs(z.Imaginary)));
        Warning = peak > 1 ? "CLIPPING: the waveform exceeds DAC full scale."
            : peak > 0.99 ? "Waveform is at DAC full scale; expect distortion."
            : s.Caps.TxCount > 1 ? "TX1 and TX2 share the TX LO and the sample clock (which RX also uses)." : "";
    }
}

public sealed partial class GeneratorViewModel : ObservableObject
{
    [ObservableProperty] private bool _singleTx;
    private readonly ConnectionService _connection;

    public GeneratorViewModel(ConnectionService connection)
    {
        _connection = connection;
        Lo = new("Shared TX LO", "One local oscillator feeds every TX channel.", Quantity.Frequency,
            v => connection.SendAsync("SG PLUT:TX:LO " + v.ToString("0.############", CultureInfo.InvariantCulture)));
        Rate = new("TX sample rate", "Shared with the receiver on this chip. It bounds offsets, bandwidths and timing.", Quantity.Frequency,
            v => connection.SendAsync("SG PLUT:TX:SRAT " + v.ToString("0.############", CultureInfo.InvariantCulture)));
    }

    public EngineeringInputViewModel Lo { get; }
    public EngineeringInputViewModel Rate { get; }
    public ObservableCollection<ChannelViewModel> Channels { get; } = [];

    public Task Update(Snapshot s)
    {
        while (Channels.Count < s.Caps.TxCount) Channels.Add(new ChannelViewModel(_connection, Channels.Count + 1));
        while (Channels.Count > s.Caps.TxCount) Channels.RemoveAt(Channels.Count - 1);
        SingleTx = s.Caps.TxCount < 2;
        Lo.Update(s.TxLoHz, InstrumentLimits.TxLo(s.Caps));
        Rate.Update(s.TxRateHz, new Limits(s.Caps.RateMinHz, s.Caps.RateMaxHz, 1, 1e6));
        foreach (var c in Channels.ToArray()) c.Update(s);
        return Task.CompletedTask;
    }
}
