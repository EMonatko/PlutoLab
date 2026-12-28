using System.Numerics;

namespace PlutoLab.Core;

/// <summary>Limits reported by (or simulated for) a device. Frequencies in Hz, gains in dB.</summary>
public sealed record DeviceCaps(
    string Model, string Serial, string Firmware, bool Simulated,
    int RxCount, int TxCount,
    double LoMinHz, double LoMaxHz,
    double RateMinHz, double RateMaxHz,
    double BandwidthMinHz, double BandwidthMaxHz,
    double GainMinDb, double GainMaxDb,
    double TxAttenMaxDb);

/// <summary>Both RX paths share one LO, rate and bandwidth; gain is per path.</summary>
public sealed record RxConfig(double LoHz, double SampleRateHz, double BandwidthHz, double Gain1Db, double Gain2Db);

/// <summary>Samples are complex, normalised so that ADC full scale is magnitude 1.</summary>
public sealed record SampleFrame(
    Complex[][] Channels, RxConfig Config, long Revision, DateTimeOffset Time, bool Overload, bool Simulated);

public enum OutputState { Off, Arming, On, Stopping, Unknown }

/// <summary>One TX path. Either a set of DDS tones or a cyclic IQ buffer (Iq != null).</summary>
public sealed record TxTone(double OffsetHz, double Amplitude, double PhaseDeg);
public sealed record TxChannelPlan(int Channel, double AttenDb, TxTone[] Tones, Complex[]? Iq);
public sealed record TxPlan(double LoHz, double SampleRateHz, TxChannelPlan[] Channels);

public interface IPlutoDevice : IDisposable
{
    DeviceCaps Caps { get; }
    /// <summary>Applies an RX configuration and returns what the device actually accepted.</summary>
    RxConfig ConfigureRx(RxConfig requested);
    SampleFrame Capture(int samples, CancellationToken ct = default);
    /// <summary>Replaces all output with the plan. Channels absent from the plan are silent.</summary>
    void StartTx(TxPlan plan);
    /// <summary>Silences every source. Must be safe to call at any time.</summary>
    void AllTxOff();
}

/// <summary>Optional: a device that reports its transceiver temperature.</summary>
public interface ITemperatureSensor
{
    /// <summary>Degrees Celsius, or null when the reading is not available.</summary>
    double? TemperatureC { get; }
}

public static class DeviceRules
{
    public static RxConfig Validate(DeviceCaps c, RxConfig r)
    {
        Range("RX LO", r.LoHz, c.LoMinHz, c.LoMaxHz, "Hz");
        Range("sample rate", r.SampleRateHz, c.RateMinHz, c.RateMaxHz, "Hz");
        Range("RF bandwidth", r.BandwidthHz, c.BandwidthMinHz, c.BandwidthMaxHz, "Hz");
        Range("RX1 gain", r.Gain1Db, c.GainMinDb, c.GainMaxDb, "dB");
        Range("RX2 gain", r.Gain2Db, c.GainMinDb, c.GainMaxDb, "dB");
        return r;
    }

    public static void Validate(DeviceCaps c, TxPlan p)
    {
        Range("TX LO", p.LoHz, c.LoMinHz, c.LoMaxHz, "Hz");
        Range("TX sample rate", p.SampleRateHz, c.RateMinHz, c.RateMaxHz, "Hz");
        foreach (var ch in p.Channels)
        {
            if (ch.Channel < 0 || ch.Channel >= c.TxCount)
                throw new InvalidOperationException($"TX{ch.Channel + 1} is not available ({c.TxCount} TX channel(s)).");
            Range("TX attenuation", ch.AttenDb, 0, c.TxAttenMaxDb, "dB");
            double peak = 0;
            foreach (var t in ch.Tones)
            {
                Range("TX offset", Math.Abs(t.OffsetHz), 0, p.SampleRateHz * 0.45, "Hz");
                Range("TX amplitude", t.Amplitude, 0, 1, "of full scale");
                peak += t.Amplitude;
            }
            if (ch.Iq is { } iq) peak = iq.Length == 0 ? 0 : iq.Max(z => Math.Max(Math.Abs(z.Real), Math.Abs(z.Imaginary)));
            if (peak > 1.0 + 1e-9) throw new InvalidOperationException($"TX{ch.Channel + 1} would clip (peak {peak:F3} > 1).");
        }
    }

    public static void Range(string name, double v, double min, double max, string unit)
    {
        if (!double.IsFinite(v) || v < min || v > max)
            throw new ArgumentOutOfRangeException(name, FormattableString.Invariant(
                $"{name} {v} {unit} is outside {min}..{max} {unit}."));
    }
}
