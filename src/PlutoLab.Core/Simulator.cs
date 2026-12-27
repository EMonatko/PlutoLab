using System.Numerics;

namespace PlutoLab.Core;

public sealed record SimTone(double FrequencyHz, double Amplitude, double PhaseDeg = 0);

public sealed class SimOptions
{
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
public sealed class SimulatedPluto : IPlutoDevice
{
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

        var tones = new List<SimTone>(_o.Tones);
        if (_o.LoopbackLossDb is { } loss && _tx is { } tx)
            foreach (var ch in tx.Channels)
                foreach (var t in ch.Tones)
                    tones.Add(new SimTone(tx.LoHz + t.OffsetHz, t.Amplitude * Db.ToAmplitude(-ch.AttenDb - loss), t.PhaseDeg));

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
