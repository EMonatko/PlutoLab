using System.Numerics;

namespace PlutoLab.Core.SelfCalibration;

/// <summary>
/// One loopback measurement. Tone, carrier leakage, image, second harmonic and DC land on separate coherent bins:
/// with m bins as unit the tone is at 3m, leakage at m, image at -m, harmonic at 5m, receiver DC at 0.
/// </summary>
public sealed class LoopbackCalibrationService(IPlutoDevice device, SelfCalConfig config)
{
    public int UnitBins { get; } = Math.Max(8, (int)Math.Round(config.OffsetHz / 2 / (config.SampleRateHz / config.FftSize)));

    public Measurement Measure(string purpose, double frequencyHz, double rxGainDb, double txAttenDb, CancellationToken ct)
    {
        int n = config.FftSize, m = UnitBins;
        double bin = config.SampleRateHz / n, offset = 2 * m * bin;
        double txLo = Math.Round(frequencyHz - offset), rxLo = Math.Round(frequencyHz - 3 * m * bin);
        ct.ThrowIfCancellationRequested();
        device.AllTxOff();                                   // never retune with the output on
        try
        {
            device.ConfigureRx(new RxConfig(rxLo, config.SampleRateHz, config.BandwidthHz, rxGainDb, rxGainDb));
            var tone = new TxTone(offset, Db.ToAmplitude(config.AmplitudeDbfs), 0);
            device.StartTx(new TxPlan(txLo, config.SampleRateHz, [new TxChannelPlan(config.TxChannel - 1, txAttenDb, [tone], null)]));

            double sum = 0, image = 0, leak = 0, harmonic = 0, dc = 0, noise = 0, peak = 0;
            bool overload = false;
            var levels = new double[config.Averages];
            for (int a = 0; a < config.Averages; a++)
            {
                ct.ThrowIfCancellationRequested();
                var frame = device.Capture(n, ct);
                var x = frame.Channels[config.RxChannel - 1];
                overload |= frame.Overload;
                foreach (var z in x) peak = Math.Max(peak, Math.Max(Math.Abs(z.Real), Math.Abs(z.Imaginary)));
                var s = Dsp.Compute(x, frame.Config.SampleRateHz, 0, WindowKind.FlatTop);
                double Near(int k) { double best = 0; for (int i = n / 2 + k - 3; i <= n / 2 + k + 3; i++) best = Math.Max(best, s.Power[i]); return best; }
                double p = Near(3 * m);
                levels[a] = Db.FromPower(p);
                sum += p; image += Near(-m); leak += Near(m); harmonic += Near(5 * m); dc += Near(0);
                noise += s.Power.Order().ElementAt(n / 2);
            }
            double count = config.Averages, level = Db.FromPower(sum / count), floor = Db.FromPower(noise / count);
            double mean = levels.Average(), std = Math.Sqrt(levels.Sum(v => (v - mean) * (v - mean)) / count);
            double peakDb = 20 * Math.Log10(Math.Max(peak, 1e-9));
            string rejected = overload ? "clipped" : peakDb > config.MaxPeakDbfs ? "near full scale (compression risk)"
                : level - floor < config.MinSnrDb ? "too close to the noise floor" : "";
            double Rel(double v) => Db.FromPower(v / count) - level;
            var temperature = (device as ITemperatureSensor)?.TemperatureC;
            if (temperature > config.MaxTemperatureC)
                throw new InvalidOperationException($"Temperature {temperature:F1} °C is above the {config.MaxTemperatureC} °C limit.");
            return new Measurement(purpose, frequencyHz, rxGainDb, txAttenDb, level, std, level - floor,
                Rel(image), Rel(leak), Rel(harmonic), Db.FromPower(dc / count), floor, peakDb, temperature, rejected, DateTimeOffset.UtcNow);
        }
        finally { device.AllTxOff(); }
    }
}
