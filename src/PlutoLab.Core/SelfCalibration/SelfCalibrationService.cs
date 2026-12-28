
namespace PlutoLab.Core.SelfCalibration;

public enum CalState { Idle, Running, Paused, Completed, Failed, Aborted }

/// <summary>Result is sent without raw measurements; the saved profile has them all.</summary>
public sealed record CalStatus(CalState State, int Done, int Total, double EstimatedSeconds, string Message, string[] Log,
    SelfCalProfile? Result, string? ActiveProfile, string[] Profiles)
{
    public double? TemperatureC { get; init; }
}

/// <summary>The calibration wizard's engine. It lives in the host, beside the device it reserves.</summary>
public sealed class SelfCalibrationService(CalibrationProfileRepository repository)
{
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _resume = new(true);
    private readonly List<string> _log = [];
    private CancellationTokenSource? _cancel;
    private CalState _state = CalState.Idle;
    private int _done, _total;
    private double _estimate;
    private string _message = "Not started.";
    private SelfCalProfile? _result;

    public CalibrationProfileRepository Repository => repository;
    public Task Completion { get; private set; } = Task.CompletedTask;

    public CalStatus Status()
    {
        lock (_gate)
            return new(_state, _done, _total, _estimate, _message, [.. _log.TakeLast(12)],
                _result is null ? null : _result with { Raw = [] }, repository.ActiveId, [.. repository.List().Take(20)]);
    }

    /// <summary>Everything that must hold before the transmitter may be touched.</summary>
    public static void Check(SelfCalConfig c, DeviceCaps caps)
    {
        if (!c.OperatorConfirmed) throw new InvalidOperationException("Confirm the cable and attenuator connection first.");
        if (c.TxChannel < 1 || c.TxChannel > caps.TxCount || c.RxChannel < 1 || c.RxChannel > caps.RxCount)
            throw new ArgumentException($"This device has {caps.RxCount} RX and {caps.TxCount} TX channel(s).");
        double worst = c.TxMaxDbm - Math.Min(c.PathLossDb(c.StartHz), c.PathLossDb(c.StopHz));
        if (!(c.ExternalAttenDb >= 0) || worst > c.RxLimitDbm)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"Unsafe: at full transmit power the receiver would see {worst:F0} dBm (limit {c.RxLimitDbm:F0} dBm). Add external attenuation."));
        DeviceRules.Range("frequency start", c.StartHz, caps.LoMinHz + 2e6, caps.LoMaxHz - 2e6, "Hz");
        DeviceRules.Range("frequency stop", c.StopHz, c.StartHz, caps.LoMaxHz - 2e6, "Hz");
        DeviceRules.Range("RX gain minimum", c.GainMinDb, caps.GainMinDb, c.ReferenceGainDb, "dB");
        DeviceRules.Range("RX gain maximum", c.GainMaxDb, c.ReferenceGainDb, caps.GainMaxDb, "dB");
        DeviceRules.Range("TX attenuation minimum", c.AttenMinDb, 0, c.ReferenceAttenDb, "dB");
        DeviceRules.Range("TX attenuation maximum", c.AttenMaxDb, c.ReferenceAttenDb, caps.TxAttenMaxDb, "dB");
        DeviceRules.Range("sample rate", c.SampleRateHz, caps.RateMinHz, caps.RateMaxHz, "Hz");
        DeviceRules.Range("bandwidth", c.BandwidthHz, caps.BandwidthMinHz, caps.BandwidthMaxHz, "Hz");
        DeviceRules.Range("warm-up", c.WarmUpSeconds, 0, 3600, "s");
        DeviceRules.Range("averages", c.Averages, 1, 100, "");
        DeviceRules.Range("amplitude", c.AmplitudeDbfs, -40, -1, "dBFS");
        if (!System.Numerics.BitOperations.IsPow2(c.FftSize) || c.FftSize is < 1024 or > 65536)
            throw new ArgumentException("FFT size must be a power of two from 1024 to 65536.");
        int m = Math.Max(8, (int)Math.Round(c.OffsetHz / 2 / (c.SampleRateHz / c.FftSize)));
        if (5 * m >= c.FftSize / 2 - 8 || 3 * m * c.SampleRateHz / c.FftSize > c.BandwidthHz / 2)
            throw new ArgumentException("The CW offset is too large for this sample rate and bandwidth.");
        _ = SelfCalConfig.Grid(c.StartHz, c.StopHz, c.StepHz);
        _ = SelfCalConfig.Grid(c.GainMinDb, c.GainMaxDb, c.GainStepDb);
        _ = SelfCalConfig.Grid(c.AttenMinDb, c.AttenMaxDb, c.AttenStepDb);
    }

    public static int Measurements(SelfCalConfig c)
    {
        int f = SelfCalConfig.Grid(c.StartHz, c.StopHz, c.StepHz).Length;
        int g = SelfCalConfig.Grid(c.GainMinDb, c.GainMaxDb, c.GainStepDb).Length;
        int a = SelfCalConfig.Grid(c.AttenMinDb, c.AttenMaxDb, c.AttenStepDb).Length;
        return 2 * (f + g + a) + 12;
    }

    public void Start(Instrument instrument, SelfCalConfig c)
    {
        lock (_gate)
        {
            if (_state is CalState.Running or CalState.Paused) throw new InvalidOperationException("A calibration is already running.");
            Check(c, instrument.Caps);
            var reservation = instrument.Reserve("self-calibration", transmit: true);
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(reservation.Aborted);
            (_state, _done, _result) = (CalState.Running, 0, null);
            _total = Measurements(c);
            _estimate = _total * (c.Averages * c.FftSize / c.SampleRateHz + (instrument.Caps.Simulated ? 0.005 : 0.15));
            _log.Clear();
            _resume.Set();
            var token = _cancel.Token;
            Completion = Task.Run(() => Execute(reservation, c, token));
        }
    }

    public void Pause() { lock (_gate) if (_state == CalState.Running) { _state = CalState.Paused; _resume.Reset(); } }
    public void Resume() { lock (_gate) if (_state == CalState.Paused) { _state = CalState.Running; _resume.Set(); } }
    public void Abort() { lock (_gate) { _cancel?.Cancel(); _resume.Set(); } }

    private void Note(string text) { lock (_gate) { _message = text; _log.Add($"{DateTime.Now:HH:mm:ss} {text}"); } }

    private void Execute(Instrument.Reservation device, SelfCalConfig c, CancellationToken ct)
    {
        CalState end;
        string message;
        try
        {
            var profile = Calibrate(device, c, ct);
            repository.Save(profile);
            lock (_gate) _result = profile;
            (end, message) = (CalState.Completed, (profile.Passed ? "Passed" : "Completed but FAILED validation") + $". Saved as {profile.Id}.");
        }
        catch (OperationCanceledException) { (end, message) = (CalState.Aborted, "Aborted."); }
        catch (IOException e) { (end, message) = (CalState.Failed, "Communication with the device failed: " + e.Message); }
        catch (Exception e) { (end, message) = (CalState.Failed, e.Message); }         // a run must never stay "running"
        try { device.AllTxOff(); }
        catch (Exception e) { message += " RF OFF NOT CONFIRMED: " + e.Message; end = CalState.Failed; }
        finally { device.Dispose(); }
        Note(message);
        lock (_gate) _state = end;
    }

    private SelfCalProfile Calibrate(Instrument.Reservation device, SelfCalConfig c, CancellationToken ct)
    {
        var loop = new LoopbackCalibrationService(device, c);
        var raw = new List<Measurement>();
        var repeats = new List<Measurement>();
        var freqs = SelfCalConfig.Grid(c.StartHz, c.StopHz, c.StepHz);
        var gains = SelfCalConfig.Grid(c.GainMinDb, c.GainMaxDb, c.GainStepDb);
        var attens = SelfCalConfig.Grid(c.AttenMinDb, c.AttenMaxDb, c.AttenStepDb);
        double f0 = freqs[freqs.Length / 2], g0 = c.ReferenceGainDb, a0 = c.ReferenceAttenDb;
        double maxAtten = device.Caps.TxAttenMaxDb;

        Measurement Take(string purpose, double f, double gain, double atten)
        {
            _resume.Wait(ct);
            var m = loop.Measure(purpose, f, gain, atten, ct);
            raw.Add(m);
            lock (_gate) { _done++; _total = Math.Max(_total, _done); }
            return m;
        }
        Measurement Repeat(string purpose)
        {
            var m = Take(purpose, f0, g0, a0);
            if (!m.Valid) throw new InvalidOperationException($"The reference measurement is {m.Rejected}. Check the cable and attenuator.");
            repeats.Add(m);
            return m;
        }

        Note("Probing at maximum attenuation and minimum gain.");
        var probe = Take("probe", f0, c.GainMinDb, maxAtten);
        if (probe.Rejected is "clipped" or "near full scale (compression risk)")
            throw new InvalidOperationException("The receiver is already overloaded at the weakest setting. Check the connection.");
        var reference = Repeat("reference");
        if (c.WarmUpSeconds > 0)
        {
            Note($"Warm-up for {c.WarmUpSeconds:F0} s.");
            var until = DateTime.UtcNow.AddSeconds(c.WarmUpSeconds);
            while (DateTime.UtcNow < until)
            {
                Repeat("warm-up");
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(1));
            }
            reference = Repeat("reference");
        }

        // Alternatives for the other knob, used only where the primary setting clips or drowns in noise.
        double[] attenChoices = new[] { a0, a0 - 20, c.AttenMinDb, a0 + 20 }
            .Select(v => Math.Clamp(v, c.AttenMinDb, c.AttenMaxDb)).Distinct().ToArray();
        double[] gainChoices = new[] { g0, g0 + 20, c.GainMaxDb, g0 - 20 }
            .Select(v => Math.Clamp(v, c.GainMinDb, c.GainMaxDb)).Distinct().ToArray();
        List<Stitched> RxSweep(IReadOnlyList<double> values, string purpose) =>
            OverlapSweep.Run(values, attenChoices, (gain, atten) => Take(purpose, f0, gain, atten), Note);
        List<Stitched> TxSweep(IReadOnlyList<double> values, string purpose) =>
            OverlapSweep.Run(values, gainChoices, (atten, gain) => Take(purpose, f0, gain, atten), Note);

        Note("RX gain sweep.");
        var rx = RxGainCalibrationService.Table(RxSweep(gains, "rx-gain"), g0, reference.ToneDbfs);
        Repeat("repeat");

        Note("TX attenuation sweep.");
        var tx = TxAttenuationCalibrationService.Table(TxSweep(attens, "tx-atten"), a0, reference.ToneDbfs);
        Repeat("repeat");

        // A compressing path follows its own curve, so a fixed 6 dB step at the strongest level used must still be 6 dB.
        var top = raw.Where(m => m.Valid).MaxBy(m => m.ToneDbfs)!;
        if (top.TxAttenDb + 6 <= maxAtten)
        {
            var lower = Take("linearity", top.FrequencyHz, top.RxGainDb, top.TxAttenDb + 6);
            double step = top.ToneDbfs - lower.ToneDbfs;
            if (Math.Abs(step - 6) > 1)
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"Compression: a 6 dB step at {top.ToneDbfs:F0} dBFS measured {step:F1} dB. Add attenuation or lower the RX gain range."));
        }

        Note("Frequency sweep.");
        var response = freqs.Select(f => Take("flatness", f, g0, a0)).ToArray();
        var flat = FrequencyFlatnessCalibrationService.Table(response, reference, c);
        Repeat("repeat");

        Note("Validation on points that were not used.");
        var points = new List<ValidationPoint>();
        var baseline = Repeat("validation-reference");
        // Midpoints were never calibrated. Each validation sweep carries its own reference and range links.
        void Check(string category, string purpose, double at0, double[] held, Func<IReadOnlyList<double>, string, List<Stitched>> sweep,
            double slope, CorrectionTable table)
        {
            var got = sweep([at0, .. held], purpose).ToDictionary(x => x.At, x => x.LevelDb);
            foreach (var at in held)
            {
                bool measured = got.TryGetValue(at, out var level) & got.TryGetValue(at0, out var zero);
                double error = measured ? level - zero - slope * (at - at0) : 0;
                var fix = table.Lookup(at);
                points.Add(new(category, at, error, error + (fix ?? 0), measured && fix is not null));
            }
        }
        Check("RX gain", "validate-rx", g0, SelfCalConfig.Midpoints(gains, 1), RxSweep, 1, rx);
        Check("TX attenuation", "validate-tx", a0, SelfCalConfig.Midpoints(attens, 0.25), TxSweep, -1, tx);
        foreach (var f in SelfCalConfig.Midpoints(freqs, 1))
        {
            var m = Take("validate-flatness", f, g0, a0);
            double error = FrequencyFlatnessCalibrationService.Response(m, baseline, c);
            var fix = flat.Lookup(f);
            points.Add(new("Flatness", f, error, error + (fix ?? 0), m.Valid && fix is not null));
        }
        var again = Enumerable.Range(0, 4).Select(_ => Repeat("repeatability")).Append(baseline).ToArray();
        double mean = again.Average(m => m.ToneDbfs);
        var results = new[]
        {
            CalibrationValidationService.Summarize("RX gain", points, c.GainToleranceDb),
            CalibrationValidationService.Summarize("TX attenuation", points, c.AttenToleranceDb),
            CalibrationValidationService.Summarize("Flatness", points, c.FlatnessToleranceDb),
        };
        var now = DateTimeOffset.UtcNow;
        var serial = new string(device.Caps.Serial.Where(char.IsAsciiLetterOrDigit).TakeLast(8).ToArray());
        return new SelfCalProfile
        {
            Id = $"{(device.Caps.Simulated ? "sim" : "hw")}-{serial}-{now:yyyyMMdd-HHmmss-fff}",
            Serial = device.Caps.Serial, Firmware = device.Caps.Firmware, Simulated = device.Caps.Simulated, Created = now,
            ChannelMapping = $"TX{c.TxChannel} -> RX{c.RxChannel}", TemperatureC = reference.TemperatureC,
            ReferenceFrequencyHz = f0, Settings = c, RelativeRxGain = rx, RelativeTxAttenuation = tx, CombinedFlatness = flat,
            CombinedDrift = TemperatureCompensationService.Fit(repeats), Reference = reference, Raw = [.. raw], ValidationPoints = [.. points],
            Validation = results, RepeatabilityDb = Math.Sqrt(again.Average(m => (m.ToneDbfs - mean) * (m.ToneDbfs - mean))),
            Passed = results.All(r => r.Passed),
        };
    }
}
