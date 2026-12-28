using System.Numerics;

namespace PlutoLab.Core;

public sealed record SimTone(double FrequencyHz, double Amplitude, double PhaseDeg = 0);

/// <summary>
/// Errors of a loopback path, all zero at the reference state (40 dB gain, 40 dB attenuation, 2.4 GHz, 40 °C),
/// so they only show when a setting moves away from it.
/// </summary>
public sealed class SimImpairments
{
    public Func<double, double> RxGainErrorDb { get; init; } = _ => 0;
    public Func<double, double> TxAttenErrorDb { get; init; } = _ => 0;
    public Func<double, double> ResponseDb { get; init; } = _ => 0;
    public double DriftDbPerKelvin { get; init; }
    /// <summary>Receiver compression starts here (fraction of full scale) and saturates at twice it; 0 disables.</summary>
    public double CompressionAt { get; init; }
    /// <summary>Relative to the wanted tone; null leaves the product out.</summary>
    public double? LeakageDbc { get; init; }
    public double? ImageDbc { get; init; }
    public double? HarmonicDbc { get; init; }

    public static SimImpairments Typical() => new()
    {
        RxGainErrorDb = g => 0.6 * Math.Sin((g - 40) / 7),
        TxAttenErrorDb = a => 0.4 * Math.Sin((a - 40) / 9),
        ResponseDb = f => 1.5 * Math.Sin((f - 2.4e9) / 180e6),
        DriftDbPerKelvin = -0.02, LeakageDbc = -40, ImageDbc = -45, HarmonicDbc = -55,
    };
}

public sealed class SimOptions
{
    public SimImpairments Impairments { get; set; } = new();
    public double TemperatureC { get; set; } = 40;
    /// <summary>Warm-up: added to the temperature after every capture.</summary>
    public double WarmUpPerCaptureC { get; set; }
    /// <summary>Captures that succeed before the transport fails; negative disables.</summary>
    public int FailAfterCaptures { get; set; } = -1;

    public int Seed { get; init; } = 1;
    public List<SimTone> Tones { get; } = [new(2_400_500_000, 0.25), new(2_401_800_000, 0.025)];
    public double NoiseRms { get; set; } = 3e-4;
    /// <summary>RX2 relative to RX1.</summary>
    public double Rx2GainDb { get; set; } = -6;
    public double Rx2PhaseDeg { get; set; } = 30;
    public bool DcArtifact { get; set; }
    /// <summary>Feed the simulated TX back into RX with this loss; null disables.</summary>
    public double? LoopbackLossDb { get; set; }
    public int RxCount { get; init; } = 2;
    public int FailNextCaptures { get; set; }
}

/// <summary>Seeded, deterministic 2T2R simulator. Everything it produces is flagged Simulated.</summary>
public sealed class SimulatedPluto : IPlutoDevice, ITemperatureSensor
{
    private const double ReferenceGainDb = 40;
    public double? TemperatureC => _o.TemperatureC;
    private readonly SimOptions _o;
    private readonly Random _rng;
    private RxConfig _rx = new(2_400_000_000, 5_000_000, 5_000_000, 30, 30);
    private long _revision, _sample;
    private volatile TxPlan? _tx;

    public SimulatedPluto(SimOptions? options = null)
    {
        _o = options ?? new SimOptions();
        _rng = new Random(_o.Seed);
        Caps = new DeviceCaps("PlutoLab simulator", "SIM", "sim", true, _o.RxCount, _o.RxCount,
            70e6, 6e9, 2_083_333, 61_440_000, 200_000, 56_000_000, -3, 71, 89.75);
    }

    public DeviceCaps Caps { get; }
    public SimOptions Options => _o;
    public TxPlan? ActiveTx => _tx;

    public RxConfig ConfigureRx(RxConfig requested)
    {
        _rx = DeviceRules.Validate(Caps, requested);
        _revision++;
        return _rx;
    }

    public SampleFrame Capture(int samples, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_o.FailNextCaptures > 0) { _o.FailNextCaptures--; throw new IOException("Simulated transport fault."); }
        if (_o.FailAfterCaptures == 0) throw new IOException("Simulated loss of communication.");
        if (_o.FailAfterCaptures > 0) _o.FailAfterCaptures--;
        _o.TemperatureC += _o.WarmUpPerCaptureC;

        var tones = new List<SimTone>(_o.Tones);
        if (_o.LoopbackLossDb is { } loss && _tx is { } tx)
            foreach (var ch in tx.Channels)
                foreach (var t in ch.Tones)
                {
                    var e = _o.Impairments;
                    double f = tx.LoHz + t.OffsetHz;
                    double db = -ch.AttenDb + e.TxAttenErrorDb(ch.AttenDb) - loss + e.ResponseDb(f)
                                + _rx.Gain1Db - ReferenceGainDb + e.RxGainErrorDb(_rx.Gain1Db)
                                + e.DriftDbPerKelvin * (_o.TemperatureC - 40);
                    double a = t.Amplitude * Db.ToAmplitude(db);
                    tones.Add(new SimTone(f, a, t.PhaseDeg));
                    void Product(double hz, double? dbc) { if (dbc is { } d) tones.Add(new SimTone(hz, a * Db.ToAmplitude(d))); }
                    Product(tx.LoHz, e.LeakageDbc);
                    Product(tx.LoHz - t.OffsetHz, e.ImageDbc);
                    Product(tx.LoHz + 2 * t.OffsetHz, e.HarmonicDbc);
                }

        var data = new Complex[Caps.RxCount][];
        for (int c = 0; c < data.Length; c++) data[c] = new Complex[samples];

        double fs = _rx.SampleRateHz;
        foreach (var t in tones)
        {
            double off = t.FrequencyHz - _rx.LoHz;
            if (Math.Abs(off) >= fs / 2) continue;          // analogue anti-alias filter
            double w = 2 * Math.PI * off / fs, p0 = t.PhaseDeg * Math.PI / 180;
            for (int n = 0; n < samples; n++)
            {
                double p = p0 + w * (_sample + n);
                var v = Complex.FromPolarCoordinates(t.Amplitude, p);
                data[0][n] += v;
                if (data.Length > 1)
                    data[1][n] += v * Complex.FromPolarCoordinates(Db.ToAmplitude(_o.Rx2GainDb), _o.Rx2PhaseDeg * Math.PI / 180);
            }
        }

        bool overload = false;
        for (int c = 0; c < data.Length; c++)
            for (int n = 0; n < samples; n++)
            {
                var z = data[c][n] + new Complex(Gauss(), Gauss()) * (_o.NoiseRms / Math.Sqrt(2));
                if (_o.DcArtifact) z += 0.02;
                if (_o.Impairments.CompressionAt is > 0 and var knee && z.Magnitude > knee)
                    z *= knee * (1 + Math.Tanh((z.Magnitude - knee) / knee)) / z.Magnitude;
                double re = Math.Clamp(z.Real, -1, 1), im = Math.Clamp(z.Imaginary, -1, 1);
                overload |= re != z.Real || im != z.Imaginary;
                data[c][n] = new Complex(re, im);
            }
        _sample += samples;
        return new SampleFrame(data, _rx, _revision, DateTimeOffset.UtcNow, overload, true);
    }

    private double Gauss() =>
        Math.Sqrt(-2 * Math.Log(1 - _rng.NextDouble())) * Math.Cos(2 * Math.PI * _rng.NextDouble());

    public void StartTx(TxPlan plan) { DeviceRules.Validate(Caps, plan); _tx = plan; }
    public void AllTxOff() => _tx = null;
    public void Dispose() => AllTxOff();
}
