namespace PlutoLab.Core.SelfCalibration;

/// <summary>A level referred to the primary setting of the other knob, so different ranges are comparable.</summary>
public sealed record Stitched(double At, double LevelDb, double StdDevDb);

/// <summary>
/// Sweeps one knob while the other stays put. Where a point is clipped or buried in noise, another setting of the
/// other knob is used, linked to the primary one through a point that is valid in both.
/// </summary>
public static class OverlapSweep
{
    public static List<Stitched> Run(IReadOnlyList<double> values, IReadOnlyList<double> others,
        Func<double, double, Measurement> measure, Action<string>? log = null)
    {
        var done = new List<Stitched>();
        var primary = new Dictionary<double, Measurement>();
        var links = new Dictionary<double, double>();
        foreach (var v in values)
        {
            var first = measure(v, others[0]);
            if (first.Valid) { primary[v] = first; done.Add(new(v, first.ToneDbfs, first.StdDevDb)); }
        }
        foreach (var v in values.Where(v => !primary.ContainsKey(v)))
        {
            var found = false;
            foreach (var other in others.Skip(1))
            {
                var m = measure(v, other);
                if (!m.Valid) continue;
                if (!links.TryGetValue(other, out var link))
                {
                    var shared = primary.Keys.OrderBy(k => Math.Abs(k - v)).Select(k => (k, at: measure(k, other)))
                        .FirstOrDefault(t => t.at.Valid);
                    if (shared.at is null) continue;                 // nothing in common: cannot be linked
                    links[other] = link = primary[shared.k].ToneDbfs - shared.at.ToneDbfs;
                }
                done.Add(new(v, m.ToneDbfs + link, m.StdDevDb));
                found = true;
                break;
            }
            if (!found) log?.Invoke($"No usable measurement at {v}.");
        }
        return [.. done.OrderBy(s => s.At)];
    }
}

/// <summary>Difference between the commanded and the measured level change, relative to one reference state.</summary>
public static class RxGainCalibrationService
{
    public static CorrectionTable Table(IEnumerable<Stitched> sweep, double referenceGain, double referenceDb) =>
        new("Relative RX gain", referenceGain, sweep
            .Select(s => new CorrectionPoint(s.At, s.At - referenceGain - (s.LevelDb - referenceDb), s.StdDevDb)).ToArray());
}

public static class TxAttenuationCalibrationService
{
    public static CorrectionTable Table(IEnumerable<Stitched> sweep, double referenceAtten, double referenceDb) =>
        new("Relative TX attenuation", referenceAtten, sweep
            .Select(s => new CorrectionPoint(s.At, -(s.At - referenceAtten) - (s.LevelDb - referenceDb), s.StdDevDb)).ToArray());
}

/// <summary>
/// TX and RX are tuned together, so only their combined response is observable. It is not split between them.
/// </summary>
public static class FrequencyFlatnessCalibrationService
{
    public static double Response(Measurement m, Measurement reference, SelfCalConfig c) =>
        m.ToneDbfs + c.PathLossDb(m.FrequencyHz) - (reference.ToneDbfs + c.PathLossDb(reference.FrequencyHz));

    public static CorrectionTable Table(IEnumerable<Measurement> sweep, Measurement reference, SelfCalConfig c) =>
        new("Combined loopback flatness", reference.FrequencyHz, sweep.Where(m => m.Valid)
            .Select(m => new CorrectionPoint(m.FrequencyHz, -Response(m, reference, c), m.StdDevDb)).OrderBy(p => p.At).ToArray());
}

/// <summary>Combined TX + RX drift against temperature, from repeats of the reference measurement.</summary>
public static class TemperatureCompensationService
{
    public const double MinimumSpanC = 3;

    public static DriftModel? Fit(IEnumerable<Measurement> repeats)
    {
        var p = repeats.Where(m => m.Valid && m.TemperatureC is not null).Select(m => (t: m.TemperatureC!.Value, v: m.ToneDbfs)).ToArray();
        if (p.Length < 3 || p.Max(x => x.t) - p.Min(x => x.t) < MinimumSpanC) return null;
        double mt = p.Average(x => x.t), mv = p.Average(x => x.v);
        double slope = p.Sum(x => (x.t - mt) * (x.v - mv)) / p.Sum(x => (x.t - mt) * (x.t - mt));
        return new DriftModel(slope, p[0].t, p.Min(x => x.t), p.Max(x => x.t), p.Length);
    }
}

public static class CalibrationValidationService
{
    public static ValidationResult Summarize(string category, IReadOnlyList<ValidationPoint> all, double tolerance)
    {
        var p = all.Where(x => x.Category == category).ToArray();
        var ok = p.Where(x => x.Measured).ToArray();
        double mean = ok.Length > 0 ? ok.Average(x => x.CorrectedDb) : 0;
        double max = ok.Length > 0 ? ok.Max(x => Math.Abs(x.CorrectedDb)) : 0;
        double std = ok.Length > 0 ? Math.Sqrt(ok.Average(x => (x.CorrectedDb - mean) * (x.CorrectedDb - mean))) : 0;
        int failed = p.Length - ok.Length + ok.Count(x => Math.Abs(x.CorrectedDb) > tolerance);
        return new(category, tolerance, p.Length, failed, max, mean, std,
            ok.Length > 0 ? ok.Max(x => Math.Abs(x.UncorrectedDb)) : 0, ok.Length > 0 && failed == 0);
    }
}
