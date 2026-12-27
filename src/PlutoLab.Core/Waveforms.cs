using System.Globalization;
using System.Numerics;

namespace PlutoLab.Core;

/// <summary>Buffers are cyclic: every periodic component is snapped to a multiple of fs/N so the loop is seamless.</summary>
public sealed record Waveform(Complex[] Iq, double SampleRateHz, double PeakAmplitude, double CrestDb, double LoopStep, string Note)
{
    public static Waveform From(Complex[] iq, double fs, string note = "")
    {
        double peak = 0, sum = 0;
        foreach (var z in iq) { peak = Math.Max(peak, z.Magnitude); sum += z.Magnitude * z.Magnitude; }
        double rms = Math.Sqrt(sum / Math.Max(1, iq.Length));
        double step = iq.Length > 1 ? (iq[0] - iq[^1]).Magnitude : 0;
        return new Waveform(iq, fs, peak, rms > 0 ? 20 * Math.Log10(peak / rms) : 0, step, note);
    }
}

public enum Modulation { Bpsk, Qpsk, Psk8, Qam16, Qam64, Qam256, Fsk, Gfsk }

public static class Waveforms
{
    public const int MaxSamples = 1 << 20;

    public static double Snap(double hz, double fs, int n) => Math.Round(hz * n / fs) * fs / n;

    private static void Check(double fs, int n, double occupiedHalfHz)
    {
        if (n is < 16 or > MaxSamples) throw new ArgumentException($"Buffer length must be 16..{MaxSamples}.");
        if (occupiedHalfHz > 0.45 * fs)
            throw new ArgumentException(FormattableString.Invariant($"Occupied bandwidth ±{occupiedHalfHz} Hz exceeds ±{0.45 * fs} Hz."));
    }

    private static Complex[] Build(int n, Func<int, Complex> f)
    {
        var x = new Complex[n];
        for (int i = 0; i < n; i++) x[i] = f(i);
        return x;
    }

    public static Waveform Tones(double fs, int n, params TxTone[] tones)
    {
        Check(fs, n, tones.Length == 0 ? 0 : tones.Max(t => Math.Abs(t.OffsetHz)));
        if (tones.Sum(t => t.Amplitude) > 1 + 1e-9) throw new ArgumentException("Tone amplitudes sum above full scale.");
        var snapped = tones.Select(t => t with { OffsetHz = Snap(t.OffsetHz, fs, n) }).ToArray();
        return Waveform.From(Build(n, i => snapped.Aggregate(Complex.Zero, (a, t) =>
            a + Complex.FromPolarCoordinates(t.Amplitude, 2 * Math.PI * t.OffsetHz * i / fs + t.PhaseDeg * Math.PI / 180))), fs);
    }

    public static Waveform Am(double fs, int n, double carrierHz, double rateHz, double depth, double amplitude = 0.5)
    {
        double fm = Snap(rateHz, fs, n), fc = Snap(carrierHz, fs, n);
        if (depth is < 0 or > 1 || amplitude * (1 + depth) > 1) throw new ArgumentException("AM depth/amplitude would clip.");
        Check(fs, n, Math.Abs(fc) + fm);
        return Waveform.From(Build(n, i => Complex.FromPolarCoordinates(
            amplitude * (1 + depth * Math.Cos(2 * Math.PI * fm * i / fs)), 2 * Math.PI * fc * i / fs)), fs);
    }

    public static Waveform Fm(double fs, int n, double carrierHz, double rateHz, double deviationHz, double amplitude = 0.8)
    {
        double fm = Snap(rateHz, fs, n), fc = Snap(carrierHz, fs, n);
        if (fm <= 0) throw new ArgumentException("Modulation rate is too low for this buffer length.");
        Check(fs, n, Math.Abs(fc) + deviationHz + fm);
        double beta = deviationHz / fm;
        return Waveform.From(Build(n, i => Complex.FromPolarCoordinates(amplitude,
            2 * Math.PI * fc * i / fs + beta * Math.Sin(2 * Math.PI * fm * i / fs))), fs);
    }

    public static Waveform Pm(double fs, int n, double carrierHz, double rateHz, double peakDeg, double amplitude = 0.8)
    {
        double fm = Snap(rateHz, fs, n), fc = Snap(carrierHz, fs, n), dev = peakDeg * Math.PI / 180;
        Check(fs, n, Math.Abs(fc) + (dev + 1) * fm);
        return Waveform.From(Build(n, i => Complex.FromPolarCoordinates(amplitude,
            2 * Math.PI * fc * i / fs + dev * Math.Sin(2 * Math.PI * fm * i / fs))), fs);
    }

    /// <summary>The buffer length is one period, so period timing is exact to one sample.</summary>
    public static Waveform Pulse(double fs, double periodS, double widthS, double delayS = 0, double carrierHz = 0, double amplitude = 0.8)
    {
        int n = (int)Math.Round(periodS * fs), w = (int)Math.Round(widthS * fs), d = (int)Math.Round(delayS * fs);
        if (w < 1 || w >= n || d < 0 || d + w > n) throw new ArgumentException("Pulse width/delay do not fit in the period.");
        double fc = Snap(carrierHz, fs, n);
        Check(fs, n, Math.Abs(fc));
        return Waveform.From(Build(n, i => i >= d && i < d + w
            ? Complex.FromPolarCoordinates(amplitude, 2 * Math.PI * fc * i / fs) : Complex.Zero), fs,
            FormattableString.Invariant($"duty {100.0 * w / n:F2}%, width {w / fs * 1e6:F3} us"));
    }

    public static int[] Prbs9(int count, int seed = 0x1FF)
    {
        var bits = new int[count];
        int s = seed & 0x1FF;
        if (s == 0) s = 0x1FF;
        for (int i = 0; i < count; i++)
        {
            int b = ((s >> 8) ^ (s >> 4)) & 1;
            s = ((s << 1) | b) & 0x1FF;
            bits[i] = b;
        }
        return bits;
    }

    public static int BitsPerSymbol(Modulation m) => m switch
    {
        Modulation.Qpsk => 2, Modulation.Psk8 => 3, Modulation.Qam16 => 4, Modulation.Qam64 => 6, Modulation.Qam256 => 8, _ => 1,
    };

    /// <summary>Gray-mapped constellation with unit average energy, indexed by the MSB-first bit value.</summary>
    public static Complex[] Constellation(Modulation m)
    {
        int bits = BitsPerSymbol(m), size = 1 << bits;
        var pts = new Complex[size];
        static int Gray(int v) => v ^ (v >> 1);
        if (m == Modulation.Bpsk) return [1, -1];
        if (m is Modulation.Qpsk or Modulation.Psk8)
        {
            for (int k = 0; k < size; k++)
                pts[Gray(k)] = Complex.FromPolarCoordinates(1, 2 * Math.PI * k / size + (m == Modulation.Qpsk ? Math.PI / 4 : 0));
            return pts;
        }
        if (m is Modulation.Fsk or Modulation.Gfsk) throw new ArgumentException("FSK has no IQ constellation.");
        int side = 1 << (bits / 2);
        double norm = Math.Sqrt(2.0 * (side * side - 1) / 3);
        for (int i = 0; i < side; i++)
            for (int q = 0; q < side; q++)
                pts[(Gray(i) << (bits / 2)) | Gray(q)] = new Complex(2 * i - side + 1, 2 * q - side + 1) / norm;
        return pts;
    }

    private static double[] RootRaisedCosine(int sps, double beta, int spanSymbols)
    {
        var h = new double[sps * spanSymbols + 1];
        for (int i = 0; i < h.Length; i++)
        {
            double t = (i - h.Length / 2) / (double)sps;
            if (Math.Abs(t) < 1e-9) h[i] = 1 - beta + 4 * beta / Math.PI;
            else if (Math.Abs(Math.Abs(t) - 1 / (4 * beta)) < 1e-9)
                h[i] = beta / Math.Sqrt(2) * ((1 + 2 / Math.PI) * Math.Sin(Math.PI / (4 * beta)) + (1 - 2 / Math.PI) * Math.Cos(Math.PI / (4 * beta)));
            else
                h[i] = (Math.Sin(Math.PI * t * (1 - beta)) + 4 * beta * t * Math.Cos(Math.PI * t * (1 + beta)))
                       / (Math.PI * t * (1 - 16 * beta * beta * t * t));
        }
        return h;
    }

    /// <summary>
    /// PSK/QAM: root-raised-cosine, circular convolution (no start transient; the loop is seamless).
    /// FSK/GFSK: continuous phase, ±deviation, Gaussian BT=0.5 for GFSK. Peak is normalised to amplitude.
    /// </summary>
    public static Waveform Digital(Modulation m, double fs, double symbolRate, int symbols = 512,
        double rollOff = 0.35, double amplitude = 0.7, double deviationHz = 0, int[]? data = null)
    {
        int sps = (int)Math.Round(fs / symbolRate);
        if (sps < 2) throw new ArgumentException("Need at least 2 samples per symbol.");
        if (rollOff is <= 0 or > 1) throw new ArgumentException("Roll-off must be in (0,1].");
        long total = (long)sps * symbols;
        if (total > MaxSamples || symbols < 16) throw new ArgumentException("Symbol count does not fit the buffer limits.");
        int n = (int)total, bps = BitsPerSymbol(m);
        var bits = data ?? Prbs9(symbols * bps);
        if (bits.Length < symbols * bps) throw new ArgumentException("Not enough data bits.");
        var x = new Complex[n];
        double rate = fs / sps;

        if (m is Modulation.Fsk or Modulation.Gfsk)
        {
            double dev = deviationHz > 0 ? deviationHz : rate / 2;
            Check(fs, n, dev + rate);
            var f = new double[n];
            for (int i = 0; i < n; i++) f[i] = bits[i / sps] == 1 ? dev : -dev;
            if (m == Modulation.Gfsk)
            {
                double sigma = sps * Math.Sqrt(Math.Log(2)) / (2 * Math.PI * 0.5);
                int half = (int)Math.Ceiling(3 * sigma);
                var g = Enumerable.Range(-half, 2 * half + 1).Select(k => Math.Exp(-k * k / (2 * sigma * sigma))).ToArray();
                double gs = g.Sum();
                var src = (double[])f.Clone();
                for (int i = 0; i < n; i++)
                {
                    double acc = 0;
                    for (int k = -half; k <= half; k++) acc += g[k + half] * src[((i + k) % n + n) % n];
                    f[i] = acc / gs;
                }
            }
            double drift = f.Sum() / n;                        // close the phase loop
            double phase = 0;
            for (int i = 0; i < n; i++)
            {
                x[i] = Complex.FromPolarCoordinates(amplitude, phase);
                phase += 2 * Math.PI * (f[i] - drift) / fs;
            }
            return Waveform.From(x, fs, FormattableString.Invariant($"{rate:F0} Bd, {sps} sps, loop frequency correction {-drift:F2} Hz"));
        }

        Check(fs, n, rate * (1 + rollOff) / 2);
        var map = Constellation(m);
        var h = RootRaisedCosine(sps, rollOff, 10);
        for (int s = 0; s < symbols; s++)
        {
            int v = 0;
            for (int b = 0; b < bps; b++) v = (v << 1) | bits[s * bps + b];
            for (int k = 0; k < h.Length; k++) x[((s * sps + k - h.Length / 2) % n + n) % n] += map[v] * h[k];
        }
        double peak = x.Max(z => z.Magnitude);
        for (int i = 0; i < n; i++) x[i] *= amplitude / peak;
        return Waveform.From(x, fs, FormattableString.Invariant($"{rate:F0} Bd, {sps} sps, RRC {rollOff}"));
    }

    public static Waveform Multitone(double fs, int n, int count, double spacingHz, double amplitude = 0.8)
    {
        if (count is < 1 or > 1024) throw new ArgumentException("Tone count must be 1..1024.");
        double half = (count - 1) / 2.0;
        var tones = Enumerable.Range(0, count)
            .Select(k => new TxTone((k - half) * spacingHz, amplitude / count, 180.0 * k * k / count)).ToArray();  // Newman phases
        return Tones(fs, n, tones);
    }

    public static Waveform Chirp(double fs, int n, double startHz, double stopHz, double amplitude = 0.8)
    {
        Check(fs, n, Math.Max(Math.Abs(startHz), Math.Abs(stopHz)));
        double t = n / fs;
        return Waveform.From(Build(n, i =>
        {
            double s = i / fs;
            return Complex.FromPolarCoordinates(amplitude, 2 * Math.PI * (startHz * s + (stopHz - startHz) * s * s / (2 * t)));
        }), fs, "linear chirp; phase steps at the loop point");
    }

    /// <summary>Seeded complex Gaussian noise, optionally brick-wall limited to bandwidthHz. RMS set, peaks clipped.</summary>
    public static Waveform Noise(double fs, int n, double rms = 0.2, double bandwidthHz = 0, int seed = 1)
    {
        if (!BitOperations.IsPow2(n)) throw new ArgumentException("Noise length must be a power of two.");
        Check(fs, n, bandwidthHz / 2);
        var rng = new Random(seed);
        double G() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
        var x = Build(n, _ => new Complex(G(), G()));
        if (bandwidthHz > 0)
        {
            Dsp.Fft(x);
            for (int k = 0; k < n; k++)
                if (Math.Abs((k <= n / 2 ? k : k - n) * fs / n) > bandwidthHz / 2) x[k] = 0;
            for (int k = 0; k < n; k++) x[k] = Complex.Conjugate(x[k]);
            Dsp.Fft(x);
            for (int k = 0; k < n; k++) x[k] = Complex.Conjugate(x[k]) / n;
        }
        double scale = rms / Math.Sqrt(x.Sum(z => z.Magnitude * z.Magnitude) / n);
        int clipped = 0;
        for (int i = 0; i < n; i++)
        {
            var z = x[i] * scale;
            if (z.Magnitude > 1) { z /= z.Magnitude; clipped++; }
            x[i] = z;
        }
        return Waveform.From(x, fs, $"seed {seed}, {clipped} clipped");
    }

    /// <summary>CSV of "i,q" rows in full-scale units. Out-of-range data is rejected unless scaling is confirmed.</summary>
    public static Waveform ImportCsv(TextReader reader, double fs, bool allowScale = false)
    {
        var list = new List<Complex>();
        int row = 0;
        for (string? line; (line = reader.ReadLine()) is not null;)
        {
            row++;
            if (string.IsNullOrWhiteSpace(line) || line[0] == '#') continue;
            var p = line.Split(',');
            if (p.Length != 2 || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var i)
                || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var q)
                || !double.IsFinite(i) || !double.IsFinite(q))
                throw new InvalidDataException($"Bad IQ row {row}.");
            list.Add(new Complex(i, q));
            if (list.Count > MaxSamples) throw new InvalidDataException("IQ file is too large.");
        }
        return Finish(list.ToArray(), fs, allowScale);
    }

    /// <summary>Raw interleaved float32 little-endian I,Q.</summary>
    public static Waveform ImportBinary(Stream s, double fs, bool allowScale = false)
    {
        if (s.Length % 8 != 0 || s.Length > 8L * MaxSamples) throw new InvalidDataException("Bad IQ file length.");
        using var r = new BinaryReader(s);
        var x = new Complex[s.Length / 8];
        for (int i = 0; i < x.Length; i++)
        {
            x[i] = new Complex(r.ReadSingle(), r.ReadSingle());
            if (!double.IsFinite(x[i].Real) || !double.IsFinite(x[i].Imaginary)) throw new InvalidDataException("Non-finite sample.");
        }
        return Finish(x, fs, allowScale);
    }

    private static Waveform Finish(Complex[] x, double fs, bool allowScale)
    {
        if (x.Length < 16) throw new InvalidDataException("IQ file needs at least 16 samples.");
        double peak = x.Max(z => Math.Max(Math.Abs(z.Real), Math.Abs(z.Imaginary)));
        if (peak > 1)
        {
            if (!allowScale) throw new InvalidDataException(FormattableString.Invariant($"Peak {peak:F3} exceeds full scale; confirm scaling."));
            for (int i = 0; i < x.Length; i++) x[i] /= peak;
        }
        return Waveform.From(x, fs, peak > 1 ? "rescaled on request" : "");
    }
}
