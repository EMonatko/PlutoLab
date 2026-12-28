using System.Numerics;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

/// <summary>Plots of a calculated waveform. Nothing here is a measurement.</summary>
public static class PreviewFrames
{
    private const int Points = 1000;

    public static PlotFrame Build(Waveform w, GenChannel g, PreviewMode mode, int channel)
    {
        double fs = w.SampleRateHz;
        int n = w.Iq.Length;
        if (mode == PreviewMode.Spectrum)
        {
            int size = 1;
            while (size * 2 <= Math.Min(n, 8192)) size *= 2;
            var s = Trace.Detect(Dsp.Compute(w.Iq.AsSpan(0, size), fs, 0, WindowKind.BlackmanHarris), 500, Detector.Peak);
            return new PlotFrame(s.FrequencyHz, [Enumerable.Range(0, s.Length).Select(s.LevelDb).ToArray()], 0, 10, "dBFS", false) { Channels = [channel] };
        }
        if (mode == PreviewMode.Constellation)
        {
            int step = Math.Max(1, n / 4000);
            var pick = Enumerable.Range(0, n / step).Select(k => w.Iq[k * step]).ToArray();
            return new PlotFrame(pick.Select(z => z.Real).ToArray(), [pick.Select(z => z.Imaginary).ToArray()], 1.1, 0.22, "Q (full scale)", false)
                { Channels = [channel], Points = true };
        }

        bool pulse = g.Kind == "PULSE";
        // A pulse is shown over its whole period; other waveforms over their first samples.
        int shown = pulse || mode == PreviewMode.Envelope ? n : Math.Min(n, mode == PreviewMode.IqSamples ? 64 : 400);
        PlotFrame frame;
        if (mode == PreviewMode.Envelope)
        {
            var (t, e) = Reduce(w.Iq, shown, fs, z => z.Magnitude, peaksOnly: true);
            frame = new PlotFrame(t, [e], 1.1, 0.11, "Envelope (full scale)", true) { Channels = [channel] };
        }
        else
        {
            var (t, i) = Reduce(w.Iq, shown, fs, z => z.Real, peaksOnly: false);
            var (_, q) = Reduce(w.Iq, shown, fs, z => z.Imaginary, peaksOnly: false);
            frame = new PlotFrame(t, [i, q], 1.1, 0.22, "I (yellow) / Q (blue)", true) { Channels = [1, 2], Points = false };
        }
        if (!pulse) return frame;

        var p = new PulseTiming(g.PeriodS, g.WidthS, g.PulseDelayS);
        string T(double v) => Engineering.Display(Quantity.Time, v);
        double top = frame.Top, height = 10 * frame.PerDiv, end = frame.X[^1];
        return frame with
        {
            Notes =
            [
                new(0, top - height * .02, $"Period {T(p.PeriodS)} · PRF {Engineering.Display(Quantity.Frequency, p.PrfHz)} · duty {p.DutyPercent:0.##} % · delay {T(p.DelayS)}"),
                new(Math.Min(end, p.DelayS), top - height * .13, $"ON {T(p.WidthS)} (width)"),
                new(Math.Min(end * .9, p.DelayS + p.WidthS + p.OffS / 4), top - height * .24, $"OFF {T(p.OffS)}"),
            ],
        };
    }

    /// <summary>Keeps at most about a thousand points; each bucket keeps its largest excursion.</summary>
    private static (double[] T, double[] V) Reduce(Complex[] x, int count, double fs, Func<Complex, double> value, bool peaksOnly)
    {
        int step = Math.Max(1, count / Points);
        int buckets = count / step;
        var t = new double[buckets];
        var v = new double[buckets];
        for (int b = 0; b < buckets; b++)
        {
            double best = value(x[b * step]);
            for (int k = 1; k < step; k++)
            {
                double candidate = value(x[b * step + k]);
                if (peaksOnly ? candidate > best : Math.Abs(candidate) > Math.Abs(best)) best = candidate;
            }
            (t[b], v[b]) = (b * step / fs, best);
        }
        return (t, v);
    }
}
