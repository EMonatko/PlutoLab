using System.Globalization;
using System.Numerics;
using System.Text;
using PlutoLab.Core;

namespace PlutoLab.Libiio;

/// <summary>
/// Physical Pluto / Pluto+ over libiio. Opening is read-only; attributes are written only by
/// ConfigureRx, StartTx and AllTxOff. Channel count comes from the streaming devices, never from the model.
/// </summary>
public sealed unsafe class LibiioPluto : IPlutoDevice, ITemperatureSensor
{
    public double? TemperatureC
    {
        get
        {
            lock (_gate)
            {
                if (_disposed) return null;
                var channel = Native.iio_device_find_channel(_phy, "temp0", false);
                if (channel == IntPtr.Zero) return null;
                try { return Number(Read(channel, "input")) / 1000; }       // the driver reports millidegrees
                catch (Exception e) when (e is IOException or FormatException) { return null; }
            }
        }
    }

    private const string PhyName = "ad9361-phy", RxName = "cf-ad9361-lpc", TxName = "cf-ad9361-dds-core-lpc";
    private readonly IntPtr _ctx, _phy, _rxDev, _txDev;
    private readonly object _gate = new();
    private IntPtr _rxBuf, _txBuf;
    private int _rxBufLen;
    private RxConfig _rx;
    private long _revision;
    private bool _txTouched, _disposed, _gainModeChanged;
    /// <summary>The kernel keeps filled buffers: after a longer pause they hold old samples.</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMilliseconds(250);
    private long _lastRefill;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
    private readonly string _initialGainMode;
    private readonly string? _initialGainMode2;

    /// <summary>The gain range follows the tuned band, so it is refreshed after every retune.</summary>
    public DeviceCaps Caps { get; private set; }
    public string Uri { get; }

    public LibiioPluto(string uri = "ip:192.168.2.1")
    {
        Uri = uri;
        _ctx = Native.iio_create_context_from_uri(uri);
        if (_ctx == IntPtr.Zero) throw new IOException($"No IIO context at '{uri}'.");
        try
        {
        Native.iio_context_set_timeout(_ctx, 3000);
        _phy = Require(Native.iio_context_find_device(_ctx, PhyName), PhyName);
        _rxDev = Require(Native.iio_context_find_device(_ctx, RxName), RxName);
        _txDev = Require(Native.iio_context_find_device(_ctx, TxName), TxName);

        int rx = Count(_rxDev, false), tx = Count(_txDev, true);
        var lo = Available(Phy("altvoltage0", true), "frequency_available", 325e6, 3.8e9);
        var rate = Available(Phy("voltage0", false), "sampling_frequency_available", 2_083_333, 61.44e6);
        var bw = Available(Phy("voltage0", false), "rf_bandwidth_available", 200e3, 20e6);
        var gain = Available(Phy("voltage0", false), "hardwaregain_available", -1, 71);
        var att = Available(Phy("voltage0", true), "hardwaregain_available", -89.75, 0);
        Caps = new DeviceCaps(Ctx("hw_model"), Ctx("hw_serial"), Ctx("fw_version"), false, rx, tx,
            lo.min, lo.max, rate.min, rate.max, bw.min, bw.max, gain.min, gain.max, -att.min);
        _rx = ReadRx();
        _initialGainMode = Read(Phy("voltage0", false), "gain_control_mode");
        _initialGainMode2 = rx > 1 ? Read(Phy("voltage1", false), "gain_control_mode") : null;
        }
        catch { Native.iio_context_destroy(_ctx); throw; }
    }

    public static string LibraryVersion()
    {
        var tag = stackalloc byte[8];
        Native.iio_library_get_version(out var major, out var minor, (IntPtr)tag);
        return $"{major}.{minor}";
    }

    /// <summary>Current RX settings as read from the device (no writes).</summary>
    public RxConfig ReadRx()
    {
        lock (_gate)
        {
        ThrowIfDisposed();
        var v0 = Phy("voltage0", false);
        double g1 = Number(Read(v0, "hardwaregain"));
        double g2 = Caps.RxCount > 1 ? Number(Read(Phy("voltage1", false), "hardwaregain")) : g1;
        return new RxConfig(Number(Read(Phy("altvoltage0", true), "frequency")),
            Number(Read(v0, "sampling_frequency")), Number(Read(v0, "rf_bandwidth")), g1, g2);
        }
    }

    public RxConfig ConfigureRx(RxConfig r)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            DeviceRules.Validate(Caps with { GainMinDb = double.MinValue, GainMaxDb = double.MaxValue }, r);
            r = r with { SampleRateHz = Math.Round(r.SampleRateHz), BandwidthHz = Math.Round(r.BandwidthHz), LoHz = Math.Round(r.LoHz) };
            var v0 = Phy("voltage0", false);
            _rx = ReadRx();                                   // compare against the device, not a cached value
            DropRxBuffer();                                   // never hand out pre-retune samples
            if (r.SampleRateHz != _rx.SampleRateHz) Write(v0, "sampling_frequency", r.SampleRateHz);
            if (r.BandwidthHz != _rx.BandwidthHz) Write(v0, "rf_bandwidth", r.BandwidthHz);
            // Tune before setting gain: what the device accepts depends on the LO band.
            Write(Phy("altvoltage0", true), "frequency", Math.Round(r.LoHz));
            var gain = Available(v0, "hardwaregain_available", Caps.GainMinDb, Caps.GainMaxDb);
            Caps = Caps with { GainMinDb = gain.min, GainMaxDb = gain.max };
            DeviceRules.Validate(Caps, r);
            Write(v0, "gain_control_mode", "manual");
            _gainModeChanged = true;
            Write(v0, "hardwaregain", r.Gain1Db);
            if (Caps.RxCount > 1)
            {
                var v1 = Phy("voltage1", false);
                Write(v1, "gain_control_mode", "manual");
                Write(v1, "hardwaregain", r.Gain2Db);
            }
            _revision++;
            return _rx = ReadRx();
        }
    }

    public SampleFrame Capture(int samples, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            if (_rxBuf != IntPtr.Zero && System.Diagnostics.Stopwatch.GetElapsedTime(_lastRefill) > StaleAfter) DropRxBuffer();
            var chans = new IntPtr[Caps.RxCount * 2];
            for (int i = 0; i < chans.Length; i++)
            {
                chans[i] = Require(Native.iio_device_find_channel(_rxDev, $"voltage{i}", false), $"RX voltage{i}");
                Native.iio_channel_enable(chans[i]);
            }
            if (_rxBuf == IntPtr.Zero || _rxBufLen != samples)
            {
                DropRxBuffer();
                Native.iio_device_set_kernel_buffers_count(_rxDev, 2);
                _rxBuf = Native.iio_device_create_buffer(_rxDev, (nuint)samples, false);
                if (_rxBuf == IntPtr.Zero) throw new IOException("Cannot create the RX buffer (device busy?).");
                _rxBufLen = samples;
                Refill();                                     // discard: settling after (re)configuration
            }
            Refill();

            var data = new Complex[Caps.RxCount][];
            bool overload = false;
            nint step = Native.iio_buffer_step(_rxBuf);
            byte* end = (byte*)Native.iio_buffer_end(_rxBuf);
            for (int c = 0; c < data.Length; c++)
            {
                byte* pi = (byte*)Native.iio_buffer_first(_rxBuf, chans[2 * c]);
                byte* pq = (byte*)Native.iio_buffer_first(_rxBuf, chans[2 * c + 1]);
                long available = (end - pi + step - 1) / step;
                if (available < samples) throw new IOException($"Short RX buffer: {available} of {samples}.");
                var d = data[c] = new Complex[samples];
                for (int n = 0; n < samples; n++)
                {
                    int i = SampleFormat.S12(*(short*)(pi + n * step)), q = SampleFormat.S12(*(short*)(pq + n * step));
                    overload |= i is >= 2047 or <= -2048 || q is >= 2047 or <= -2048;
                    d[n] = new Complex(i / 2048.0, q / 2048.0);
                }
            }
            return new SampleFrame(data, _rx, _revision, DateTimeOffset.UtcNow, overload, false);
        }
    }

    public void StartTx(TxPlan plan)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            DeviceRules.Validate(Caps, plan);
            foreach (var ch in plan.Channels)
                if (ch.Iq is null && ch.Tones.Length > 2)
                    throw new InvalidOperationException("The FPGA DDS supports two tones per channel; use an IQ buffer.");
            AllTxOff();
            _txTouched = true;
            var v0 = Phy("voltage0", true);
            // TX and RX share the baseband clock on AD936x, so this also changes the RX rate.
            Write(v0, "sampling_frequency", Math.Round(plan.SampleRateHz));
            Write(Phy("altvoltage1", true), "frequency", Math.Round(plan.LoHz));
            if (plan.Channels.Any(c => c.Iq is not null)) StartBuffer(plan);
            else
                foreach (var ch in plan.Channels)
                    for (int t = 0; t < ch.Tones.Length; t++)
                        SetDds(ch.Channel, t, ch.Tones[t], plan.SampleRateHz);
            Write(Phy("altvoltage1", true), "powerdown", "0");
            // Attenuation last: the path only opens once every source is set.
            foreach (var ch in plan.Channels)
                Write(Phy($"voltage{ch.Channel}", true), "hardwaregain", -Math.Round(ch.AttenDb * 4) / 4);
            _rx = ReadRx();
            DropRxBuffer();
        }
    }

    private void SetDds(int tx, int tone, TxTone t, double fs)
    {
        // Positive offset: I leads Q by 90 degrees.
        double f = Math.Abs(t.OffsetHz);
        double iPhase = Wrap(t.PhaseDeg + 90), qPhase = Wrap(t.PhaseDeg + (t.OffsetHz >= 0 ? 0 : 180));
        foreach (var (iq, phase) in new[] { ("I", iPhase), ("Q", qPhase) })
        {
            var ch = Dds(tx, iq, tone);
            Write(ch, "frequency", Math.Round(f));
            Write(ch, "phase", Math.Round(phase * 1000));
            Write(ch, "scale", t.Amplitude);
        }
    }

    private void StartBuffer(TxPlan plan)
    {
        var used = plan.Channels.Where(c => c.Iq is not null).OrderBy(c => c.Channel).ToArray();
        if (used.Length != plan.Channels.Length) throw new InvalidOperationException("Cannot mix DDS tones and IQ buffers.");
        int len = used[0].Iq!.Length;
        if (used.Any(c => c.Iq!.Length != len)) throw new InvalidOperationException("IQ buffers must have equal length.");
        var chans = new List<(IntPtr i, IntPtr q, Complex[] iq)>();
        for (int c = 0; c < Caps.TxCount * 2; c++)
            Native.iio_channel_disable(Native.iio_device_find_channel(_txDev, $"voltage{c}", true));
        foreach (var ch in used)
        {
            var i = Require(Native.iio_device_find_channel(_txDev, $"voltage{ch.Channel * 2}", true), "TX I");
            var q = Require(Native.iio_device_find_channel(_txDev, $"voltage{ch.Channel * 2 + 1}", true), "TX Q");
            Native.iio_channel_enable(i);
            Native.iio_channel_enable(q);
            chans.Add((i, q, ch.Iq!));
        }
        _txBuf = Native.iio_device_create_buffer(_txDev, (nuint)len, true);
        if (_txBuf == IntPtr.Zero) throw new IOException("Cannot create the cyclic TX buffer.");
        nint step = Native.iio_buffer_step(_txBuf);
        foreach (var (i, q, iq) in chans)
        {
            byte* pi = (byte*)Native.iio_buffer_first(_txBuf, i), pq = (byte*)Native.iio_buffer_first(_txBuf, q);
            for (int n = 0; n < len; n++)
            {
                *(short*)(pi + n * step) = SampleFormat.ToDac(iq[n].Real);
                *(short*)(pq + n * step) = SampleFormat.ToDac(iq[n].Imaginary);
            }
        }
        var pushed = Native.iio_buffer_push(_txBuf);
        if (pushed < 0) throw new IOException($"TX push failed ({pushed}).");
    }

    /// <summary>Attempts every step even if one fails, then reports the failures.</summary>
    public void AllTxOff()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            DropRxBuffer();                                   // queued samples were taken with the output on
            var errors = new List<Exception>();
            void Try(Action a) { try { a(); } catch (Exception e) { errors.Add(e); } }
            for (int c = 0; c < Caps.TxCount; c++)
            {
                int channel = c;
                Try(() => Write(Phy($"voltage{channel}", true), "hardwaregain", -Caps.TxAttenMaxDb));
            }
            if (_txBuf != IntPtr.Zero) { Native.iio_buffer_destroy(_txBuf); _txBuf = IntPtr.Zero; }
            for (int c = 0; c < Caps.TxCount; c++)
                for (int tone = 0; tone < 2; tone++)
                    foreach (var iq in new[] { "I", "Q" })
                    {
                        var (ch, t, part) = (c, tone, iq);
                        Try(() => Write(Dds(ch, part, t), "scale", 0.0));
                    }
            Try(() => Write(Phy("altvoltage1", true), "powerdown", "1"));
            _txTouched = true;
            if (errors.Count > 0) throw new AggregateException("TX off was not confirmed.", errors);
        }
    }

    private IntPtr Dds(int tx, string iq, int tone) => Require(
        Native.iio_device_find_channel(_txDev, $"altvoltage{tx * 4 + (iq == "I" ? 0 : 2) + tone}", true), "DDS channel");

    private static double Wrap(double deg) => ((deg % 360) + 360) % 360;
    private static IntPtr Require(IntPtr p, string what) => p != IntPtr.Zero ? p : throw new IOException($"Missing IIO object: {what}.");
    private IntPtr Phy(string channel, bool output) => Require(Native.iio_device_find_channel(_phy, channel, output), channel);

    private static int Count(IntPtr dev, bool output)
    {
        int n = 0;
        while (n < 4 && Native.iio_device_find_channel(dev, $"voltage{2 * n}", output) != IntPtr.Zero
                     && Native.iio_device_find_channel(dev, $"voltage{2 * n + 1}", output) != IntPtr.Zero) n++;
        return n;
    }

    private string Ctx(string name)
    {
        var p = Native.iio_context_get_attr_value(_ctx, name);
        return p == IntPtr.Zero ? "unknown" : System.Runtime.InteropServices.Marshal.PtrToStringUTF8(p)!;
    }

    private static string Read(IntPtr ch, string attr)
    {
        Span<byte> buf = stackalloc byte[512];
        nint n = Native.iio_channel_attr_read(ch, attr, buf, (nuint)buf.Length);
        if (n < 0) throw new IOException($"Read '{attr}' failed ({n}).");
        return Encoding.UTF8.GetString(buf[..(int)n]).TrimEnd('\0', '\n', ' ');
    }

    private static double Number(string s) => double.Parse(s.Split(' ')[0], CultureInfo.InvariantCulture);

    private static (double min, double max) Available(IntPtr ch, string attr, double min, double max)
    {
        try
        {
            var parts = Read(ch, attr).Trim('[', ']').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 3 ? (Number(parts[0]), Number(parts[2])) : (min, max);
        }
        catch (IOException) { return (min, max); }
    }

    private static void Write(IntPtr ch, string attr, double v) => Write(ch, attr, v.ToString("0.######", CultureInfo.InvariantCulture));
    private static void Write(IntPtr ch, string attr, string v)
    {
        nint r = Native.iio_channel_attr_write(ch, attr, v);
        if (r < 0) throw new IOException($"Write {attr}={v} failed ({r}).");
    }

    private void Refill()
    {
        nint r = Native.iio_buffer_refill(_rxBuf);
        if (r < 0) { DropRxBuffer(); throw new IOException($"RX refill failed ({r})."); }
        _lastRefill = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void DropRxBuffer()
    {
        if (_rxBuf != IntPtr.Zero) Native.iio_buffer_destroy(_rxBuf);
        _rxBuf = IntPtr.Zero;
    }

    public void Dispose()
    {
        lock (_gate)                                          // never free the context under another call
        {
            if (_disposed) return;
            if (_txTouched) { try { AllTxOff(); } catch { /* context is going away; state is unknown */ } }
            DropRxBuffer();
            if (_gainModeChanged)
            {
                try { Write(Phy("voltage0", false), "gain_control_mode", _initialGainMode); } catch (IOException) { }
                if (_initialGainMode2 is not null)
                    try { Write(Phy("voltage1", false), "gain_control_mode", _initialGainMode2); } catch (IOException) { }
            }
            _disposed = true;
            Native.iio_context_destroy(_ctx);
        }
    }
}

public static class SampleFormat
{
    /// <summary>le:S12/16&gt;&gt;0 — the low 12 bits are the signed sample.</summary>
    public static int S12(short raw) => (short)(raw << 4) >> 4;
    /// <summary>le:S16/16 with the 12-bit DAC using the upper bits.</summary>
    public static short ToDac(double v) => (short)((int)Math.Round(Math.Clamp(v, -1, 1) * 2047) << 4);
}
