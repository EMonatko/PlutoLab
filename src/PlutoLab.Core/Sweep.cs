namespace PlutoLab.Core;

public sealed record SweepSegment(double LoHz, double StartHz, double StopHz);
public sealed record SweepResult(Spectrum Spectrum, int Segments, int Failed, long ElapsedMs, bool Overload);

/// <summary>
/// Stitched sweep. Each segment uses only one side of the LO, [0.05, 0.40]·fs away from it, so the
/// DC artifact never lands on the displayed axis and adjacent slices never overlap.
/// </summary>
public static class Sweep
{
    public const double DcGuard = 0.05, Edge = 0.40;

    public static IReadOnlyList<SweepSegment> Plan(double startHz, double stopHz, double fs, DeviceCaps caps)
    {
        if (!(stopHz > startHz)) throw new ArgumentException("Stop must be above start.");
        double guard = DcGuard * fs, width = (Edge - DcGuard) * fs;
        DeviceRules.Range("start", startHz, caps.LoMinHz - Edge * fs, caps.LoMaxHz + Edge * fs, "Hz");
        DeviceRules.Range("stop", stopHz, caps.LoMinHz - Edge * fs, caps.LoMaxHz + Edge * fs, "Hz");
        int count = (int)Math.Ceiling((stopHz - startHz) / width - 1e-9);
        if (count > 2000) throw new ArgumentException($"Sweep needs {count} segments (max 2000); raise the sample rate or narrow the span.");
        var list = new List<SweepSegment>(count);
        for (int i = 0; i < count; i++)
        {
            double a = startHz + i * width, b = Math.Min(a + width, stopHz);
            double lo = a - guard;                             // slice above the LO
            if (lo < caps.LoMinHz) lo = b + guard;             // or below it at the low band edge
            if (lo > caps.LoMaxHz || lo < caps.LoMinHz)
                throw new ArgumentException("Span reaches outside the tunable range.");
            list.Add(new SweepSegment(lo, a, b));
        }
        return list;
    }

    public static SweepResult Run(IPlutoDevice dev, IReadOnlyList<SweepSegment> plan, RxConfig settings,
        int fftSize, WindowKind window, int channel, int averages = 1, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var f = new List<double>();
        var p = new List<double>();
        double enbw = settings.SampleRateHz / fftSize * Dsp.EnbwBins(window);
        double bin = settings.SampleRateHz / fftSize;
        int failed = 0;
        bool overload = false;
        for (int s = 0; s < plan.Count; s++)
        {
            ct.ThrowIfCancellationRequested();
            var seg = plan[s];
            bool last = s == plan.Count - 1;
            // Bins sit on one global grid so slices join with no hole and no duplicate.
            int first = (int)Math.Ceiling((seg.StartHz - plan[0].StartHz) / bin - 1e-6);
            int end = last ? (int)Math.Floor((seg.StopHz - plan[0].StartHz) / bin + 1e-6) + 1
                           : (int)Math.Ceiling((seg.StopHz - plan[0].StartHz) / bin - 1e-6);
            Spectrum? got = null;
            try
            {
                dev.ConfigureRx(settings with { LoHz = seg.LoHz });
                double[]? acc = null;
                for (int a = 0; a < Math.Max(1, averages); a++)
                {
                    var frame = dev.Capture(fftSize, ct);
                    overload |= frame.Overload;
                    var one = Dsp.Compute(frame.Channels[channel], settings.SampleRateHz, seg.LoHz, window);
                    acc ??= new double[one.Length];
                    for (int i = 0; i < acc.Length; i++) acc[i] += one.Power[i] / Math.Max(1, averages);
                    got = one with { Power = acc };
                }
            }
            catch (IOException) { got = null; failed++; }
            for (int g = first; g < end; g++)
            {
                double freq = plan[0].StartHz + g * bin;
                double power = double.NaN;
                if (got is not null)
                {
                    int k = (int)Math.Round((freq - got.FrequencyHz[0]) / bin);
                    if (k >= 0 && k < got.Length) power = got.Power[k];
                }
                f.Add(freq);
                p.Add(power);
            }
        }
        return new SweepResult(new Spectrum([.. f], [.. p], enbw), plan.Count, failed, sw.ElapsedMilliseconds, overload);
    }
}
