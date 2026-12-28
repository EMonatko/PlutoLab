using System.Diagnostics;
using PlutoLab.Libiio;

namespace PlutoLab.Tests;

/// <summary>Skipped unless PLUTOLAB_HW_URI names a device. Receive only: nothing here transmits.</summary>
public sealed class HardwareFactAttribute : FactAttribute
{
    public static string? Uri => Environment.GetEnvironmentVariable("PLUTOLAB_HW_URI");
    public HardwareFactAttribute() { if (string.IsNullOrEmpty(Uri)) Skip = "No hardware: set PLUTOLAB_HW_URI."; }
}

[Collection("hardware")]
public class HardwareReliabilityTests
{
    private static readonly RxConfig Config = new(2_450_000_000, 4_000_000, 4_000_000, 20, 20);

    /// <summary>Changes the gain behind the driver's back, so an old sample can be told from a new one.</summary>
    private static void ExternalGain(double db)
    {
        using var p = Process.Start("iio_attr", ["-u", HardwareFactAttribute.Uri!, "-c", "-i", "ad9361-phy", "voltage0", "hardwaregain", $"{db}"])!;
        p.WaitForExit(10_000);
        Assert.Equal(0, p.ExitCode);
    }

    private static double LevelDb(LibiioPluto d)
    {
        var x = d.Capture(1 << 14).Channels[0];
        var mean = x.Aggregate(System.Numerics.Complex.Zero, (a, b) => a + b) / x.Length;
        return Db.FromPower(x.Average(z => { var v = z - mean; return v.Real * v.Real + v.Imaginary * v.Imaginary; }));
    }

    private static void WithDevice(Action<LibiioPluto> test)
    {
        using var d = new LibiioPluto(HardwareFactAttribute.Uri!);
        var before = d.ReadRx();
        try { test(d); }
        finally { d.ConfigureRx(before); }
    }

    [HardwareFact]
    public void BUG005_SamplesAfterAPauseAreNotFromBeforeIt() => WithDevice(d =>
    {
        d.ConfigureRx(Config);
        double low = LevelDb(d);
        ExternalGain(60);
        Thread.Sleep(1500);
        double after = LevelDb(d);
        Assert.True(after > low + 8, $"Level {low:F1} dBFS at 20 dB, {after:F1} dBFS 1.5 s after raising the gain to 60 dB.");
    });

    [HardwareFact]
    public void BUG005_SamplesAfterTxOffAreNotFromBeforeIt() => WithDevice(d =>
    {
        d.ConfigureRx(Config);
        double low = LevelDb(d);
        ExternalGain(60);
        d.AllTxOff();                                   // only switches the transmitter off
        double after = LevelDb(d);
        Assert.True(after > low + 8, $"Level {low:F1} dBFS before, {after:F1} dBFS directly after TX off.");
    });

    [HardwareFact]
    public void BUG002_UseAfterDisposeIsAnExceptionNotACrash()
    {
        var d = new LibiioPluto(HardwareFactAttribute.Uri!);
        d.Dispose();
        Assert.Throws<ObjectDisposedException>(() => d.ReadRx());
        Assert.Throws<ObjectDisposedException>(() => d.Capture(1024));
        Assert.Throws<ObjectDisposedException>(() => d.ConfigureRx(Config));
        Assert.Throws<ObjectDisposedException>(() => d.AllTxOff());
    }
}
