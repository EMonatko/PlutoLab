namespace PlutoLab.Core.Diagnostics;

/// <summary>
/// The device as the workloads see it. In receive-only mode no transmit call can reach the hardware.
/// Captures are counted for the throughput figures.
/// </summary>
public sealed class GuardedDevice(IPlutoDevice inner, bool allowTx, bool ownsInner, Counters counters) : IPlutoDevice, ITemperatureSensor
{
    public DeviceCaps Caps => inner.Caps;
    public double? TemperatureC => (inner as ITemperatureSensor)?.TemperatureC;
    public RxConfig ConfigureRx(RxConfig r) => inner.ConfigureRx(r);

    public SampleFrame Capture(int samples, CancellationToken ct = default)
    {
        var frame = inner.Capture(samples, ct);
        Interlocked.Increment(ref counters.Captures);
        Interlocked.Add(ref counters.Samples, (long)samples * frame.Channels.Length);
        return frame;
    }

    public void StartTx(TxPlan plan)
    {
        if (!allowTx) throw new InvalidOperationException("This run is receive only.");
        inner.StartTx(plan);
    }

    public void AllTxOff() { if (allowTx) inner.AllTxOff(); }
    public void Dispose() { if (ownsInner) inner.Dispose(); }
}

public sealed class Counters { public long Captures, Samples; }
