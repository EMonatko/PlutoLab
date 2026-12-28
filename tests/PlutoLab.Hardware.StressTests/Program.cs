using System.Diagnostics;
using System.Globalization;
using PlutoLab.Core;
using PlutoLab.Core.Diagnostics;
using PlutoLab.Libiio;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Has(string name) => args.Contains(name);
double Number(string name, double fallback) => Arg(name) is { } v ? double.Parse(v, CultureInfo.InvariantCulture) : fallback;

if (Has("--help"))
{
    Console.WriteLine("""
        PlutoLab.Hardware.StressTests --mode sim|rx|loopback [--profile smoke|quick|standard|full|endurance|custom]
            [--duration seconds] [--scale factor] [--seed n] [--only name,name] [--out folder] [--uri ip:192.168.2.1]
            loopback (transmits) also needs: --confirm-loopback --external-atten dB --serial SERIAL
        Default is a simulated smoke run. rx mode cannot transmit.
        """);
    return 0;
}

var mode = (Arg("--mode") ?? "sim") switch
{
    "sim" => StressMode.Simulation, "rx" => StressMode.RxOnly, "loopback" => StressMode.Loopback,
    var other => throw new ArgumentException($"Unknown mode '{other}'."),
};
using var single = new Mutex(true, @"Local\PlutoInstrument.Host", out bool first);
if (mode != StressMode.Simulation && !first) { Console.Error.WriteLine("An instrument host owns the device; stop it first."); return 2; }

var options = new StressOptions
{
    Profile = Arg("--profile") ?? "smoke", Mode = mode, Seed = (int)Number("--seed", 1),
    DurationSeconds = Number("--duration", 0), IterationScale = Number("--scale", 1),
    Only = Arg("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [],
    ExternalAttenDb = Number("--external-atten", 0), OperatorConfirmed = Has("--confirm-loopback"), ExpectedSerial = Arg("--serial") ?? "",
};
string uri = Arg("--uri") ?? "ip:192.168.2.1";
Func<IPlutoDevice> open = mode == StressMode.Simulation
    ? () => new SimulatedPluto(new SimOptions { LoopbackLossDb = 20 })
    : () => new LibiioPluto(uri);

string libiio = "not used", commit = "unknown";
try
{
    using var git = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD") { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var text = git.StandardOutput.ReadToEnd().Trim();
    if (git.WaitForExit(5000) && git.ExitCode == 0) commit = text;
}
catch (System.ComponentModel.Win32Exception) { }

DeviceCaps caps;
RxConfig? before = null;
try
{
    using var probe = open();
    caps = probe.Caps;
    if (probe is LibiioPluto pluto) { before = pluto.ReadRx(); libiio = LibiioPluto.LibraryVersion(); }
}
catch (Exception e) when (e is IOException or DllNotFoundException) { Console.Error.WriteLine("Cannot open the device: " + e.Message); return 2; }

var runner = new StressRunner();
runner.Logged += Console.WriteLine;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Console.WriteLine("Stopping..."); runner.Abort(); };
try
{
    runner.Start(options, caps, open, true, Arg("--out") ?? "stress-results", libiio, commit, stop: stop.Token);
}
catch (Exception e) when (e is ArgumentException or InvalidOperationException) { Console.Error.WriteLine(e.Message); return 2; }

var progress = Stopwatch.StartNew();
long last = -1;
while (!runner.Completion.Wait(10_000))
{
    var s = runner.Status();
    long mark = s.History.Length > 0 ? s.History[^1].Iterations : 0;
    if (mark != last || s.State == StressState.Paused) { last = mark; progress.Restart(); }
    if (progress.Elapsed > TimeSpan.FromMinutes(3))
    {
        Console.Error.WriteLine($"HANG: no progress for 3 minutes in '{s.Current}'. The last saved report stays on disk.");
        return 3;
    }
}

if (before is not null)
{
    try { using var device = new LibiioPluto(uri); device.ConfigureRx(before); Console.WriteLine("RX settings restored."); }
    catch (Exception e) when (e is IOException or ArgumentException) { Console.Error.WriteLine("Could not restore RX settings: " + e.Message); }
}
var report = runner.Report;
if (report is null) return 1;
foreach (var w in report.Workloads)
    Console.WriteLine($"{w.Verdict,-8} {w.Name,-16} {w.Done}/{w.Target}  failures {w.Failures}  " +
                      string.Join(", ", w.Metrics.Select(m => $"{m.Key} {m.Value:0.##}")));
foreach (var l in report.LeakFindings) Console.WriteLine(l);
Console.WriteLine("VERDICT: " + report.Verdict);
return report.Verdict.StartsWith("PASS") ? 0 : 1;
