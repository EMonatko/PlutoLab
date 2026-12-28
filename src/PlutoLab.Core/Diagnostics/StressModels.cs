namespace PlutoLab.Core.Diagnostics;

public enum StressMode { Simulation, RxOnly, Loopback }
public enum StressState { Idle, Running, Paused, Completed, Failed, Aborted }

public sealed record StressOptions
{
    public string Profile { get; init; } = "smoke";
    public StressMode Mode { get; init; } = StressMode.Simulation;
    public int Seed { get; init; } = 1;
    /// <summary>0 takes the profile's duration.</summary>
    public double DurationSeconds { get; init; }
    /// <summary>Multiplies every iteration target.</summary>
    public double IterationScale { get; init; } = 1;
    /// <summary>Empty runs everything the mode allows.</summary>
    public string[] Only { get; init; } = [];
    // Loopback only: the operator's statement about the physical connection.
    public double ExternalAttenDb { get; init; }
    public bool OperatorConfirmed { get; init; }
    public string ExpectedSerial { get; init; } = "";
    public double MaxTemperatureC { get; init; } = 75;

    public static readonly IReadOnlyDictionary<string, double> Profiles = new Dictionary<string, double>
    {
        ["smoke"] = 300, ["quick"] = 1800, ["standard"] = 7200, ["full"] = 28800, ["endurance"] = 86400, ["custom"] = 300,
    };

    public double Seconds => DurationSeconds > 0 ? DurationSeconds : Profiles[Profile];

    public void Check(DeviceCaps caps)
    {
        if (!Profiles.ContainsKey(Profile)) throw new ArgumentException($"Unknown profile '{Profile}'.");
        if (!(Seconds is > 0 and <= 7 * 86400)) throw new ArgumentException("Duration must be positive and at most 7 days.");
        if (!(IterationScale > 0 && IterationScale <= 100)) throw new ArgumentException("Iteration scale must be above 0 and at most 100.");
        if (Mode == StressMode.Simulation && !caps.Simulated) throw new InvalidOperationException("Simulation mode cannot run on hardware.");
        if (Mode != StressMode.Loopback) return;
        if (!OperatorConfirmed) throw new InvalidOperationException("Confirm the cable and attenuator connection first.");
        if (!(8 - ExternalAttenDb <= -10)) throw new InvalidOperationException("Unsafe: at least 18 dB of external attenuation is required.");
        if (ExpectedSerial != caps.Serial) throw new InvalidOperationException("The serial number does not match the connected device.");
    }
}

public sealed record StressSample(double Seconds, double CpuPercent, double WorkingSetMb, double PrivateMb, double ManagedMb,
    int Gen0, int Gen2, int Threads, int Handles, double? TemperatureC, long Iterations, double CapturesPerSecond,
    double SamplesPerSecond, int Failures, string Workload);

public sealed record StressFailure(string Workload, long Iteration, int Seed, string Message, string Kind, string[] History, double Seconds);

public sealed record WorkloadResult(string Name, long Target, long Done, long Failures, string Verdict, double Seconds,
    Dictionary<string, double> Metrics, string Note);

public sealed record StressReport(string Id, string Verdict, StressOptions Options, string Device, string Firmware, string Serial,
    bool Simulated, string Libiio, string Commit, DateTimeOffset Started, double Seconds, WorkloadResult[] Workloads,
    StressFailure[] Failures, string[] LeakFindings, string[] Limitations);

/// <summary>Status for the diagnostics page: history is thinned so it stays small.</summary>
public sealed record StressStatus(StressState State, string Current, long Done, long Target, int Passed, int Failed,
    double ElapsedSeconds, double RemainingSeconds, string Message, string[] Log, StressSample[] History,
    WorkloadResult[] Results, string? ReportPath);
