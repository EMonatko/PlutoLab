using PlutoLab.Libiio;

namespace PlutoLab.Tests;

public class GeneratorTests
{
    [Fact]
    public void TwoToneLevelsAndSpacing()
    {
        var w = Waveforms.Tones(1.024e6, 1024, new TxTone(-50_000, 0.5, 0), new TxTone(100_000, 0.05, 0));
        var s = Dsp.Compute(w.Iq, w.SampleRateHz, 0, WindowKind.Rectangular);
        Assert.Equal(-6.02, s.LevelDb(Markers.Nearest(s, -50_000)), 2);
        Assert.Equal(-26.02, s.LevelDb(Markers.Nearest(s, 100_000)), 2);
        Assert.Throws<ArgumentException>(() => Waveforms.Tones(1e6, 1024, new TxTone(490_000, 0.5, 0)));
    }

    [Fact]
    public void AnalogAndPulseShapes()
    {
        var am = Waveforms.Am(1e6, 1000, 0, 1000, 0.5, 0.4);
        Assert.Equal(0.6, am.Iq.Max(z => z.Magnitude), 6);
        Assert.Equal(0.2, am.Iq.Min(z => z.Magnitude), 6);
        var fm = Waveforms.Fm(1e6, 1000, 0, 1000, 20_000);
        var inst = fm.Iq.Zip(fm.Iq.Skip(1), (a, b) => (b * Complex.Conjugate(a)).Phase * 1e6 / (2 * Math.PI));
        Assert.Equal(20_000, inst.Max(), 100.0);
        var p = Waveforms.Pulse(1e6, 1e-3, 1e-4, 2e-4);
        Assert.Equal(100, p.Iq.Count(z => z.Magnitude > 0));
        Assert.Equal(0, p.Iq[199].Magnitude);
        Assert.Throws<ArgumentException>(() => Waveforms.Pulse(1e6, 1e-3, 2e-3));
    }

    [Theory]
    [InlineData(Modulation.Bpsk)] [InlineData(Modulation.Qpsk)] [InlineData(Modulation.Psk8)]
    [InlineData(Modulation.Qam16)] [InlineData(Modulation.Qam64)] [InlineData(Modulation.Qam256)]
    public void ConstellationsHaveUnitEnergyAndGrayNeighbours(Modulation m)
    {
        var c = Waveforms.Constellation(m);
        Assert.Equal(1 << Waveforms.BitsPerSymbol(m), c.Distinct().Count());
        Assert.Equal(1, c.Average(z => z.Magnitude * z.Magnitude), 9);
        if (m == Modulation.Bpsk) return;
        double min = c.SelectMany((a, i) => c.Skip(i + 1).Select(b => (a - b).Magnitude)).Min();
        for (int i = 0; i < c.Length; i++)
            for (int j = i + 1; j < c.Length; j++)
                if ((c[i] - c[j]).Magnitude < min * 1.001)
                    Assert.Equal(1, BitOperations.PopCount((uint)(i ^ j)));
    }

    [Theory]
    [InlineData(Modulation.Qpsk)] [InlineData(Modulation.Gfsk)] [InlineData(Modulation.Fsk)]
    public void DigitalIsRepeatableAndBandLimited(Modulation m)
    {
        var a = Waveforms.Digital(m, 1e6, 125_000, 256);
        Assert.Equal(256 * 8, a.Iq.Length);
        Assert.Equal(a.Iq, Waveforms.Digital(m, 1e6, 125_000, 256).Iq);
        var s = Dsp.Compute(a.Iq[..2048], 1e6, 0, WindowKind.Hann);
        Assert.True(Measure.OccupiedBandwidth(s).WidthHz < 300_000);
    }

    [Fact]
    public void ArbitraryImportChecksScaleAndFormat()
    {
        var rows = string.Join('\n', Enumerable.Repeat("2,0", 16));
        Assert.Throws<InvalidDataException>(() => Waveforms.ImportCsv(new StringReader(rows), 1e6));
        Assert.Equal(1, Waveforms.ImportCsv(new StringReader(rows), 1e6, allowScale: true).PeakAmplitude, 9);
        Assert.Throws<InvalidDataException>(() => Waveforms.ImportCsv(new StringReader("x,y"), 1e6));
        Assert.Throws<InvalidDataException>(() => Waveforms.ImportBinary(new MemoryStream(new byte[13]), 1e6));
    }

    [Fact]
    public void RawSampleFormat()
    {
        Assert.Equal(-1, SampleFormat.S12(0x0FFF));
        Assert.Equal(2047, SampleFormat.S12(0x07FF));
        Assert.Equal(-2048, SampleFormat.S12(0x0800));
        Assert.Equal(2047 << 4, SampleFormat.ToDac(1.5));
    }

    [Fact]
    public void CaptureRoundTripAndCorruption()
    {
        var h = new CaptureHeader(1, 2, 4, 1e6, 2.4e9, "test", true, "none");
        var rec = new CaptureFile.Record(DateTimeOffset.UnixEpoch.AddSeconds(5), true, false,
            [[1, 0.5, -0.25, new Complex(0, 1)], [0, 0, 0, 0]]);
        var ms = new MemoryStream();
        CaptureFile.Write(ms, h, [rec]);
        ms.Position = 0;
        var (back, records) = CaptureFile.Read(ms);
        Assert.Equal(h, back);
        Assert.True(records[0].Gap);
        Assert.Equal(rec.Channels[0], records[0].Channels[0]);
        Assert.Throws<InvalidDataException>(() => CaptureFile.Read(new MemoryStream(ms.ToArray()[..^3])));
        Assert.Throws<InvalidDataException>(() => CaptureFile.Read(new MemoryStream([1, 2, 3])));
    }

    [Fact]
    public void CalibrationOnlyInsideItsDomain()
    {
        var caps = new SimulatedPluto().Caps;
        var session = new CalibrationSession();
        Assert.Throws<InvalidOperationException>(() => session.AddRx(1e9, -30, -20));
        session.ProtectionVerified = true;
        session.AddRx(1e9, -30, -20); session.AddRx(2e9, -30, -18);
        var path = session.Build("RX1", 40, 0.3);
        var now = DateTimeOffset.UtcNow;
        var p = new CalProfile(1, "SIM", "sim", "test", now, now.AddDays(1), "port", true, [path]);
        p = CalProfile.Load(p.ToJson());
        Assert.Equal(-11, p.Lookup(caps, "RX1", 1.5e9, 40, now).Db!.Value, 6);
        Assert.Null(p.Lookup(caps, "RX1", 3e9, 40, now).Db);
        Assert.Null(p.Lookup(caps, "RX1", 1.5e9, 20, now).Db);
        Assert.Null(p.Lookup(caps with { Serial = "other" }, "RX1", 1.5e9, 40, now).Db);
        Assert.Null(p.Lookup(caps with { Simulated = false }, "RX1", 1.5e9, 40, now).Db);
        Assert.Null(p.Lookup(caps, "RX1", 1.5e9, 40, now.AddDays(2)).Db);
        var tx = p with { Paths = [new CalPath("TX1", 0, 0.5, [new(1e9, 5)])] };
        Assert.Equal(25, tx.TxAttenuationFor(caps, "TX1", 1e9, -20, now).AttenDb!.Value, 6);
        Assert.Null(tx.TxAttenuationFor(caps, "TX1", 1e9, 10, now).AttenDb);
    }

    [Fact]
    public void IqCorrectionRemovesImageAndDc()
    {
        Complex[] Tone(int n, double c) => Enumerable.Range(0, n).Select(i => Complex.FromPolarCoordinates(0.5, 2 * Math.PI * c * i / n)).ToArray();
        Complex[] Impair(Complex[] s) => s.Select(z => z + new Complex(0.05, -0.02) * Complex.Conjugate(z) + new Complex(0.01, 0.02)).ToArray();
        var fix = IqCorrection.Estimate(Impair(Tone(4096, 300)));
        var held = Dsp.Compute(fix.Apply(Impair(Tone(4096, 700))), 4096, 0, WindowKind.Hann);   // held-out frequency
        Assert.True(Measure.Irr(held, 0, 700, 3).Db > 60);
        Assert.True(Measure.Crr(held, 0, 700, 3).Db > 60);
    }
}
