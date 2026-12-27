using System.Numerics;
using System.Text.Json;

namespace PlutoLab.Core;

public sealed record CalPoint(double FrequencyHz, double CorrectionDb);

/// <summary>
/// RX: dBm = dBFS + Correction (at GainDb). TX: dBm = Correction − attenuation (at full-scale CW).
/// Correction includes everything up to ReferencePlane.
/// </summary>
public sealed record CalPath(string Path, double GainDb, double UncertaintyDb, CalPoint[] Points);

public sealed record CalProfile(int Version, string Serial, string Firmware, string SourceInstrument,
    DateTimeOffset Created, DateTimeOffset Expires, string ReferencePlane, bool Synthetic, CalPath[] Paths)
{
    public static CalProfile Load(string json)
    {
        var p = JsonSerializer.Deserialize<CalProfile>(json) ?? throw new InvalidDataException("Empty profile.");
        if (p.Version != 1 || p.Paths is null) throw new InvalidDataException("Unsupported calibration profile.");
        foreach (var path in p.Paths)
            if (path.Points.Length == 0 || path.Points.Zip(path.Points.Skip(1)).Any(z => z.Second.FrequencyHz <= z.First.FrequencyHz))
                throw new InvalidDataException($"{path.Path}: points must be non-empty with ascending frequency.");
        return p;
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Returns a correction only inside the validated domain; never extrapolates.</summary>
    public (double? Db, string Reason) Lookup(DeviceCaps caps, string path, double frequencyHz, double gainDb, DateTimeOffset now)
    {
        if (Serial != caps.Serial || Firmware != caps.Firmware) return (null, "profile is for another device or firmware");
        if (Synthetic && !caps.Simulated) return (null, "synthetic profile cannot apply to hardware");
        if (now > Expires) return (null, "profile expired");
        var p = Paths.FirstOrDefault(x => x.Path == path);
        if (p is null) return (null, $"no data for {path}");
        if (path.StartsWith("RX") && Math.Abs(p.GainDb - gainDb) > 0.5) return (null, "gain differs from calibration");
        var pts = p.Points;
        if (frequencyHz < pts[0].FrequencyHz || frequencyHz > pts[^1].FrequencyHz) return (null, "frequency outside calibration");
        int i = 1;
        while (i < pts.Length - 1 && pts[i].FrequencyHz < frequencyHz) i++;
        if (pts.Length == 1) return (pts[0].CorrectionDb, "");
        var (a, b) = (pts[i - 1], pts[i]);
        double t = (frequencyHz - a.FrequencyHz) / (b.FrequencyHz - a.FrequencyHz);
        return (a.CorrectionDb + t * (b.CorrectionDb - a.CorrectionDb), "");
    }

    /// <summary>Attenuation for a requested CW level, or a reason why it cannot be reached.</summary>
    public (double? AttenDb, string Reason) TxAttenuationFor(DeviceCaps caps, string path, double frequencyHz, double dbm, DateTimeOffset now)
    {
        var (max, reason) = Lookup(caps, path, frequencyHz, 0, now);
        if (max is null) return (null, reason);
        double att = max.Value - dbm;
        return att < 0 || att > caps.TxAttenMaxDb
            ? (null, FormattableString.Invariant($"{dbm} dBm is outside {max - caps.TxAttenMaxDb:F1}..{max:F1} dBm"))
            : (att, "");
    }
}

/// <summary>Collects repeated reference readings and turns them into a profile path. Nothing is active until Activate.</summary>
public sealed class CalibrationSession
{
    private readonly List<(double f, double c)> _readings = [];
    public CalProfile? Active { get; private set; }
    public CalProfile? Previous { get; private set; }
    public IReadOnlyList<(double FrequencyHz, double CorrectionDb)> Readings => _readings;
    public bool ProtectionVerified { get; set; }

    /// <summary>RX: reference level at the port and what the analyzer read.</summary>
    public void AddRx(double frequencyHz, double referenceDbm, double readingDbfs, double cableLossDb = 0)
        => Add(frequencyHz, referenceDbm - cableLossDb - readingDbfs);

    /// <summary>TX: what the reference meter read at a known attenuation.</summary>
    public void AddTx(double frequencyHz, double meterDbm, double attenDb, double cableLossDb = 0)
        => Add(frequencyHz, meterDbm + cableLossDb + attenDb);

    private void Add(double f, double c)
    {
        if (!ProtectionVerified) throw new InvalidOperationException("Confirm input limits and path attenuation first.");
        if (!(f > 0) || !double.IsFinite(c) || Math.Abs(c) > 150) throw new ArgumentException("Implausible calibration reading.");
        _readings.Add((f, c));
    }

    public CalPath Build(string path, double gainDb, double sourceUncertaintyDb, double maxSpreadDb = 0.5)
    {
        var points = new List<CalPoint>();
        double worst = 0;
        foreach (var g in _readings.GroupBy(r => r.f).OrderBy(g => g.Key))
        {
            double spread = g.Max(r => r.c) - g.Min(r => r.c);
            if (spread > maxSpreadDb) throw new InvalidOperationException($"Readings at {g.Key} Hz spread {spread:F2} dB.");
            worst = Math.Max(worst, spread / 2);
            points.Add(new CalPoint(g.Key, g.Average(r => r.c)));
        }
        if (points.Count == 0) throw new InvalidOperationException("No readings.");
        return new CalPath(path, gainDb, Math.Sqrt(sourceUncertaintyDb * sourceUncertaintyDb + worst * worst), [.. points]);
    }

    public void Activate(CalProfile p) { Previous = Active; Active = p; _readings.Clear(); }
    public void Rollback() => (Active, Previous) = (Previous, Active);
}

/// <summary>Blind DC-offset and IQ-imbalance correction: y = x − dc, then y − k·conj(y).</summary>
public sealed record IqCorrection(Complex Dc, Complex K)
{
    /// <summary>Estimate from an impaired capture of a single off-center tone or wideband noise.</summary>
    public static IqCorrection Estimate(ReadOnlySpan<Complex> x)
    {
        Complex dc = 0;
        foreach (var z in x) dc += z;
        dc /= x.Length;
        Complex pseudo = 0;
        double power = 0;
        foreach (var z in x) { var y = z - dc; pseudo += y * y; power += y.Real * y.Real + y.Imaginary * y.Imaginary; }
        // For y = s + k·conj(s) with proper s: k = E[y²]/(P + sqrt(P² − |E[y²]|²)).
        var k = power > 0 ? pseudo / (power + Math.Sqrt(Math.Max(0, power * power - pseudo.Magnitude * pseudo.Magnitude))) : 0;
        return new IqCorrection(dc, k);
    }

    public Complex[] Apply(ReadOnlySpan<Complex> x)
    {
        var r = new Complex[x.Length];
        double norm = 1 - (K.Magnitude * K.Magnitude);
        for (int i = 0; i < x.Length; i++)
        {
            var y = x[i] - Dc;
            r[i] = (y - K * Complex.Conjugate(y)) / norm;
        }
        return r;
    }
}
