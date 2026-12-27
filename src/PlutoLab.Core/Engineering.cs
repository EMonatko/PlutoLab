using System.Globalization;

namespace PlutoLab.Core;

/// <summary>Physical quantity of a parameter. Canonical units: Hz, s, dB, dBFS, dBm, degrees, percent.</summary>
public enum Quantity { Frequency, Time, Decibel, Dbfs, Dbm, Angle, Percent }

public sealed record EngUnit(string Symbol, double Factor);

/// <summary>Allowed range of one parameter, in canonical units.</summary>
public sealed record Limits(double Min, double Max, double Resolution, double Step)
{
    public double Round(double v) => Resolution > 0 ? Math.Round(v / Resolution) * Resolution : v;
    public double Clamp(double v) => Math.Clamp(Round(v), Min, Math.Max(Min, Max));
    public bool Contains(double v) => double.IsFinite(v) && v >= Min - Resolution / 2 && v <= Max + Resolution / 2;
}

public static class Engineering
{
    private static readonly EngUnit[] Frequency = [new("Hz", 1), new("kHz", 1e3), new("MHz", 1e6), new("GHz", 1e9)];
    private static readonly EngUnit[] Time = [new("ns", 1e-9), new("µs", 1e-6), new("ms", 1e-3), new("s", 1)];

    public static IReadOnlyList<EngUnit> Units(Quantity q) => q switch
    {
        Quantity.Frequency => Frequency,
        Quantity.Time => Time,
        Quantity.Decibel => [new("dB", 1)],
        Quantity.Dbfs => [new("dBFS", 1)],
        Quantity.Dbm => [new("dBm", 1)],
        Quantity.Angle => [new("deg", 1)],
        _ => [new("%", 1)],
    };

    /// <summary>The unit that shows the value as a number of at least 1 where possible.</summary>
    public static EngUnit Best(Quantity q, double canonical)
    {
        var units = Units(q);
        if (canonical == 0) return units[q == Quantity.Frequency ? 2 : 0];
        return units.LastOrDefault(u => Math.Abs(canonical) >= u.Factor * (1 - 1e-12)) ?? units[0];
    }

    public static string Number(double canonical, EngUnit unit) =>
        (canonical / unit.Factor).ToString("0.#########", CultureInfo.InvariantCulture);

    public static string Display(Quantity q, double canonical)
    {
        var unit = Best(q, canonical);
        return $"{(canonical / unit.Factor).ToString("0.######", CultureInfo.InvariantCulture)} {unit.Symbol}";
    }

    /// <summary>
    /// Parses "2.4 GHz", "100k" or a bare number in the selected unit. Invariant decimal point only,
    /// with no thousands separators, so "1,000" can never silently become 1.
    /// </summary>
    public static bool TryParse(Quantity q, string text, EngUnit selected, out double canonical, out EngUnit unit)
    {
        canonical = 0;
        unit = selected;
        var s = text.Trim();
        int i = s.Length;
        while (i > 0 && (char.IsLetter(s[i - 1]) || s[i - 1] == '%')) i--;
        var suffix = s[i..];
        if (suffix.Length > 0)
        {
            var found = Units(q).FirstOrDefault(u => Matches(q, u.Symbol, suffix));
            if (found is null) return false;
            unit = found;
        }
        if (!double.TryParse(s[..i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return false;
        canonical = number * unit.Factor;
        return double.IsFinite(canonical);
    }

    private static bool Matches(Quantity q, string symbol, string typed)
    {
        if (string.Equals(symbol, typed, StringComparison.OrdinalIgnoreCase)) return true;
        if (q == Quantity.Frequency && typed.Length == 1) return symbol.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && symbol != "Hz";
        if (q == Quantity.Time) return symbol == "µs" && (typed.Equals("us", StringComparison.OrdinalIgnoreCase) || typed == "μs");
        return false;
    }
}

/// <summary>Limits derived from the device capabilities and the current settings.</summary>
public static class InstrumentLimits
{
    private const double HannEnbwBins = 1.5;
    private const double TxUsable = 0.45;           // same bound DeviceRules applies to tone offsets

    public static Limits Center(DeviceCaps c, double spanHz) =>
        new(c.LoMinHz, c.LoMaxHz, 1, spanHz > 0 ? Math.Max(1, spanHz / 10) : 1e6);

    public static Limits Span(DeviceCaps c, double spanHz) =>
        new(1000, c.LoMaxHz - c.LoMinHz, 1, Math.Max(1000, spanHz / 10));

    /// <summary>With a known sample rate the range is what the FFT sizes can actually produce.</summary>
    public static Limits Rbw(double? sampleRateHz, bool swept, double currentHz)
    {
        double min = 1, max = 10e6;
        if (sampleRateHz is > 0 and var fs)
        {
            min = Math.Ceiling(HannEnbwBins * fs / (swept ? 16384 : 65536));
            max = Math.Min(max, Math.Floor(HannEnbwBins * fs / 64));
        }
        return new(min, max, 1, Math.Max(1, Math.Round(currentHz / 10)));
    }

    public static Limits Vbw(double currentHz) => new(1, 10e6, 1, Math.Max(1, Math.Round(currentHz / 10)));
    public static Limits RefLevel(double dbPerDiv) => new(-200, 100, 0.1, dbPerDiv);
    public static Limits Scale() => new(0.1, 30, 0.1, 1);
    public static Limits RxGain(DeviceCaps c) => new(c.GainMinDb, c.GainMaxDb, 1, 1);

    public static Limits TxLo(DeviceCaps c) => new(c.LoMinHz, c.LoMaxHz, 1, 1e6);

    public static Limits TxOffset(double sampleRateHz, GenChannel g)
    {
        double max = Math.Floor(sampleRateHz * TxUsable - (g.Kind == "TTONE" ? g.SpacingHz / 2 : 0));
        return new(-max, max, 1, 100e3);
    }

    /// <summary>Setting a channel frequency moves the LO and keeps the digital offset.</summary>
    public static Limits TxFrequency(DeviceCaps c, GenChannel g) => new(c.LoMinHz + g.OffsetHz, c.LoMaxHz + g.OffsetHz, 1, 1e6);

    public static Limits TxAmplitude() => new(-100, 0, 0.01, 1);
    public static Limits TxAttenuation(DeviceCaps c) => new(0, c.TxAttenMaxDb, 0.25, 0.25);
    public static Limits Phase() => new(-360, 360, 0.1, 1);

    public static Limits Spacing(double sampleRateHz, GenChannel g) =>
        new(1, Math.Max(1, Math.Floor(2 * (sampleRateHz * TxUsable - Math.Abs(g.OffsetHz)))), 1, 10e3);
}
