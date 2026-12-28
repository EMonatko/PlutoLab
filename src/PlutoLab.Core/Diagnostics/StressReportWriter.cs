using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlutoLab.Core.Diagnostics;

public static class StressReportWriter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public const string CsvHeader = "seconds,cpu_percent,working_set_mb,private_mb,managed_mb,gc0,gc2,threads,handles,temperature_c,iterations,captures_per_s,samples_per_s,failures,workload";

    public static string Csv(StressSample s) => string.Create(Inv,
        $"{s.Seconds:F1},{s.CpuPercent:F1},{s.WorkingSetMb:F1},{s.PrivateMb:F1},{s.ManagedMb:F1},{s.Gen0},{s.Gen2},{s.Threads},{s.Handles},{s.TemperatureC},{s.Iterations},{s.CapturesPerSecond:F1},{s.SamplesPerSecond:F0},{s.Failures},{s.Workload}");

    /// <summary>Compares the middle of the run with its end, after a warm-up of one fifth.</summary>
    public static string[] Leaks(IReadOnlyList<StressSample> samples)
    {
        var s = samples.Skip(samples.Count / 5).ToArray();
        if (s.Length < 120) return ["Not assessed: fewer than 120 samples after warm-up."];
        int third = s.Length / 3;
        var found = new List<string>();
        void Check(string name, Func<StressSample, double> get, double absolute, double relative)
        {
            double Median(IEnumerable<StressSample> part) { var v = part.Select(get).Order().ToArray(); return v[v.Length / 2]; }
            double a = Median(s.Take(third)), b = Median(s.TakeLast(third));
            var text = string.Create(Inv, $"{name}: {a:F0} -> {b:F0}");
            found.Add(b - a > absolute && b > a * (1 + relative) ? "GROWTH " + text : "stable " + text);
        }
        Check("private memory MB", x => x.PrivateMb, 50, 0.25);
        Check("managed heap MB", x => x.ManagedMb, 50, 0.5);
        Check("handles", x => x.Handles, 200, 0.25);
        Check("threads", x => x.Threads, 20, 0.5);
        return [.. found];
    }

    public static string[] Limitations(StressOptions o, DeviceCaps caps)
    {
        var list = new List<string>
        {
            "Dropped samples between buffers cannot be detected: libiio 0.x gives no sample timestamps.",
            "Context and buffer counts are not observable from libiio; process memory and handles stand in for them.",
        };
        if (caps.Simulated) list.Add("SIMULATION: nothing here says anything about hardware, libiio or RF behaviour.");
        if (o.Mode == StressMode.RxOnly) list.Add("Receive only: no transmit path, RF loopback or calibration comparison was exercised.");
        if (caps.RxCount < 2) list.Add("This device reports one RX and one TX channel; dual-channel tests are unsupported.");
        return [.. list];
    }

    public static void Write(string folder, StressReport r, IReadOnlyList<StressSample> samples)
    {
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(r, Json));
        File.WriteAllText(Path.Combine(folder, "report.html"), Html(r, samples));
    }

    private static string Html(StressReport r, IReadOnlyList<StressSample> samples)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var h = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>PlutoLab stress report</title><style>" +
            "body{font:14px system-ui;margin:24px;max-width:1000px}table{border-collapse:collapse;margin:8px 0}td,th{border:1px solid #bbb;padding:4px 8px;text-align:left}" +
            "svg{border:1px solid #ccc;display:block;margin:4px 0 16px}.FAIL{color:#b00020;font-weight:bold}</style></head><body>");
        h.Append($"<h1>PlutoLab stress report</h1><h2 class=\"{(r.Verdict.StartsWith("FAIL") ? "FAIL" : "")}\">{E(r.Verdict)}</h2>");
        h.Append("<table>");
        foreach (var (k, v) in new (string, string)[]
        {
            ("Run", r.Id), ("Mode", r.Simulated ? "SIMULATION" : $"HARDWARE ({r.Options.Mode})"), ("Device", r.Device), ("Serial", r.Serial),
            ("Firmware", r.Firmware), ("libiio", r.Libiio), ("Commit", r.Commit), ("Started (UTC)", r.Started.ToString("u")),
            ("Duration", string.Create(Inv, $"{r.Seconds:F0} s")), ("Parameters", JsonSerializer.Serialize(r.Options with { ExpectedSerial = "" })),
        }) h.Append($"<tr><th>{k}</th><td>{E(v)}</td></tr>");
        h.Append("</table><h2>Tests</h2><table><tr><th>Test</th><th>Done</th><th>Target</th><th>Failures</th><th>Verdict</th><th>Figures</th><th>Note</th></tr>");
        foreach (var w in r.Workloads)
            h.Append($"<tr><td>{w.Name}</td><td>{w.Done}</td><td>{w.Target}</td><td>{w.Failures}</td><td class=\"{w.Verdict}\">{w.Verdict}</td><td>" +
                     E(string.Join("; ", w.Metrics.Select(m => string.Create(Inv, $"{m.Key} {m.Value:0.##}")))) + $"</td><td>{E(w.Note)}</td></tr>");
        h.Append("</table><h2>Resource growth</h2><ul>" + string.Concat(r.LeakFindings.Select(l => $"<li>{E(l)}</li>")) + "</ul>");
        h.Append("<h2>Failures</h2>");
        if (r.Failures.Length == 0) h.Append("<p>None recorded.</p>");
        else
        {
            h.Append("<table><tr><th>Test</th><th>Iteration</th><th>Seed</th><th>Kind</th><th>Message</th><th>Last steps</th></tr>");
            foreach (var f in r.Failures)
                h.Append($"<tr><td>{f.Workload}</td><td>{f.Iteration}</td><td>{f.Seed}</td><td>{f.Kind}</td><td>{E(f.Message)}</td><td>{E(string.Join(" | ", f.History))}</td></tr>");
            h.Append("</table>");
        }
        h.Append("<h2>Graphs</h2>");
        foreach (var (name, get) in new (string, Func<StressSample, double?>)[]
        {
            ("CPU %", s => s.CpuPercent), ("Private memory MB", s => s.PrivateMb), ("Managed heap MB", s => s.ManagedMb),
            ("Threads", s => s.Threads), ("Handles", s => s.Handles), ("Samples per second", s => s.SamplesPerSecond), ("Temperature °C", s => s.TemperatureC),
        })
        {
            var p = samples.Where(s => get(s) is not null).Select(s => (x: s.Seconds, y: get(s)!.Value)).ToArray();
            if (p.Length < 2) continue;
            double x0 = p[0].x, dx = Math.Max(1e-9, p[^1].x - x0), lo = p.Min(v => v.y), hi = p.Max(v => v.y), dy = Math.Max(1e-9, hi - lo);
            int every = Math.Max(1, p.Length / 900);
            var line = string.Join(' ', p.Where((_, k) => k % every == 0).Select(v => string.Create(Inv, $"{900 * (v.x - x0) / dx:F1},{95 - 90 * (v.y - lo) / dy:F1}")));
            h.Append(string.Create(Inv, $"<div>{E(name)}: {lo:0.##} … {hi:0.##} over {dx:F0} s</div>"));
            h.Append($"<svg width=\"900\" height=\"100\"><polyline fill=\"none\" stroke=\"#1565c0\" points=\"{line}\"/></svg>");
        }
        h.Append("<h2>Limitations</h2><ul>" + string.Concat(r.Limitations.Select(l => $"<li>{E(l)}</li>")) + "</ul></body></html>");
        return h.ToString();
    }
}
