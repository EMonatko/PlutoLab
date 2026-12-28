using System.Diagnostics;

namespace PlutoLab.Core.Diagnostics;

/// <summary>Runs workloads against a time budget, samples the process once a second and writes the report.</summary>
public sealed class StressRunner
{
    private const int FailureLimit = 25;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _resume = new(true);
    private CancellationTokenSource _cancel = new();
    private readonly List<StressSample> _samples = [];
    private readonly List<WorkloadResult> _results = [];
    private readonly List<StressFailure> _failures = [];
    private readonly List<string> _log = [];
    private readonly Counters _counters = new();
    private StressState _state;
    private string _current = "", _message = "Not started.";
    private long _done, _target, _total;
    private double _seconds;
    private readonly Stopwatch _clock = new();
    private string? _reportPath;

    public StressState State { get { lock (_gate) return _state; } }
    public Task Completion { get; private set; } = Task.CompletedTask;
    public StressReport? Report { get; private set; }
    public event Action<string>? Logged;

    /// <summary>Device-level workloads work on any device; the others need to open their own.</summary>
    public static List<Workload> Workloads(StressOptions o, bool canReopen)
    {
        long N(long target) => Math.Max(1, (long)(target * o.IterationScale));
        var list = new List<Workload>
        {
            new RxStreamWorkload(N(10_000)), new RetuneWorkload("frequency", N(10_000)), new RetuneWorkload("rate", N(1_000)),
            new RetuneWorkload("bandwidth", N(1_000)), new RetuneWorkload("gain", N(5_000)), new BufferWorkload(N(10_000)),
            new TxCycleWorkload(N(5_000)), new TxAttenuationWorkload(N(5_000)), new WaveformReplaceWorkload(N(2_000)),
            new SimultaneousWorkload(N(5_000)),
        };
        if (canReopen)
            list.AddRange([new LifecycleWorkload(N(500)), new ConcurrencyWorkload(N(20_000)),
                new CommunicationWorkload(N(1_000)), new ScpiWorkload(N(100_000))]);
        if (o.Mode == StressMode.RxOnly) list.RemoveAll(w => w.NeedsTx);
        if (o.Only.Length > 0)
        {
            var unknown = o.Only.Except(list.Select(w => w.Name)).ToArray();
            if (unknown.Length > 0) throw new ArgumentException("Not available in this mode: " + string.Join(", ", unknown));
            list.RemoveAll(w => !o.Only.Contains(w.Name));
        }
        return list;
    }

    public void Start(StressOptions options, DeviceCaps caps, Func<IPlutoDevice> open, bool canReopen, string directory,
        string libiio, string commit, Action? finished = null, CancellationToken stop = default)
    {
        lock (_gate)
        {
            if (_state is StressState.Running or StressState.Paused) throw new InvalidOperationException("A run is already active.");
            options.Check(caps);
            var workloads = Workloads(options, canReopen);
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
            _samples.Clear(); _results.Clear(); _failures.Clear(); _log.Clear();
            (_state, _total, _done, _target, _current, Report, _reportPath) = (StressState.Running, 0, 0, 0, "", null, null);
            _seconds = options.Seconds;
            _resume.Set();
            var token = _cancel.Token;
            Completion = Task.Run(() =>
            {
                try { Execute(options, caps, open, workloads, directory, libiio, commit, token); }
                catch (Exception e) { lock (_gate) (_state, _message) = (StressState.Failed, e.Message); Note(e.Message); }
                finally { finished?.Invoke(); }
            });
        }
    }

    public void Pause() { lock (_gate) if (_state == StressState.Running) { _state = StressState.Paused; _resume.Reset(); } }
    public void Resume() { lock (_gate) if (_state == StressState.Paused) { _state = StressState.Running; _resume.Set(); } }
    public void Abort() { lock (_gate) { _cancel.Cancel(); _resume.Set(); } }

    public StressStatus Status()
    {
        lock (_gate)
        {
            int every = Math.Max(1, _samples.Count / 200);
            return new(_state, _current, _done, _target, _results.Count(r => r.Verdict == "PASS"), _results.Count(r => r.Verdict == "FAIL"),
                _clock.Elapsed.TotalSeconds, _state is StressState.Running or StressState.Paused ? Math.Max(0, _seconds - _clock.Elapsed.TotalSeconds) : 0,
                _message, [.. _log.TakeLast(15)], [.. _samples.Where((_, k) => k % every == 0)], [.. _results], _reportPath);
        }
    }

    private void Note(string text)
    {
        lock (_gate) { _message = text; _log.Add($"{DateTime.Now:HH:mm:ss} {text}"); if (_log.Count > 500) _log.RemoveAt(0); }
        Logged?.Invoke(text);
    }

    private void Execute(StressOptions o, DeviceCaps caps, Func<IPlutoDevice> open, List<Workload> workloads, string directory,
        string libiio, string commit, CancellationToken ct)
    {
        var id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{o.Mode.ToString().ToLowerInvariant()}-{o.Profile}";
        var folder = Path.Combine(directory, id);
        Directory.CreateDirectory(folder);
        var started = DateTimeOffset.UtcNow;
        _clock.Restart();
        using var process = Process.GetCurrentProcess();
        using var csv = new StreamWriter(Path.Combine(folder, "samples.csv")) { AutoFlush = true };
        csv.WriteLine(StressReportWriter.CsvHeader);
        double lastSeconds = 0, lastCpu = process.TotalProcessorTime.TotalSeconds;
        long lastCaptures = 0, lastSamples = 0;
        double? temperature = null;
        var sampling = new object();

        void Sample()
        {
            lock (sampling)
            {
                process.Refresh();
                double now = _clock.Elapsed.TotalSeconds, dt = Math.Max(0.001, now - lastSeconds), cpu = process.TotalProcessorTime.TotalSeconds;
                long captures = Interlocked.Read(ref _counters.Captures), samples = Interlocked.Read(ref _counters.Samples);
                StressSample s;
                lock (_gate)
                {
                    s = new(now, 100 * (cpu - lastCpu) / dt / Environment.ProcessorCount, process.WorkingSet64 / 1e6,
                        process.PrivateMemorySize64 / 1e6, GC.GetTotalMemory(false) / 1e6, GC.CollectionCount(0), GC.CollectionCount(2),
                        process.Threads.Count, process.HandleCount, temperature, _total, (captures - lastCaptures) / dt,
                        (samples - lastSamples) / dt, _failures.Count, _current);
                    _samples.Add(s);
                }
                csv.WriteLine(StressReportWriter.Csv(s));
                (lastSeconds, lastCpu, lastCaptures, lastSamples) = (now, cpu, captures, samples);
            }
        }

        var reopened = new Func<GuardedDevice>(() => new GuardedDevice(open(), o.Mode != StressMode.RxOnly, true, _counters));
        var context = new StressContext { Options = o, Caps = caps, Open = reopened, Random = new Random(o.Seed) };
        bool hot = false, lost = false;
        // A device that cannot be opened again ends the run: its state is unknown and nothing is retried.
        bool Reachable()
        {
            try { using var probe = open(); probe.ConfigureRx(new RxConfig(2_400_000_000, 4_000_000, 4_000_000, 30, 30)); return true; }
            catch (Exception e) when (e is IOException or InvalidOperationException) { return false; }
        }
        double weights = workloads.Sum(w => w.Weight);
        var stats = workloads.ToDictionary(w => w.Name, _ => (done: 0L, failed: 0L, seconds: 0.0));
        double lastSample = 0;
        bool endurance = o.Profile == "endurance";
        try
        {
            int round = 0;
            do
            {
                foreach (var w in workloads)
                {
                    if (ct.IsCancellationRequested || hot || lost || _clock.Elapsed.TotalSeconds >= _seconds) break;
                    var (done, failed, spent) = stats[w.Name];
                    if (failed >= FailureLimit) continue;
                    // Endurance takes short turns until the time is up; otherwise each workload gets its share once.
                    double budget = endurance ? 60 : (_seconds - _clock.Elapsed.TotalSeconds) * w.Weight / Math.Max(w.Weight, weights);
                    weights -= w.Weight;
                    var turn = Stopwatch.StartNew();
                    lock (_gate) (_current, _done, _target) = (w.Name, done, w.Target);
                    if (round == 0) Note($"{w.Name}: up to {w.Target} iterations, {budget:F0} s.");
                    int consecutive = 0;
                    try
                    {
                        w.Start(context);
                        long step = done;
                        while (!ct.IsCancellationRequested && turn.Elapsed.TotalSeconds < budget && (endurance || step < w.Target)
                               && failed < FailureLimit)
                        {
                            _resume.Wait(ct);
                            var hang = Stopwatch.StartNew();
                            try { w.Step(step, ct); consecutive = 0; }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                            catch (Exception e)
                            {
                                failed++; consecutive++;
                                var f = new StressFailure(w.Name, step, o.Seed, e.Message, e.GetType().Name, [.. context.History], _clock.Elapsed.TotalSeconds);
                                lock (_gate) _failures.Add(f);
                                Note($"FAIL {w.Name} #{step}: {e.Message}");
                                try { w.Dispose(); }                         // fresh device; output stays off
                                catch (Exception x) when (x is IOException or AggregateException) { Note($"{w.Name}: cleanup failed: {x.Message}"); }
                                if (e is IOException && !Reachable())
                                {
                                    lost = true;
                                    Note("Device lost. Run stopped; output state is unknown and nothing will be re-enabled.");
                                    break;
                                }
                                if (consecutive >= 5) { Note($"{w.Name}: five failures in a row, stopping it."); break; }
                            }
                            if (hang.Elapsed > TimeSpan.FromSeconds(60)) Note($"{w.Name} #{step} took {hang.Elapsed.TotalSeconds:F0} s.");
                            step += w.PerStep;
                            done = step;
                            lock (_gate) { _done = done; _total += w.PerStep; }
                            if (_clock.Elapsed.TotalSeconds - lastSample >= 1)
                            {
                                lastSample = _clock.Elapsed.TotalSeconds;
                                try
                                {
                                    if (w is DeviceWorkload dw) temperature = dw.Temperature ?? temperature;
                                }
                                catch (IOException) { }
                                Sample();
                                if (temperature > o.MaxTemperatureC) { Note($"Temperature {temperature:F1} °C is above the limit."); hot = true; break; }
                            }
                        }
                    }
                    finally
                    {
                        try { w.Dispose(); }
                        catch (Exception x) when (x is IOException or AggregateException) { Note($"{w.Name}: cleanup failed: {x.Message}"); }
                        stats[w.Name] = (done, failed, spent + turn.Elapsed.TotalSeconds);
                    }
                    var (d2, f2, s2) = stats[w.Name];
                    var result = new WorkloadResult(w.Name, w.Target, d2, f2,
                        f2 > 0 ? "FAIL" : d2 == 0 ? "NOT RUN" : "PASS", s2, new(w.Metrics),
                        d2 < w.Target ? $"Time ran out at {d2} of {w.Target}. {w.Note}".Trim() : w.Note);
                    lock (_gate) { _results.RemoveAll(r => r.Name == w.Name); _results.Add(result); }
                    Save(StressState.Running);
                }
                round++;
            }
            while (endurance && !ct.IsCancellationRequested && !hot && !lost && _clock.Elapsed.TotalSeconds < _seconds
                   && stats.Values.Any(v => v.failed < FailureLimit));
        }
        finally { Sample(); _clock.Stop(); }

        var final = ct.IsCancellationRequested ? StressState.Aborted : hot || _failures.Count > 0 ? StressState.Failed : StressState.Completed;
        Save(final);
        lock (_gate) (_state, _current) = (final, "");
        Note($"{final}. Report: {_reportPath}");

        void Save(StressState state)
        {
            StressReport report;
            lock (_gate)
            {
                var missed = workloads.Where(w => !_results.Any(r => r.Name == w.Name))
                    .Select(w => new WorkloadResult(w.Name, w.Target, 0, 0, "NOT RUN", 0, [], "Not reached."));
                var leaks = StressReportWriter.Leaks(_samples);
                bool incomplete = _results.Count < workloads.Count || _results.Any(r => r.Done < r.Target);
                var verdict = state == StressState.Running ? "IN PROGRESS" : state == StressState.Aborted ? "ABORTED"
                    : state == StressState.Failed ? "FAIL" : leaks.Any(l => l.StartsWith("GROWTH")) ? "PASS WITH GROWTH WARNING"
                    : incomplete ? "PASS (not all iteration targets reached)" : "PASS";
                report = new(id, verdict, o, caps.Model, caps.Firmware, o.Mode == StressMode.Simulation ? "" : caps.Serial, caps.Simulated,
                    libiio, commit, started, _clock.Elapsed.TotalSeconds, [.. _results, .. missed], [.. _failures], leaks,
                    StressReportWriter.Limitations(o, caps));
                Report = report;
                _reportPath = Path.Combine(folder, "report.html");
            }
            StressReportWriter.Write(folder, report, [.. _samples]);
        }
    }
}
