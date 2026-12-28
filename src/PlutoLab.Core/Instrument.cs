using System.Numerics;

namespace PlutoLab.Core;

public sealed record AnalyzerSettings
{
    public double CenterHz { get; init; } = 2_401_000_000;
    public double SpanHz { get; init; } = 4_000_000;
    public double RbwHz { get; init; }                     // 0 = span/1000
    public double VbwHz { get; init; }                     // 0 = off
    public double RefLevelDb { get; init; }
    public double DbPerDiv { get; init; } = 10;
    public double Gain1Db { get; init; } = 40;
    public double Gain2Db { get; init; } = 40;
    public WindowKind Window { get; init; } = WindowKind.Hann;
    public Detector Detector { get; init; } = Detector.Peak;
    public TraceMode TraceMode { get; init; } = TraceMode.ClearWrite;
    public int Points { get; init; } = 1001;
    public bool AvoidDc { get; init; } = true;
    public double StartHz => CenterHz - SpanHz / 2;
    public double StopHz => CenterHz + SpanHz / 2;
}

public sealed record AcquisitionInfo(double SampleRateHz, int FftSize, double EnbwHz, double LoHz, bool Swept, int Segments, int Failed, double SweepMs);

public sealed record AnalyzerData(Spectrum?[] Traces, AcquisitionInfo Info, DateTimeOffset Time, long Revision, bool Overload, bool Simulated)
{
    /// <summary>
    /// One array per channel. Direct acquisitions: the first samples of the same frame. Stitched sweeps: a separate
    /// capture at the centre frequency after the sweep, null if that capture failed.
    /// </summary>
    public Complex[][]? Iq { get; init; }
}

public sealed record GenChannel
{
    public double OffsetHz { get; init; } = 500_000;
    public double AmplitudeDbfs { get; init; } = -6;
    public double AttenDb { get; init; } = 40;
    public double PhaseDeg { get; init; }
    public string Kind { get; init; } = "CW";              // CW, TTONE, AM, FM, PM, PULSE, a Modulation name, MTONE, CHIRP, NOISE, ARB
    public double SpacingHz { get; init; } = 100_000;      // two-tone / multitone
    public double RateHz { get; init; } = 10_000;          // AM/FM/PM rate
    public double Depth { get; init; } = 0.5;              // AM depth
    public double DeviationHz { get; init; } = 50_000;     // FM/FSK
    public double PhaseDevDeg { get; init; } = 90;
    public double PeriodS { get; init; } = 1e-3;
    public double WidthS { get; init; } = 1e-4;
    public double SymbolRate { get; init; } = 100_000;
    public double BandwidthHz { get; init; } = 500_000;    // noise / chirp
    public double PulseDelayS { get; init; }
    public double RollOff { get; init; } = 0.35;           // root-raised-cosine, PSK/QAM
    public double Tone2Db { get; init; }                   // second tone relative to the first
    public double Tone2PhaseDeg { get; init; }             // second tone relative to the first

    /// <summary>The two tones share the channel amplitude, so their sum can never exceed it.</summary>
    public TxTone[] TwoTones()
    {
        double a = Db.ToAmplitude(AmplitudeDbfs), r = Db.ToAmplitude(Tone2Db), first = a / (1 + r);
        return [new(OffsetHz - SpacingHz / 2, first, PhaseDeg), new(OffsetHz + SpacingHz / 2, first * r, PhaseDeg + Tone2PhaseDeg)];
    }
}

public sealed record SweepPoint(double FrequencyHz, double AttenDb, double DwellMs);
public sealed record SweepReport(int Done, int Total, int MissedDeadlines, bool Running, string? Error);

/// <summary>The only owner of the device. All state changes are serialised here.</summary>
public sealed class Instrument : IDisposable
{
    private const int IqSamples = 2048;
    private const double SweepRate = 5_000_000, TxDefaultRate = 4_000_000;
    private readonly IPlutoDevice _dev;
    private readonly object _state = new();       // settings and published data
    private readonly object _hw = new();          // device access
    private readonly Trace[] _traces;
    private double[]?[] _video;
    private AnalyzerSettings _sa = new();
    private AnalyzerData? _data;
    private CancellationTokenSource? _run;
    private Task? _runTask;
    private volatile bool _offRequested;
    private long _revision;

    private readonly GenChannel[] _gen;
    private readonly OutputState[] _out;
    private readonly Complex[]?[] _arb;
    private double _txLo = 2_400_000_000, _txRate = TxDefaultRate;
    private CancellationTokenSource? _sweepCts;
    private Task _sweepTask = Task.CompletedTask;
    private SweepReport _sweep = new(0, 0, 0, false, null);

    public Instrument(IPlutoDevice device, bool allowTx)
    {
        _dev = device;
        TxAllowed = allowTx || device.Caps.Simulated;
        _traces = Enumerable.Range(0, device.Caps.RxCount).Select(_ => new Trace()).ToArray();
        _video = new double[]?[device.Caps.RxCount];
        _gen = Enumerable.Range(0, device.Caps.TxCount).Select(_ => new GenChannel()).ToArray();
        _out = new OutputState[device.Caps.TxCount];
        _arb = new Complex[]?[device.Caps.TxCount];
        double center = Math.Clamp(_sa.CenterHz, device.Caps.LoMinHz, device.Caps.LoMaxHz);
        _sa = _sa with { CenterHz = center };
    }

    public DeviceCaps Caps => _dev.Caps;
    public double? TemperatureC => (_dev as ITemperatureSensor)?.TemperatureC;
    /// <summary>Non-null while a task such as calibration owns RX and TX.</summary>
    public string? ReservedBy => _reservation?.Owner;
    private volatile Reservation? _reservation;

    private void EnsureFree()
    {
        if (_reservation is { } r) throw new InvalidOperationException($"The instrument is reserved by {r.Owner}. All RF Off aborts it.");
    }

    /// <summary>
    /// Exclusive use of the device. Every other change is refused until the reservation is disposed; All RF Off
    /// still works and cancels it. Outputs must be off, and none is ever restored afterwards.
    /// </summary>
    public Reservation Reserve(string owner, bool transmit)
    {
        EnsureFree();
        Hold();
        lock (_hw)
        {
            EnsureFree();
            if (_out.Any(o => o != OutputState.Off)) throw new InvalidOperationException("Turn every output off first.");
            if (transmit && !TxAllowed) throw new InvalidOperationException("Live transmission is disabled; start the host with --allow-tx.");
            return _reservation = new Reservation(this, owner, transmit);
        }
    }

    public sealed class Reservation : IPlutoDevice, ITemperatureSensor
    {
        private readonly Instrument _i;
        private readonly bool _transmit;
        private readonly CancellationTokenSource _abort = new();

        internal Reservation(Instrument i, string owner, bool transmit) => (_i, Owner, _transmit) = (i, owner, transmit);

        public string Owner { get; }
        /// <summary>Cancelled by All RF Off.</summary>
        public CancellationToken Aborted => _abort.Token;
        public DeviceCaps Caps => _i.Caps;
        public double? TemperatureC => _i.TemperatureC;
        internal void Abort() => _abort.Cancel();

        private T Locked<T>(Func<T> action)
        {
            lock (_i._hw)
            {
                _abort.Token.ThrowIfCancellationRequested();
                if (_i._reservation != this) throw new InvalidOperationException("The reservation has ended.");
                return action();
            }
        }

        public RxConfig ConfigureRx(RxConfig r) => Locked(() => { _i._applied = null; return _i._dev.ConfigureRx(r); });
        public SampleFrame Capture(int samples, CancellationToken ct = default) => Locked(() => _i._dev.Capture(samples, ct));

        public void StartTx(TxPlan plan) => Locked(() =>
        {
            if (!_transmit) throw new InvalidOperationException("This reservation is receive only.");
            _i._applied = null;
            try { _i._dev.StartTx(plan); }
            catch { _i.ForceOff(); throw; }
            foreach (var ch in plan.Channels) _i._out[ch.Channel] = OutputState.On;
            return true;
        });

        /// <summary>Always attempted, including after an abort.</summary>
        public void AllTxOff()
        {
            lock (_i._hw) _i.ForceOff();
            if (_i._out.Contains(OutputState.Unknown)) throw new IOException(_i.LastError);
        }

        public void Dispose()
        {
            lock (_i._hw)
            {
                if (_i._reservation != this) return;
                _i.ForceOff();
                _i._applied = null;
                _i._reservation = null;
            }
        }
    }
    public bool TxAllowed { get; }
    public CalProfile? Calibration { get; set; }
    public string LastError { get; private set; } = "";
    public AnalyzerSettings Analyzer { get { lock (_state) return _sa; } }
    public AnalyzerData? Data { get { lock (_state) return _data; } }
    public bool Running => _runTask is { IsCompleted: false };

    // ───────── analyzer ─────────

    public void SetAnalyzer(Func<AnalyzerSettings, AnalyzerSettings> change)
    {
        EnsureFree();
        lock (_state)
        {
            var n = change(_sa);
            var c = Caps;
            DeviceRules.Range("center", n.CenterHz, c.LoMinHz, c.LoMaxHz, "Hz");
            DeviceRules.Range("span", n.SpanHz, 0, c.LoMaxHz - c.LoMinHz, "Hz");
            if (n.SpanHz > 0) DeviceRules.Range("span", n.SpanHz, 1000, c.LoMaxHz - c.LoMinHz, "Hz");
            DeviceRules.Range("RBW", n.RbwHz, 0, 10e6, "Hz");
            DeviceRules.Range("VBW", n.VbwHz, 0, 10e6, "Hz");
            DeviceRules.Range("reference level", n.RefLevelDb, -200, 100, "dB");
            DeviceRules.Range("scale", n.DbPerDiv, 0.1, 30, "dB/div");
            DeviceRules.Range("RX1 gain", n.Gain1Db, c.GainMinDb, c.GainMaxDb, "dB");
            DeviceRules.Range("RX2 gain", n.Gain2Db, c.GainMinDb, c.GainMaxDb, "dB");
            DeviceRules.Range("points", n.Points, 101, 4001, "");
            bool reset = n with { RefLevelDb = _sa.RefLevelDb, DbPerDiv = _sa.DbPerDiv, Points = _sa.Points, Detector = _sa.Detector } != _sa;
            if (reset)
            {
                foreach (var t in _traces) t.SetMode(n.TraceMode);
                _video = new double[]?[_traces.Length];
                _data = null;
                _revision++;
            }
            _sa = n;
        }
    }

    public void ResetTraces() { lock (_state) { foreach (var t in _traces) t.Reset(); _video = new double[]?[_traces.Length]; } }

    /// <summary>One complete acquisition of the current settings.</summary>
    public AnalyzerData Acquire(CancellationToken ct = default)
    {
        while (true)                                        // repeats only if the settings changed meanwhile
        {
        EnsureFree();
        ct.ThrowIfCancellationRequested();
        AnalyzerSettings s; long revision;
        lock (_state) { s = _sa; revision = _revision; }
        var spectra = new Spectrum?[Caps.RxCount];
        AcquisitionInfo info;
        bool overload = false;
        Complex[][]? iq = null;
        lock (_hw)
        {
            bool txActive = _out.Any(o => o != OutputState.Off);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double span = s.SpanHz == 0 ? 1e6 : s.SpanHz;
            double rbw = s.RbwHz > 0 ? s.RbwHz : span / 1000;
            double usable = s.AvoidDc ? 0.33 : 0.8;
            // TX and RX share the sample clock, so an active output pins the rate.
            double rate = txActive ? _txRate : Math.Round(Math.Clamp(span / usable, Caps.RateMinHz, Caps.RateMaxHz));
            if (span <= rate * usable + 1)
            {
                double lo = s.AvoidDc && s.SpanHz > 0 ? s.StartHz - Sweep.DcGuard * rate : s.CenterHz;
                if (lo < Caps.LoMinHz) lo = s.StopHz + Sweep.DcGuard * rate;
                lo = Math.Clamp(lo, Caps.LoMinHz, Caps.LoMaxHz);
                int n = Dsp.FftSizeForRbw(rbw, rate, s.Window);
                var rx = Apply(new RxConfig(lo, rate, Math.Max(Caps.BandwidthMinHz, rate), s.Gain1Db, s.Gain2Db));
                var frame = _dev.Capture(n, ct);
                overload = frame.Overload;
                iq = frame.Channels.Select(c => c.Take(IqSamples).ToArray()).ToArray();
                double enbw = 0;
                for (int c = 0; c < spectra.Length; c++)
                {
                    var sp = Dsp.Compute(frame.Channels[c], rx.SampleRateHz, rx.LoHz, s.Window);
                    enbw = sp.EnbwHz;
                    spectra[c] = s.SpanHz == 0 ? ZeroSpan(frame.Channels[c], rx.SampleRateHz, s.Points)
                                               : Dsp.Crop(sp, s.StartHz, s.StopHz);
                }
                info = new(rx.SampleRateHz, n, enbw, rx.LoHz, false, 1, 0, sw.Elapsed.TotalMilliseconds);
            }
            else
            {
                double fs = txActive ? _txRate : SweepRate;
                int n = Dsp.FftSizeForRbw(rbw, fs, s.Window, max: 16384);
                var plan = Sweep.Plan(s.StartHz, s.StopHz, fs, Caps);
                var cfg = new RxConfig(plan[0].LoHz, fs, Math.Max(Caps.BandwidthMinHz, fs), s.Gain1Db, s.Gain2Db);
                int failed = 0; double enbw = 0;
                for (int c = 0; c < spectra.Length; c++)
                {
                    var r = Sweep.Run(new Interruptible(_dev, () => _offRequested), plan, cfg, n, s.Window, c, 1, ct);
                    spectra[c] = r.Spectrum; failed += r.Failed; overload |= r.Overload; enbw = r.Spectrum.EnbwHz;
                }
                _applied = null;                            // the sweep retuned the device
                // A stitched sweep has no single time record: take one at the centre for the IQ views.
                try
                {
                    var dev = new Interruptible(_dev, () => _offRequested);
                    dev.ConfigureRx(cfg with { LoHz = Math.Clamp(s.CenterHz, Caps.LoMinHz, Caps.LoMaxHz) });
                    iq = dev.Capture(IqSamples, ct).Channels;
                }
                catch (IOException) { }                     // the sweep itself is still valid
                info = new(fs, n, enbw, plan[0].LoHz, true, plan.Count, failed, sw.Elapsed.TotalMilliseconds);
            }
        }
        lock (_state)
        {
            if (revision != _revision) continue;                  // never mix; retry without holding this lock
            double alpha = s.VbwHz > 0 ? s.VbwHz / Math.Max(1, info.EnbwHz) : 1;
            for (int c = 0; c < spectra.Length; c++)
            {
                if (spectra[c] is not { } sp || s.SpanHz == 0) continue;
                var filtered = Dsp.VideoFilter(_video[c], sp.Power, alpha);
                _video[c] = filtered;
                _traces[c].Add(sp with { Power = filtered });
                spectra[c] = _traces[c].Current;
            }
            return _data = new AnalyzerData(spectra, info, DateTimeOffset.UtcNow, revision, overload, Caps.Simulated) { Iq = iq };
        }
        }
    }

    private RxConfig? _applied, _requested;
    private RxConfig Apply(RxConfig want)
    {
        if (_applied is null || _requested != want)
        {
            _applied = null;                        // a failed attempt may have changed the device part way
            _applied = _dev.ConfigureRx(want);
            _requested = want;
        }
        return _applied;
    }

    /// <summary>Zero span: |x|² against time. The "frequency" axis holds seconds.</summary>
    private static Spectrum ZeroSpan(Complex[] x, double fs, int points)
    {
        var t = new double[x.Length];
        var p = new double[x.Length];
        for (int i = 0; i < x.Length; i++) { t[i] = i / fs; p[i] = x[i].Real * x[i].Real + x[i].Imaginary * x[i].Imaginary; }
        return Trace.Detect(new Spectrum(t, p, 1), points, Detector.Peak);
    }

    /// <summary>Raw simultaneous samples at the current tuning, for IQ views, dual-channel results and recording.</summary>
    public SampleFrame CaptureRaw(int samples)
    {
        EnsureFree();
        DeviceRules.Range("samples", samples, 64, 1 << 18, "");
        lock (_hw)
        {
            var s = Analyzer;
            double rate = _out.Any(o => o != OutputState.Off) ? _txRate : Math.Round(Math.Clamp(Math.Max(s.SpanHz, 1e6) / 0.8, Caps.RateMinHz, Caps.RateMaxHz));
            Apply(new RxConfig(s.CenterHz, rate, Math.Max(Caps.BandwidthMinHz, rate), s.Gain1Db, s.Gain2Db));
            return _dev.Capture(samples);
        }
    }

    public void Run()
    {
        EnsureFree();
        lock (_state)
        {
            if (Running) return;
            var cts = _run = new CancellationTokenSource();
            _runTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try { Acquire(cts.Token); LastError = ""; await Task.Delay(Caps.Simulated ? 30 : 5, cts.Token); }
                    catch (OperationCanceledException) { break; }
                    catch (Exception e) { LastError = e.Message; await Task.Delay(500, CancellationToken.None); }
                }
            });
        }
    }

    public void Hold()
    {
        _run?.Cancel();
        try { _runTask?.Wait(5000); } catch (AggregateException) { }
    }

    // ───────── generator ─────────

    public double TxLoHz => _txLo;
    public double TxRateHz => _txRate;
    public IReadOnlyList<GenChannel> Channels { get { lock (_state) return _gen.ToArray(); } }
    public IReadOnlyList<OutputState> Outputs { get { lock (_state) return _out.ToArray(); } }
    public SweepReport SweepState => _sweep;

    public void SetTxLo(double hz)
    {
        EnsureFree();
        DeviceRules.Range("TX LO", hz, Caps.LoMinHz, Caps.LoMaxHz, "Hz");
        lock (_hw) { double old = _txLo; _txLo = hz; ReapplyOr(() => _txLo = old); }
    }

    public void SetTxRate(double hz)
    {
        EnsureFree();
        DeviceRules.Range("TX rate", hz, Caps.RateMinHz, Caps.RateMaxHz, "Hz");
        lock (_hw) { double old = _txRate; _txRate = hz; ReapplyOr(() => _txRate = old); }
    }

    public void SetChannel(int ch, Func<GenChannel, GenChannel> change)
    {
        EnsureFree();
        Index(ch);
        lock (_hw)
        {
            var old = _gen[ch];
            var n = change(old);
            DeviceRules.Range("attenuation", n.AttenDb, 0, Caps.TxAttenMaxDb, "dB");
            DeviceRules.Range("amplitude", n.AmplitudeDbfs, -100, 0, "dBFS");
            _gen[ch] = n;
            try { Plan([ch]); } catch { _gen[ch] = old; throw; }
            ReapplyOr(() => _gen[ch] = old);
        }
    }

    public void SetArbitrary(int ch, Complex[] iq)
    {
        EnsureFree();
        Index(ch);
        lock (_hw)
        {
            if (_out[ch] != OutputState.Off) throw new InvalidOperationException("Disable the output before loading a waveform.");
            _arb[ch] = iq;
            _gen[ch] = _gen[ch] with { Kind = "ARB", AmplitudeDbfs = 0 };
        }
    }

    private void Index(int ch)
    {
        if (ch < 0 || ch >= _gen.Length) throw new InvalidOperationException($"TX{ch + 1} is not available ({_gen.Length} TX channel(s)).");
    }

    /// <summary>Builds the plan for the given channels and validates it against the device.</summary>
    public TxPlan Plan(IReadOnlyList<int> enabled)
    {
        double fs = _txRate;
        bool buffer = enabled.Any(i => _gen[i].Kind is not ("CW" or "TTONE"));
        var list = new List<TxChannelPlan>();
        foreach (int i in enabled)
        {
            var g = _gen[i];
            double a = Db.ToAmplitude(g.AmplitudeDbfs);
            TxTone[] tones = g.Kind switch
            {
                "CW" => [new(g.OffsetHz, a, g.PhaseDeg)],
                "TTONE" => g.TwoTones(),
                _ => [],
            };
            Complex[]? iq = null;
            if (buffer) iq = Render(i).Iq;
            list.Add(new TxChannelPlan(i, g.AttenDb, buffer ? [] : tones, iq));
        }
        if (buffer)
        {
            int n = list.Max(c => c.Iq!.Length);
            if (list.Any(c => n % c.Iq!.Length != 0))
                throw new InvalidOperationException("The two waveform buffers have incompatible lengths.");
            list = list.Select(c => c with { Iq = Enumerable.Range(0, n).Select(k => c.Iq![k % c.Iq.Length]).ToArray() }).ToList();
        }
        var plan = new TxPlan(_txLo, fs, [.. list]);
        DeviceRules.Validate(Caps, plan);
        return plan;
    }

    /// <summary>The calculated baseband buffer of one channel (also used for preview).</summary>
    public Waveform Render(int ch)
    {
        Index(ch);
        return Render(_gen[ch], _txRate, _arb[ch]);
    }

    /// <summary>The same calculation for the host and for a client's preview of the settings.</summary>
    public static Waveform Render(GenChannel g, double fs, Complex[]? arbitrary = null)
    {
        double a = Db.ToAmplitude(g.AmplitudeDbfs), phase = g.PhaseDeg;
        const int n = 8192;
        return g.Kind switch
        {
            "CW" => Waveforms.Tones(fs, n, new TxTone(g.OffsetHz, a, phase)),
            "TTONE" => Waveforms.Tones(fs, n, g.TwoTones()),
            "AM" => Waveforms.Am(fs, 1 << 16, g.OffsetHz, g.RateHz, g.Depth, a / (1 + g.Depth)),
            "FM" => Waveforms.Fm(fs, 1 << 16, g.OffsetHz, g.RateHz, g.DeviationHz, a),
            "PM" => Waveforms.Pm(fs, 1 << 16, g.OffsetHz, g.RateHz, g.PhaseDevDeg, a),
            "PULSE" => Waveforms.Pulse(fs, g.PeriodS, g.WidthS, g.PulseDelayS, g.OffsetHz, a),
            "MTONE" => Waveforms.Multitone(fs, n, 8, g.SpacingHz, a),
            "CHIRP" => Waveforms.Chirp(fs, n, g.OffsetHz - g.BandwidthHz / 2, g.OffsetHz + g.BandwidthHz / 2, a),
            "NOISE" => Waveforms.Noise(fs, n, a / 3, g.BandwidthHz),
            "ARB" => Waveform.From(arbitrary ?? throw new InvalidOperationException("No arbitrary waveform is loaded."), fs),
            _ => Enum.TryParse<Modulation>(g.Kind, true, out var m)
                ? Waveforms.Digital(m, fs, g.SymbolRate, rollOff: g.RollOff, amplitude: a, deviationHz: g.DeviationHz)
                : throw new InvalidOperationException($"Unknown waveform '{g.Kind}'."),
        };
    }

    public void SetOutput(int ch, bool on)
    {
        Index(ch);
        lock (_hw)
        {
            if (on) EnsureFree();
            if (!on && _out[ch] == OutputState.Off) return;
            EnsureFree();
            if (on && !TxAllowed) throw new InvalidOperationException("Live transmission is disabled; start the host with --allow-tx.");
            if (on && _out.Contains(OutputState.Unknown)) throw new InvalidOperationException("Output state unknown; send All RF Off first.");
            var enabled = Enumerable.Range(0, _out.Length).Where(i => i == ch ? on : _out[i] == OutputState.On).ToList();
            if (on) Plan(enabled);                                   // validate before touching anything
            _out[ch] = on ? OutputState.Arming : OutputState.Stopping;
            Start(enabled);
        }
    }

    private void Start(List<int> enabled)
    {
        try
        {
            if (enabled.Count == 0) _dev.AllTxOff(); else _dev.StartTx(Plan(enabled));
            _applied = null;                                          // TX may have changed the shared rate
            for (int i = 0; i < _out.Length; i++) _out[i] = enabled.Contains(i) ? OutputState.On : OutputState.Off;
        }
        catch (Exception e) { LastError = e.Message; ForceOff(); throw; }
    }

    private void ReapplyOr(Action revert)
    {
        var on = Enumerable.Range(0, _out.Length).Where(i => _out[i] == OutputState.On).ToList();
        if (on.Count == 0) return;
        try { Plan(on); } catch { revert(); throw; }
        Start(on);
    }

    private void ForceOff()
    {
        try { _dev.AllTxOff(); Array.Fill(_out, OutputState.Off); }
        catch (Exception e) { LastError = "All RF Off failed: " + e.Message; Array.Fill(_out, OutputState.Unknown); }
    }

    /// <summary>Highest priority: cancels sweeps and interrupts a running acquisition between segments.</summary>
    public void AllOff()
    {
        _reservation?.Abort();
        _sweepCts?.Cancel();
        _offRequested = true;
        lock (_hw) { _offRequested = false; ForceOff(); _applied = null; }
        if (_out.Contains(OutputState.Unknown)) throw new IOException(LastError);
    }

    // ───────── sweeps and lists ─────────

    public static List<SweepPoint> Ramp(double start, double stop, int points, double attenDb, double dwellMs, bool log = false)
    {
        if (points is < 2 or > 10_000) throw new ArgumentException("Points must be 2..10000.");
        if (log && (start <= 0 || stop <= 0)) throw new ArgumentException("Log sweep needs positive frequencies.");
        return Enumerable.Range(0, points).Select(i =>
        {
            double t = i / (double)(points - 1);
            return new SweepPoint(log ? start * Math.Pow(stop / start, t) : start + (stop - start) * t, attenDb, dwellMs);
        }).ToList();
    }

    /// <summary>Steps one channel through the points, then turns it off. Never resumes by itself.</summary>
    public Task StartSweepList(int ch, IReadOnlyList<SweepPoint> points, int repeat = 1,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Index(ch);
        lock (_hw)                                          // check and start as one step
        {
        EnsureFree();
        if (_sweep.Running) throw new InvalidOperationException("A sweep is already running.");
        if (points.Count == 0 || repeat is < 1 or > 1000) throw new ArgumentException("Empty list or bad repeat count.");
        double offset = _gen[ch].OffsetHz;
        foreach (var p in points)
        {
            DeviceRules.Range("sweep frequency", p.FrequencyHz - offset, Caps.LoMinHz, Caps.LoMaxHz, "Hz");
            DeviceRules.Range("sweep attenuation", p.AttenDb, 0, Caps.TxAttenMaxDb, "dB");
            DeviceRules.Range("dwell", p.DwellMs, 1, 3_600_000, "ms");
        }
        delay ??= Task.Delay;
        var cts = _sweepCts = new CancellationTokenSource();
        _sweep = new(0, points.Count * repeat, 0, true, null);
        return _sweepTask = Task.Run(async () =>
        {
            int done = 0, missed = 0;
            string? error = null;
            try
            {
                for (int r = 0; r < repeat; r++)
                    foreach (var p in points)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        lock (_hw)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            _txLo = p.FrequencyHz - offset;
                            _gen[ch] = _gen[ch] with { AttenDb = p.AttenDb };
                            if (_out[ch] == OutputState.On) ReapplyOr(() => { });
                            else if (done == 0) SetOutput(ch, true);
                            else throw new InvalidOperationException("Output was turned off during the sweep.");
                        }
                        var left = p.DwellMs - sw.Elapsed.TotalMilliseconds;
                        if (left < 0) missed++;
                        await delay(TimeSpan.FromMilliseconds(Math.Max(0, left)), cts.Token);
                        _sweep = new(++done, _sweep.Total, missed, true, null);
                    }
            }
            catch (OperationCanceledException) { error = "cancelled"; }
            catch (Exception e) { error = e.Message; }
            finally
            {
                lock (_hw) { if (_out[ch] == OutputState.On) { try { SetOutput(ch, false); } catch (Exception e) { error = e.Message; } } }
                _sweep = new(done, _sweep.Total, missed, false, error);
            }
        });
        }
    }

    public void StopSweepList()
    {
        _sweepCts?.Cancel();
        _sweepTask.Wait(5000);
    }

    /// <summary>Restores all defaults. Outputs end off; nothing is ever enabled.</summary>
    public void Reset()
    {
        ResetAnalyzer();
        ResetGenerator();
    }

    public void ResetAnalyzer()
    {
        EnsureFree();
        Hold();
        SetAnalyzer(_ => new AnalyzerSettings { CenterHz = Math.Clamp(2_401_000_000, Caps.LoMinHz, Caps.LoMaxHz) });
    }

    /// <summary>Turns every output off and restores generator defaults.</summary>
    public void ResetGenerator()
    {
        EnsureFree();
        StopSweepList();
        AllOff();
        lock (_hw)
        {
            for (int i = 0; i < _gen.Length; i++) { _gen[i] = new GenChannel(); _arb[i] = null; }
            _txLo = 2_400_000_000; _txRate = TxDefaultRate;
        }
    }

    public void Dispose()
    {
        Hold();
        _sweepCts?.Cancel();
        try { AllOff(); } catch (IOException) { }
        lock (_hw) _dev.Dispose();
    }

    /// <summary>Lets All RF Off break into a long sweep.</summary>
    private sealed class Interruptible(IPlutoDevice inner, Func<bool> abort) : IPlutoDevice
    {
        public DeviceCaps Caps => inner.Caps;
        public RxConfig ConfigureRx(RxConfig r) => abort() ? throw new OperationCanceledException() : inner.ConfigureRx(r);
        public SampleFrame Capture(int n, CancellationToken ct = default) => inner.Capture(n, ct);
        public void StartTx(TxPlan p) => inner.StartTx(p);
        public void AllTxOff() => inner.AllTxOff();
        public void Dispose() { }
    }
}
