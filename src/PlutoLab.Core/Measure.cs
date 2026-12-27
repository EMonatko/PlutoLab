using System.Numerics;

namespace PlutoLab.Core;

public sealed record PowerResult(double PowerDb, double DensityDbHz, bool Valid, string Note);
public sealed record ObwResult(double LowHz, double HighHz, double WidthHz, bool Valid, string Note);
/// <summary>Rejection is positive dB (wanted minus unwanted). LowerBound: unwanted was at the noise floor.</summary>
public sealed record Rejection(double Db, double Hz, bool LowerBound, bool Valid, string Note);
public sealed record DualResult(double GainDb, double PhaseDeg, double Coherence, bool Valid, string Note);
public sealed record LimitPoint(double FrequencyHz, double LevelDb);

public static class Measure
{
    /// <summary>
    /// Integrated power over [lo, hi]. Each bin is a cell of one bin width; partial cells count by overlap.
    /// The sum is divided by the window's ENBW in bins.
    /// </summary>
    public static PowerResult ChannelPower(Spectrum s, double lo, double hi, bool overload = false)
    {
        if (s.Length < 2 || !(hi > lo)) return new(double.NaN, double.NaN, false, "invalid limits");
        double bin = s.FrequencyHz[1] - s.FrequencyHz[0];
        double sum = 0, covered = 0;
        for (int i = 0; i < s.Length; i++)
        {
            double overlap = Math.Min(hi, s.FrequencyHz[i] + bin / 2) - Math.Max(lo, s.FrequencyHz[i] - bin / 2);
            if (overlap <= 0 || double.IsNaN(s.Power[i])) continue;
            sum += s.Power[i] * overlap / bin;
            covered += overlap;
        }
        if (covered < (hi - lo) * 0.999) return new(double.NaN, double.NaN, false, "channel not fully covered");
        double power = sum * bin / s.EnbwHz;
        return new(Db.FromPower(power), Db.FromPower(power / (hi - lo)), !overload, overload ? "clipped input" : "");
    }

    public static ObwResult OccupiedBandwidth(Spectrum s, double percent = 99)
    {
        if (percent is <= 0 or >= 100) return new(0, 0, 0, false, "percent must be in (0,100)");
        if (s.Length < 2 || s.Power.Any(double.IsNaN)) return new(0, 0, 0, false, "trace has gaps");
        double bin = s.FrequencyHz[1] - s.FrequencyHz[0], total = s.Power.Sum(), tail = total * (100 - percent) / 200;
        double Edge(int start, int dir)
        {
            double acc = 0;
            for (int i = start; i >= 0 && i < s.Length; i += dir)
            {
                if (acc + s.Power[i] >= tail)
                    return s.FrequencyHz[i] + dir * bin * ((tail - acc) / s.Power[i] - 0.5);
                acc += s.Power[i];
            }
            return s.FrequencyHz[start];
        }
        double l = Edge(0, 1), h = Edge(s.Length - 1, -1);
        return new(l, h, h - l, total > 0, total > 0 ? "" : "no power");
    }

    /// <summary>Adjacent channel power ratios in dBc (negative = below the carrier).</summary>
    public static (double LowerDbc, double UpperDbc, bool Valid) Acpr(Spectrum s, double carrierHz, double bwHz, double spacingHz)
    {
        var c = ChannelPower(s, carrierHz - bwHz / 2, carrierHz + bwHz / 2);
        var l = ChannelPower(s, carrierHz - spacingHz - bwHz / 2, carrierHz - spacingHz + bwHz / 2);
        var u = ChannelPower(s, carrierHz + spacingHz - bwHz / 2, carrierHz + spacingHz + bwHz / 2);
        return (l.PowerDb - c.PowerDb, u.PowerDb - c.PowerDb, c.Valid && l.Valid && u.Valid);
    }

    /// <summary>Signal in the channel over the median noise density scaled to the same bandwidth.</summary>
    public static (double SnrDb, bool Valid) Snr(Spectrum s, double carrierHz, double bwHz)
    {
        var c = ChannelPower(s, carrierHz - bwHz / 2, carrierHz + bwHz / 2);
        var outside = Enumerable.Range(0, s.Length)
            .Where(i => !double.IsNaN(s.Power[i]) && Math.Abs(s.FrequencyHz[i] - carrierHz) > bwHz / 2)
            .Select(i => s.Power[i]).Order().ToArray();
        if (!c.Valid || outside.Length < 8) return (double.NaN, false);
        double density = outside[outside.Length / 2] / Math.Log(2) / s.EnbwHz;   // median of exponential noise
        double noise = density * bwHz;
        return (Db.FromPower(Math.Max(Db.ToPower(c.PowerDb) - noise, 1e-30) / noise), true);
    }

    public static double NoiseFloor(Spectrum s)
    {
        var v = s.Power.Where(x => !double.IsNaN(x)).Order().ToArray();
        return v.Length == 0 ? double.NaN : v[v.Length / 2] / Math.Log(2);
    }

    /// <summary>Highest bin within ±window of a frequency, or -1 when the frequency is not covered.</summary>
    private static int PeakNear(Spectrum s, double hz, double window)
    {
        if (s.Length == 0 || hz < s.FrequencyHz[0] || hz > s.FrequencyHz[^1]) return -1;
        int best = -1;
        for (int i = 0; i < s.Length; i++)
            if (Math.Abs(s.FrequencyHz[i] - hz) <= window && !double.IsNaN(s.Power[i])
                && (best < 0 || s.Power[i] > s.Power[best])) best = i;
        return best;
    }

    private static Rejection Ratio(Spectrum s, double wantedHz, double unwantedHz, double window, bool overload)
    {
        if (Math.Abs(wantedHz - unwantedHz) <= 2 * window) return new(double.NaN, unwantedHz, false, false, "products overlap");
        int w = PeakNear(s, wantedHz, window), u = PeakNear(s, unwantedHz, window);
        if (w < 0 || u < 0) return new(double.NaN, unwantedHz, false, false, "not covered by the trace");
        bool bound = s.Power[u] < NoiseFloor(s) * 10;
        return new(s.LevelDb(w) - s.LevelDb(u), s.FrequencyHz[u], bound, !overload, overload ? "clipped input" : "");
    }

    /// <summary>Carrier (LO leakage) rejection: wanted sideband over the level at the LO.</summary>
    public static Rejection Crr(Spectrum s, double loHz, double offsetHz, double windowHz, bool overload = false)
        => Ratio(s, loHz + offsetHz, loHz, windowHz, overload);

    /// <summary>Image rejection: wanted sideband over its mirror about the LO.</summary>
    public static Rejection Irr(Spectrum s, double loHz, double offsetHz, double windowHz, bool overload = false)
        => Ratio(s, loHz + offsetHz, loHz - offsetHz, windowHz, overload);

    /// <summary>Harmonics of the baseband offset about the LO, as rejection relative to the fundamental.</summary>
    public static Rejection[] Harmonics(Spectrum s, double loHz, double offsetHz, int highest, double windowHz)
        => Enumerable.Range(2, Math.Max(0, highest - 1))
            .Select(n => Ratio(s, loHz + offsetHz, loHz + n * offsetHz, windowHz, false)).ToArray();

    /// <summary>Third-order products 2f1−f2 and 2f2−f1, relative to the stronger tone.</summary>
    public static (Rejection Lower, Rejection Upper) Imd3(Spectrum s, double f1, double f2, double windowHz)
    {
        if (f1 > f2) (f1, f2) = (f2, f1);
        int a = PeakNear(s, f1, windowHz), b = PeakNear(s, f2, windowHz);
        double strong = a >= 0 && b >= 0 && s.Power[b] > s.Power[a] ? f2 : f1;
        return (Ratio(s, strong, 2 * f1 - f2, windowHz, false), Ratio(s, strong, 2 * f2 - f1, windowHz, false));
    }

    public static Rejection WorstSpur(Spectrum s, double carrierHz, double excludeHz)
    {
        int c = PeakNear(s, carrierHz, excludeHz);
        if (c < 0) return new(double.NaN, carrierHz, false, false, "carrier not covered");
        int spur = -1;
        for (int i = 0; i < s.Length; i++)
            if (Math.Abs(s.FrequencyHz[i] - carrierHz) > excludeHz && !double.IsNaN(s.Power[i])
                && (spur < 0 || s.Power[i] > s.Power[spur])) spur = i;
        if (spur < 0) return new(double.NaN, carrierHz, false, false, "nothing outside the exclusion");
        return new(s.LevelDb(c) - s.LevelDb(spur), s.FrequencyHz[spur], s.Power[spur] < NoiseFloor(s) * 10, true, "");
    }

    /// <summary>
    /// RX2 relative to RX1 from aligned samples: H = Σ r2·conj(r1) / Σ|r1|². Relative phase only;
    /// assumes both paths were sampled simultaneously on one LO.
    /// </summary>
    public static DualResult Dual(ReadOnlySpan<Complex> r1, ReadOnlySpan<Complex> r2, double minReferenceDb = -60)
    {
        if (r1.Length == 0 || r1.Length != r2.Length) return new(double.NaN, double.NaN, 0, false, "channels not aligned");
        Complex cross = 0;
        double p1 = 0, p2 = 0;
        for (int i = 0; i < r1.Length; i++)
        {
            cross += r2[i] * Complex.Conjugate(r1[i]);
            p1 += r1[i].Real * r1[i].Real + r1[i].Imaginary * r1[i].Imaginary;
            p2 += r2[i].Real * r2[i].Real + r2[i].Imaginary * r2[i].Imaginary;
        }
        if (Db.FromPower(p1 / r1.Length) < minReferenceDb) return new(double.NaN, double.NaN, 0, false, "reference too weak");
        double coherence = p2 > 0 ? cross.Magnitude * cross.Magnitude / (p1 * p2) : 0;
        var h = cross / p1;
        bool ok = coherence >= 0.8;
        return new(20 * Math.Log10(Math.Max(h.Magnitude, 1e-15)), h.Phase * 180 / Math.PI, coherence, ok,
            ok ? "" : "channels not coherent");
    }

    /// <summary>True when every covered bin is at or below the piecewise-linear limit.</summary>
    public static (bool Pass, double WorstMarginDb, double WorstHz, bool Valid) Limit(Spectrum s, IReadOnlyList<LimitPoint> line)
    {
        double worst = double.PositiveInfinity, at = 0;
        int seg = 0;
        for (int i = 0; i < s.Length; i++)
        {
            double f = s.FrequencyHz[i];
            if (double.IsNaN(s.Power[i]) || line.Count < 2 || f < line[0].FrequencyHz || f > line[^1].FrequencyHz) continue;
            while (seg < line.Count - 2 && f > line[seg + 1].FrequencyHz) seg++;
            var (a, b) = (line[seg], line[seg + 1]);
            double limit = a.LevelDb + (b.LevelDb - a.LevelDb) * (f - a.FrequencyHz) / (b.FrequencyHz - a.FrequencyHz);
            double margin = limit - s.LevelDb(i);
            if (margin < worst) { worst = margin; at = f; }
        }
        return double.IsPositiveInfinity(worst) ? (false, double.NaN, 0, false) : (worst >= -1e-9, worst, at, true);
    }
}
