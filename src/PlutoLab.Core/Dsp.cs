using System.Numerics;

namespace PlutoLab.Core;

public static class Db
{
    public static double FromPower(double p) => 10 * Math.Log10(Math.Max(p, 1e-30));
    public static double ToPower(double db) => Math.Pow(10, db / 10);
    public static double ToAmplitude(double db) => Math.Pow(10, db / 20);
}

public enum WindowKind { Rectangular, Hann, BlackmanHarris, FlatTop }

/// <summary>
/// Power spectrum, ascending frequency. Power[k] is linear, 1.0 = full-scale complex tone (0 dBFS).
/// NaN marks a gap. Density = Power / EnbwHz.
/// </summary>
public sealed record Spectrum(double[] FrequencyHz, double[] Power, double EnbwHz)
{
    public int Length => Power.Length;
    public double LevelDb(int k) => Db.FromPower(Power[k]);
    public double PsdDb(int k) => Db.FromPower(Power[k] / EnbwHz);
}

public static class Dsp
{
    /// <summary>In-place iterative radix-2 FFT. Length must be a power of two.</summary>
    public static void Fft(Complex[] x)
    {
        int n = x.Length;
        if (!BitOperations.IsPow2(n)) throw new ArgumentException("FFT length must be a power of two.");
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j |= bit;
            if (i < j) (x[i], x[j]) = (x[j], x[i]);
        }
        var tw = Twiddles(n);
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len / 2, stride = n / len;
            for (int i = 0; i < n; i += len)
                for (int k = 0; k < half; k++)
                {
                    var v = x[i + k + half] * tw[k * stride];
                    x[i + k + half] = x[i + k] - v;
                    x[i + k] += v;
                }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Complex[]> TwiddleCache = new();
    private static Complex[] Twiddles(int n) => TwiddleCache.GetOrAdd(n, static size =>
    {
        var t = new Complex[size / 2];
        for (int k = 0; k < t.Length; k++) t[k] = Complex.FromPolarCoordinates(1, -2 * Math.PI * k / size);
        return t;
    });

    public static double[] Window(WindowKind kind, int n)
    {
        double[] a = kind switch
        {
            WindowKind.Rectangular => [1],
            WindowKind.Hann => [0.5, 0.5],
            WindowKind.BlackmanHarris => [0.35875, 0.48829, 0.14128, 0.01168],
            _ => [0.21557895, 0.41663158, 0.277263158, 0.083578947, 0.006947368],
        };
        var w = new double[n];
        for (int i = 0; i < n; i++)
            for (int k = 0; k < a.Length; k++)
                w[i] += (k % 2 == 0 ? 1 : -1) * a[k] * Math.Cos(2 * Math.PI * k * i / n);
        return w;
    }

    public static double EnbwBins(WindowKind kind)
    {
        var w = Window(kind, 4096);
        double s = w.Sum(), s2 = w.Sum(v => v * v);
        return w.Length * s2 / (s * s);
    }

    public static int FftSizeForRbw(double rbwHz, double sampleRateHz, WindowKind kind, int min = 64, int max = 65536)
    {
        if (!(rbwHz > 0)) throw new ArgumentOutOfRangeException(nameof(rbwHz), "RBW must be positive.");
        double need = EnbwBins(kind) * sampleRateHz / rbwHz;
        int n = min;
        while (n < need && n < max) n <<= 1;
        return n;
    }

    public static Spectrum Compute(ReadOnlySpan<Complex> iq, double sampleRateHz, double loHz, WindowKind kind)
    {
        int n = iq.Length;
        var w = Window(kind, n);
        double sum = 0, sum2 = 0;
        var x = new Complex[n];
        for (int i = 0; i < n; i++) { x[i] = iq[i] * w[i]; sum += w[i]; sum2 += w[i] * w[i]; }
        Fft(x);
        var f = new double[n];
        var p = new double[n];
        for (int k = 0; k < n; k++)
        {
            int src = (k + n / 2) % n;                       // negative frequencies first
            var v = x[src] / sum;
            p[k] = v.Real * v.Real + v.Imaginary * v.Imaginary;
            f[k] = loHz + (k - n / 2) * sampleRateHz / n;
        }
        return new Spectrum(f, p, sampleRateHz * sum2 / (sum * sum));
    }

    /// <summary>Keep only the bins inside [start, stop].</summary>
    public static Spectrum Crop(Spectrum s, double startHz, double stopHz)
    {
        int a = 0, b = s.Length;
        while (a < b && s.FrequencyHz[a] < startHz) a++;
        while (b > a && s.FrequencyHz[b - 1] > stopHz) b--;
        return new Spectrum(s.FrequencyHz[a..b], s.Power[a..b], s.EnbwHz);
    }

    /// <summary>Single-pole video filter on linear power; alpha = min(1, VBW/RBW).</summary>
    public static double[] VideoFilter(double[]? previous, double[] current, double alpha)
    {
        if (previous is null || previous.Length != current.Length || alpha >= 1) return (double[])current.Clone();
        var r = new double[current.Length];
        for (int i = 0; i < r.Length; i++)
            r[i] = double.IsNaN(previous[i]) ? current[i] : previous[i] + alpha * (current[i] - previous[i]);
        return r;
    }
}
