using System.Globalization;
using System.Text;

namespace PlutoLab.Core;

public enum TraceMode { ClearWrite, MaxHold, MinHold, Average }
public enum Detector { Peak, NegativePeak, Sample, Rms }

/// <summary>Accumulates spectra in linear power. Any change of axis or settings restarts it.</summary>
public sealed class Trace
{
    private double[]? _acc;
    private Spectrum? _axis;
    private int _count;
    public TraceMode Mode { get; private set; } = TraceMode.ClearWrite;
    public int AverageCount { get; set; } = 100;
    public int Count => _count;
    public Spectrum? Current => _axis is null ? null : _axis with { Power = (double[])_acc!.Clone() };

    public void SetMode(TraceMode m) { Mode = m; Reset(); }
    public void Reset() { _acc = null; _axis = null; _count = 0; }

    public void Add(Spectrum s)
    {
        if (_axis is null || _axis.Length != s.Length || _axis.EnbwHz != s.EnbwHz
            || (s.Length > 0 && (_axis.FrequencyHz[0] != s.FrequencyHz[0] || _axis.FrequencyHz[^1] != s.FrequencyHz[^1])))
            Reset();
        _axis = s;
        if (_acc is null) { _acc = (double[])s.Power.Clone(); _count = 1; return; }
        _count++;
        double a = 1.0 / Math.Min(_count, Math.Max(1, AverageCount));
        for (int i = 0; i < _acc.Length; i++)
        {
            double n = s.Power[i], o = _acc[i];
            if (double.IsNaN(o)) { _acc[i] = n; continue; }
            _acc[i] = Mode switch
            {
                TraceMode.MaxHold => double.IsNaN(n) ? o : Math.Max(o, n),
                TraceMode.MinHold => double.IsNaN(n) ? o : Math.Min(o, n),
                TraceMode.Average => double.IsNaN(n) ? o : o + a * (n - o),
                _ => n,
            };
        }
    }

    /// <summary>Reduce to display points. For display only; measurements use the full trace.</summary>
    public static Spectrum Detect(Spectrum s, int points, Detector d)
    {
        if (points <= 0 || s.Length <= points) return s;
        var f = new double[points];
        var p = new double[points];
        for (int i = 0; i < points; i++)
        {
            int a = (int)((long)i * s.Length / points), b = (int)((long)(i + 1) * s.Length / points);
            double max = double.NegativeInfinity, min = double.PositiveInfinity, sum = 0;
            int n = 0, at = a;
            for (int k = a; k < b; k++)
            {
                double v = s.Power[k];
                if (double.IsNaN(v)) continue;
                if (v > max) { max = v; if (d == Detector.Peak) at = k; }
                if (v < min) { min = v; if (d == Detector.NegativePeak) at = k; }
                sum += v; n++;
            }
            if (d is Detector.Sample or Detector.Rms) at = (a + b) / 2;
            f[i] = s.FrequencyHz[at];
            p[i] = n == 0 ? double.NaN : d switch
            {
                Detector.Peak => max, Detector.NegativePeak => min, Detector.Rms => sum / n, _ => s.Power[at],
            };
        }
        return new Spectrum(f, p, s.EnbwHz);
    }

    public static string ToCsv(Spectrum s, IReadOnlyDictionary<string, string> metadata, string unit = "dBFS", double offsetDb = 0)
    {
        var b = new StringBuilder();
        foreach (var (k, v) in metadata) b.Append("# ").Append(k).Append('=').AppendLine(v);
        b.AppendLine($"frequency_hz,level_{unit},valid");
        for (int i = 0; i < s.Length; i++)
        {
            bool ok = !double.IsNaN(s.Power[i]);
            b.Append(s.FrequencyHz[i].ToString("0.###", CultureInfo.InvariantCulture)).Append(',')
             .Append(ok ? (s.LevelDb(i) + offsetDb).ToString("0.###", CultureInfo.InvariantCulture) : "")
             .Append(',').AppendLine(ok ? "1" : "0");
        }
        return b.ToString();
    }
}

public static class Markers
{
    public static int Nearest(Spectrum s, double hz)
    {
        int best = 0;
        for (int i = 1; i < s.Length; i++)
            if (Math.Abs(s.FrequencyHz[i] - hz) < Math.Abs(s.FrequencyHz[best] - hz)) best = i;
        return best;
    }

    public static int Peak(Spectrum s)
    {
        int best = -1;
        for (int i = 0; i < s.Length; i++)
            if (!double.IsNaN(s.Power[i]) && (best < 0 || s.Power[i] > s.Power[best])) best = i;
        return best;
    }

    /// <summary>Local maxima that rise at least excursionDb above their surroundings, strongest first.</summary>
    public static List<int> Peaks(Spectrum s, double excursionDb = 6, int max = 64)
    {
        var found = new List<int>();
        double ratio = Db.ToPower(excursionDb);
        for (int i = 0; i < s.Length; i++)
        {
            double v = s.Power[i];
            if (double.IsNaN(v) || (i > 0 && s.Power[i - 1] > v) || (i < s.Length - 1 && s.Power[i + 1] >= v)) continue;
            if (FallsTo(s, i, -1, v / ratio) && FallsTo(s, i, 1, v / ratio)) found.Add(i);
        }
        return found.OrderByDescending(i => s.Power[i]).Take(max).ToList();
    }

    private static bool FallsTo(Spectrum s, int from, int dir, double threshold)
    {
        for (int i = from + dir; i >= 0 && i < s.Length; i += dir)
        {
            if (s.Power[i] <= threshold) return true;
            if (s.Power[i] > s.Power[from]) return false;
        }
        return from + dir < 0 || from + dir >= s.Length;      // peak on a band edge
    }

    public static int NextPeak(Spectrum s, int from, double excursionDb = 6)
    {
        var p = Peaks(s, excursionDb);
        return p.Where(i => s.Power[i] < s.Power[from]).DefaultIfEmpty(from).First();
    }

    public static int Search(Spectrum s, int from, int direction, double excursionDb = 6)
    {
        var p = Peaks(s, excursionDb);
        return direction < 0 ? p.Where(i => i < from).DefaultIfEmpty(from).Max()
                             : p.Where(i => i > from).DefaultIfEmpty(from).Min();
    }
}
