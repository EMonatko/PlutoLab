using System.Numerics;

namespace PlutoLab.Core.Diagnostics;

public sealed class StressContext
{
    public required StressOptions Options { get; init; }
    public required Func<GuardedDevice> Open { get; init; }
    public required DeviceCaps Caps { get; init; }
    public required Random Random { get; init; }
    public bool Transmit => Options.Mode != StressMode.RxOnly;
    public Queue<string> History { get; } = new();
    public void Remember(string step) { History.Enqueue(step); if (History.Count > 10) History.Dequeue(); }
}

/// <summary>A repeated step that throws when it finds something wrong.</summary>
public abstract class Workload(string name, long target, double weight) : IDisposable
{
    public string Name { get; } = name;
    public long Target { get; } = target;
    public double Weight { get; } = weight;
    public virtual bool NeedsTx => false;
    public virtual string Note => "";
    public Dictionary<string, double> Metrics { get; } = [];
    protected StressContext C = null!;
    /// <summary>Iterations completed by one step.</summary>
    public virtual int PerStep => 1;

    public virtual void Start(StressContext context) => C = context;
    public abstract void Step(long iteration, CancellationToken ct);
    public virtual void Dispose() { }

    protected void Count(string metric, double add = 1) => Metrics[metric] = Metrics.GetValueOrDefault(metric) + add;
    protected void Max(string metric, double v) => Metrics[metric] = Math.Max(Metrics.GetValueOrDefault(metric, double.MinValue), v);

    protected static void Require(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }

    protected static void Throws<T>(Action action, string what) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException(what + " was not rejected.");
    }

    protected double Between(double a, double b) => a + C.Random.NextDouble() * (b - a);

    protected RxConfig RandomRx() => new(
        Math.Round(Between(Math.Max(C.Caps.LoMinHz, 400e6), Math.Min(C.Caps.LoMaxHz, 3.7e9))),
        Math.Round(Between(2.1e6, 10e6)), Math.Round(Between(1e6, 8e6)), C.Random.Next(0, 61), C.Random.Next(0, 61));

    protected static void Validate(SampleFrame f, DeviceCaps caps, int samples)
    {
        Require(f.Channels.Length == caps.RxCount, $"{f.Channels.Length} channels instead of {caps.RxCount}.");
        foreach (var x in f.Channels)
        {
            Require(x.Length == samples, $"Partial read: {x.Length} of {samples}.");
            bool any = false;
            foreach (var z in x)
            {
                Require(double.IsFinite(z.Real) && double.IsFinite(z.Imaginary) && Math.Abs(z.Real) <= 1 && Math.Abs(z.Imaginary) <= 1,
                    "Malformed IQ sample.");
                any |= z.Real != 0 || z.Imaginary != 0;
            }
            Require(any, "The frame is all zeros (silent stream).");
        }
    }
}

/// <summary>A workload that keeps one device open.</summary>
public abstract class DeviceWorkload(string name, long target, double weight) : Workload(name, target, weight)
{
    private GuardedDevice? _device;
    protected GuardedDevice Device => _device ??= C.Open();
    /// <summary>From the device already open; opening another one only to read it would disturb the run.</summary>
    public double? Temperature => _device?.TemperatureC;
    public override void Dispose() { try { _device?.AllTxOff(); } finally { _device?.Dispose(); _device = null; } }
}

public sealed class LifecycleWorkload(long target) : Workload("lifecycle", target, 1)
{
    public override void Step(long i, CancellationToken ct)
    {
        var d = C.Open();
        try
        {
            var r = RandomRx();
            C.Remember($"open, configure {r.LoHz} Hz, capture, close");
            d.ConfigureRx(r);
            Validate(d.Capture(4096, ct), d.Caps, 4096);
        }
        finally { d.Dispose(); }
        if (!C.Caps.Simulated) Throws<ObjectDisposedException>(() => d.Capture(1024, CancellationToken.None), "A capture on a closed device");
    }
}

public sealed class RxStreamWorkload(long target) : DeviceWorkload("rx-stream", target, 2)
{
    private int _size = 4096;
    private Complex[] _previous = [];

    public override void Step(long i, CancellationToken ct)
    {
        if (i % 10 == 0) { _size = new[] { 1024, 4096, 16384, 65536 }[C.Random.Next(4)]; Count("stream restarts"); }
        if (i == 0 || C.Random.Next(3) == 0)
        {
            var r = RandomRx();
            C.Remember($"configure {r}");
            Device.ConfigureRx(r);
        }
        if (C.Random.Next(20) == 0)
        {
            Throws<OperationCanceledException>(() => Device.Capture(_size, new CancellationToken(true)), "A cancelled capture");
            Count("cancellations");
        }
        if (C.Random.Next(25) == 0)
        {
            Throws<ArgumentException>(() => Device.ConfigureRx(new RxConfig(1e12, 1e6, 1e6, 0, 0)), "An impossible frequency");
            Count("invalid requests rejected");
        }
        if (C.Random.Next(50) == 0) { Thread.Sleep(C.Random.Next(20, 400)); Count("slow consumer pauses"); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        C.Remember($"capture {_size}");
        var f = Device.Capture(_size, ct);
        Max("slowest capture ms", sw.Elapsed.TotalMilliseconds);
        Validate(f, Device.Caps, _size);
        var head = f.Channels[0].Take(64).ToArray();
        Require(!head.SequenceEqual(_previous), "The same samples were delivered twice (stale buffer).");
        _previous = head;
        if (f.Overload) Count("overload frames");
    }
}

/// <summary>Changes one setting at a time and checks what the device reads back.</summary>
public sealed class RetuneWorkload(string setting, long target) : DeviceWorkload("retune-" + setting, target, 1)
{
    private RxConfig _config = new(2_400_000_000, 4_000_000, 4_000_000, 30, 30);

    public override void Step(long i, CancellationToken ct)
    {
        var r = RandomRx();
        _config = setting switch
        {
            "frequency" => _config with { LoHz = r.LoHz },
            "rate" => _config with { SampleRateHz = r.SampleRateHz },
            "bandwidth" => _config with { BandwidthHz = r.BandwidthHz },
            _ => _config with { Gain1Db = r.Gain1Db, Gain2Db = r.Gain2Db },
        };
        C.Remember($"configure {_config}");
        var got = Device.ConfigureRx(_config);
        Require(Math.Abs(got.LoHz - _config.LoHz) <= 10, $"LO reads {got.LoHz}, wanted {_config.LoHz}.");
        Require(Math.Abs(got.SampleRateHz - _config.SampleRateHz) <= 5, $"Rate reads {got.SampleRateHz}, wanted {_config.SampleRateHz}.");
        Require(Math.Abs(got.BandwidthHz - _config.BandwidthHz) <= 2000, $"Bandwidth reads {got.BandwidthHz}, wanted {_config.BandwidthHz}.");
        Require(Math.Abs(got.Gain1Db - _config.Gain1Db) <= 1, $"Gain reads {got.Gain1Db}, wanted {_config.Gain1Db}.");
        if (i % 10 == 0) Validate(Device.Capture(4096, ct), Device.Caps, 4096);
    }
}

public sealed class BufferWorkload(long target) : DeviceWorkload("buffers", target, 1)
{
    public override void Step(long i, CancellationToken ct)
    {
        int n = 1 << C.Random.Next(6, 17);
        C.Remember($"new buffer of {n}");
        Validate(Device.Capture(n, ct), Device.Caps, n);
    }
}

/// <summary>Shared by the transmit workloads: a CW tone and what the receiver sees of it.</summary>
public abstract class TxWorkload(string name, long target, double weight) : DeviceWorkload(name, target, weight)
{
    protected const double Fs = 4_000_000, Centre = 2_450_000_000;
    protected const int N = 4096;
    public override bool NeedsTx => true;
    private bool _set;

    public override void Dispose() { _set = false; base.Dispose(); }     // a new device needs tuning again

    protected void Listen()
    {
        if (_set) return;
        Device.ConfigureRx(new RxConfig((long)Centre, Fs, Fs, 40, 40));
        _set = true;
    }

    protected static TxPlan Tone(double offset, double atten) =>
        new(Centre, Fs, [new TxChannelPlan(0, atten, [new TxTone(offset, 0.5, 0)], null)]);

    /// <summary>Level of the bin nearest the offset and of the strongest bin, dBFS.</summary>
    protected (double At, double PeakHz, double Peak) See(double offset, CancellationToken ct)
    {
        var f = Device.Capture(N, ct);
        Validate(f, Device.Caps, N);
        Require(!f.Overload, "The receiver clipped.");
        var s = Dsp.Compute(f.Channels[0], Fs, 0, WindowKind.FlatTop);
        int at = (int)Math.Round(offset / (Fs / N)) + N / 2;
        double level = 0, peak = 0; int best = 0;
        for (int k = 0; k < N; k++)
        {
            if (Math.Abs(k - at) <= 3) level = Math.Max(level, s.Power[k]);
            if (Math.Abs(k - N / 2) > 8 && s.Power[k] > peak) { peak = s.Power[k]; best = k; }
        }
        return (Db.FromPower(level), s.FrequencyHz[best], Db.FromPower(peak));
    }
}

public sealed class TxCycleWorkload(long target) : TxWorkload("tx-cycles", target, 2)
{
    public override string Note => "Buffer waveforms are started and stopped; only CW is checked at the receiver.";

    public override void Step(long i, CancellationToken ct)
    {
        Listen();
        int kind = (int)(i % 5);
        double atten = Between(30, 38);
        var plan = kind == 0 ? Tone(500_000, atten) : new TxPlan(Centre, Fs, [new TxChannelPlan(0, atten, [], (kind switch
        {
            1 => Waveforms.Tones(Fs, 8192, new TxTone(300_000, 0.25, 0), new TxTone(700_000, 0.25, 0)),
            2 => Waveforms.Pulse(Fs, 1e-3, 1e-4, 0, 500_000, 0.5),
            3 => Waveforms.Am(Fs, 1 << 16, 500_000, 10_000, 0.5, 0.3),
            _ => Waveforms.Digital(Modulation.Bpsk, Fs, 100_000, rollOff: 0.35, amplitude: 0.5, deviationHz: 50_000),
        }).Iq)]);
        C.Remember($"start kind {kind}, {atten:F1} dB, then stop");
        try
        {
            Device.StartTx(plan);
            if (kind == 0 && i % 10 == 0)
            {
                Listen();
                var on = See(500_000, ct).At;
                Device.AllTxOff();
                var off = See(500_000, ct).At;
                Require(on - off > 15, $"Tone {on:F1} dBFS on, {off:F1} dBFS after off.");
                Count("on/off verifications");
            }
        }
        finally { Device.AllTxOff(); }
    }
}

public sealed class TxAttenuationWorkload(long target) : TxWorkload("tx-attenuation", target, 1)
{
    private double? _offset;

    public override void Step(long i, CancellationToken ct)
    {
        Listen();
        double atten = Math.Round(Between(30, 50) * 4) / 4;
        C.Remember($"attenuation {atten}");
        Device.StartTx(Tone(500_000, atten));
        if (i % 10 != 0) return;
        double sum = See(500_000, ct).At + atten;
        _offset ??= sum;
        Max("largest step error dB", Math.Abs(sum - _offset.Value));
        Require(Math.Abs(sum - _offset.Value) < 3, $"Level is {sum - _offset.Value:F1} dB from where the attenuation puts it.");
    }
}

public sealed class WaveformReplaceWorkload(long target) : TxWorkload("tx-replace", target, 1)
{
    public override void Step(long i, CancellationToken ct)
    {
        Listen();
        var (now, old) = i % 2 == 0 ? (500_000.0, -700_000.0) : (-700_000.0, 500_000.0);
        C.Remember($"replace with tone at {now}");
        bool buffer = i % 4 >= 2 && !C.Caps.Simulated;          // the simulator models tones only
        Device.StartTx(buffer
            ? new TxPlan(Centre, Fs, [new TxChannelPlan(0, 40, [], Waveforms.Tones(Fs, 8192, new TxTone(now, 0.5, 0)).Iq)])
            : Tone(now, 40));
        if (i % 10 > 1) return;
        var wanted = See(now, ct);
        var gone = See(old, ct);
        Require(wanted.At - gone.At > 15, $"New tone {wanted.At:F1} dBFS, replaced tone still {gone.At:F1} dBFS.");
    }
}

public sealed class SimultaneousWorkload(long target) : TxWorkload("rx-tx-monitor", target, 2)
{
    private readonly List<double> _levels = [];

    public override void Step(long i, CancellationToken ct)
    {
        Listen();
        if (i == 0) Device.StartTx(Tone(500_000, 40));
        var seen = See(500_000, ct);
        Require(Math.Abs(seen.PeakHz - 500_000) <= 4 * Fs / N, $"Strongest signal moved to {seen.PeakHz:F0} Hz.");
        if (_levels.Count > 20)
        {
            double median = _levels.TakeLast(50).Order().ElementAt(Math.Min(_levels.Count, 50) / 2);
            Max("largest level jump dB", Math.Abs(seen.At - median));
            Require(Math.Abs(seen.At - median) < 3, $"Level jumped from {median:F1} to {seen.At:F1} dBFS.");
        }
        _levels.Add(seen.At);
        if (_levels.Count > 1000) _levels.RemoveAt(0);
    }
}
