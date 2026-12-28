namespace PlutoLab.Core.SelfCalibration;

public sealed record CableLossPoint(double FrequencyHz, double LossDb);

/// <summary>One run of the loopback wizard. Levels are dBFS; dBm values are used only for the safety check.</summary>
public sealed record SelfCalConfig
{
    public int TxChannel { get; init; } = 1;
    public int RxChannel { get; init; } = 1;
    public double ExternalAttenDb { get; init; } = 30;
    public CableLossPoint[] CableLoss { get; init; } = [];
    public double StartHz { get; init; } = 2_400_000_000;
    public double StopHz { get; init; } = 2_480_000_000;
    public double StepHz { get; init; } = 20_000_000;
    public double GainMinDb { get; init; } = 10;
    public double GainMaxDb { get; init; } = 70;
    public double GainStepDb { get; init; } = 10;
    public double ReferenceGainDb { get; init; } = 40;
    public double AttenMinDb { get; init; } = 0;
    public double AttenMaxDb { get; init; } = 60;
    public double AttenStepDb { get; init; } = 10;
    public double ReferenceAttenDb { get; init; } = 30;
    public double SampleRateHz { get; init; } = 5_000_000;
    public double BandwidthHz { get; init; } = 4_000_000;
    public double OffsetHz { get; init; } = 500_000;
    public int FftSize { get; init; } = 4096;
    public int Averages { get; init; } = 8;
    public double AmplitudeDbfs { get; init; } = -6;
    public double MinSnrDb { get; init; } = 30;
    public double MaxPeakDbfs { get; init; } = -3;
    /// <summary>Highest output the transmitter could produce at full scale and no attenuation.</summary>
    public double TxMaxDbm { get; init; } = 8;
    /// <summary>Highest level allowed at the receiver, well under its damage rating.</summary>
    public double RxLimitDbm { get; init; } = -10;
    /// <summary>Repeats the reference measurement this long before sweeping, to observe warm-up drift.</summary>
    public double WarmUpSeconds { get; init; }
    public double MaxTemperatureC { get; init; } = 75;
    public double GainToleranceDb { get; init; } = 0.5;
    public double AttenToleranceDb { get; init; } = 0.5;
    public double FlatnessToleranceDb { get; init; } = 1;
    public bool OperatorConfirmed { get; init; }

    public double PathLossDb(double hz)
    {
        var p = CableLoss.OrderBy(c => c.FrequencyHz).ToArray();
        double cable = 0;
        if (p.Length > 0)
        {
            int i = Array.FindIndex(p, c => c.FrequencyHz >= hz);
            cable = i < 0 ? p[^1].LossDb : i == 0 ? p[0].LossDb
                : p[i - 1].LossDb + (p[i].LossDb - p[i - 1].LossDb) * (hz - p[i - 1].FrequencyHz) / (p[i].FrequencyHz - p[i - 1].FrequencyHz);
        }
        return ExternalAttenDb + cable;
    }

    public static double[] Grid(double start, double stop, double step)
    {
        if (!(step > 0) || stop < start || (stop - start) / step > 200) throw new ArgumentException("Bad sweep range or step.");
        int n = (int)Math.Floor((stop - start) / step + 1e-9) + 1;
        return Enumerable.Range(0, n).Select(i => start + i * step).ToArray();
    }

    /// <summary>Points halfway between calibration points: measured only to check the result.</summary>
    public static double[] Midpoints(double[] grid, double resolution) =>
        grid.Zip(grid.Skip(1), (a, b) => Math.Round((a + b) / 2 / resolution) * resolution)
            .Where(m => !grid.Contains(m)).Distinct().ToArray();
}

public sealed record Measurement(string Purpose, double FrequencyHz, double RxGainDb, double TxAttenDb, double ToneDbfs,
    double StdDevDb, double SnrDb, double ImageDbc, double LeakageDbc, double HarmonicDbc, double DcDbfs, double NoiseDbfs,
    double PeakDbfs, double? TemperatureC, string Rejected, DateTimeOffset Time)
{
    public bool Valid => Rejected.Length == 0;
}

public sealed record CorrectionPoint(double At, double CorrectionDb, double StdDevDb);

/// <summary>Relative corrections to add to a reading. Never extrapolated.</summary>
public sealed record CorrectionTable(string Kind, double ReferenceAt, CorrectionPoint[] Points)
{
    public double? Lookup(double at)
    {
        var p = Points;
        if (p.Length == 0 || at < p[0].At - 1e-6 || at > p[^1].At + 1e-6) return null;
        int i = Array.FindIndex(p, x => x.At >= at - 1e-6);
        if (i <= 0 || Math.Abs(p[i].At - at) < 1e-6) return p[Math.Max(0, i)].CorrectionDb;
        var (a, b) = (p[i - 1], p[i]);
        return a.CorrectionDb + (b.CorrectionDb - a.CorrectionDb) * (at - a.At) / (b.At - a.At);
    }
}

public sealed record DriftModel(double DbPerKelvin, double ReferenceC, double MinC, double MaxC, int Points)
{
    /// <summary>Correction to add at this temperature, or null outside what was observed.</summary>
    public double? Correction(double temperatureC) =>
        temperatureC < MinC || temperatureC > MaxC ? null : -DbPerKelvin * (temperatureC - ReferenceC);
}

public sealed record ValidationPoint(string Category, double At, double UncorrectedDb, double CorrectedDb, bool Measured);

public sealed record ValidationResult(string Category, double ToleranceDb, int Points, int Failed, double MaxAbsDb,
    double MeanDb, double StdDevDb, double MaxAbsUncorrectedDb, bool Passed);

public sealed record SelfCalProfile
{
    public const string Unavailable = "Not available: self-calibration has no independent power reference.";
    public int Version { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Firmware { get; init; } = "";
    public bool Simulated { get; init; }
    public DateTimeOffset Created { get; init; }
    public string ChannelMapping { get; init; } = "";
    public double? TemperatureC { get; init; }
    public double ReferenceFrequencyHz { get; init; }
    public SelfCalConfig Settings { get; init; } = new();
    public CorrectionTable? RelativeRxGain { get; init; }
    public CorrectionTable? RelativeTxAttenuation { get; init; }
    public CorrectionTable? CombinedFlatness { get; init; }
    public DriftModel? CombinedDrift { get; init; }
    public string AbsoluteRx { get; init; } = Unavailable;
    public string AbsoluteTx { get; init; } = Unavailable;
    /// <summary>Image, leakage, harmonic, DC and noise here are combined TX+RX loopback figures.</summary>
    public Measurement? Reference { get; init; }
    public Measurement[] Raw { get; init; } = [];
    public ValidationPoint[] ValidationPoints { get; init; } = [];
    public ValidationResult[] Validation { get; init; } = [];
    public double RepeatabilityDb { get; init; }
    public bool Passed { get; init; }
}
