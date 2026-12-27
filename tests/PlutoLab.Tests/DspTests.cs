namespace PlutoLab.Tests;

public class DspTests
{
    private static Complex[] Tone(double cycles, int n, double a) =>
        Enumerable.Range(0, n).Select(i => Complex.FromPolarCoordinates(a, 2 * Math.PI * cycles * i / n)).ToArray();

    [Theory]
    [InlineData(WindowKind.Rectangular)] [InlineData(WindowKind.Hann)]
    [InlineData(WindowKind.BlackmanHarris)] [InlineData(WindowKind.FlatTop)]
    public void CoherentToneReadsItsAmplitude(WindowKind w)
    {
        var s = Dsp.Compute(Tone(-100, 1024, 0.5), 1024, 0, w);
        int k = Markers.Peak(s);
        Assert.Equal(-100, s.FrequencyHz[k], 6);
        Assert.Equal(20 * Math.Log10(0.5), s.LevelDb(k), 2);
    }

    [Fact]
    public void FlatTopHoldsOffBinAmplitude()
        => Assert.InRange(Dsp.Compute(Tone(100.5, 1024, 1), 1024, 0, WindowKind.FlatTop).Power.Max(), Db.ToPower(-0.05), Db.ToPower(0.05));

    [Fact]
    public void IntegratedPowerMatchesToneAndNoise()
    {
        var s = Dsp.Compute(Tone(10.5, 4096, 0.25), 4096, 0, WindowKind.Hann);
        Assert.Equal(20 * Math.Log10(0.25), Measure.ChannelPower(s, -90, 110).PowerDb, 2);
        var n = Waveforms.Noise(1e6, 16384, 0.1);
        var sn = Dsp.Compute(n.Iq, 1e6, 0, WindowKind.Hann);
        Assert.Equal(-20, Measure.ChannelPower(sn, sn.FrequencyHz[0], sn.FrequencyHz[^1]).PowerDb, 1);
    }

    [Fact]
    public void ZeroInputAndRbwSelection()
    {
        Assert.All(Dsp.Compute(new Complex[64], 1e6, 0, WindowKind.Hann).Power, p => Assert.Equal(0, p));
        int n = Dsp.FftSizeForRbw(1000, 1e6, WindowKind.Hann);
        Assert.True(Dsp.Compute(new Complex[n], 1e6, 0, WindowKind.Hann).EnbwHz <= 1000);
        Assert.Throws<ArgumentOutOfRangeException>(() => Dsp.FftSizeForRbw(0, 1e6, WindowKind.Hann));
    }

    private static SimulatedPluto Sim(params SimTone[] tones)
    {
        var o = new SimOptions { NoiseRms = 1e-5 };
        o.Tones.Clear();
        o.Tones.AddRange(tones);
        return new SimulatedPluto(o);
    }

    [Fact]
    public void SweepHasNoHolesDuplicatesOrDcArtifact()
    {
        var sim = Sim(new SimTone(2_401_750_000, 0.3));           // exactly on a slice boundary
        sim.Options.DcArtifact = true;
        var plan = Sweep.Plan(2_400_000_000, 2_410_000_000, 5e6, sim.Caps);
        var cfg = new RxConfig(plan[0].LoHz, 5e6, 5e6, 30, 30);
        var r = Sweep.Run(sim, plan, cfg, 1024, WindowKind.Hann, 0);
        var f = r.Spectrum.FrequencyHz;
        Assert.All(f.Zip(f.Skip(1)), z => Assert.Equal(5e6 / 1024, z.Second - z.First, 3));
        Assert.DoesNotContain(r.Spectrum.Power, double.IsNaN);
        var peaks = Markers.Peaks(r.Spectrum, 20).Where(i => r.Spectrum.LevelDb(i) > -30).ToList();
        Assert.Single(peaks);
        Assert.Equal(2_401_750_000, f[peaks[0]], 5000.0);
    }

    [Fact]
    public void FailedSegmentBecomesAGap()
    {
        var sim = Sim();
        sim.Options.FailNextCaptures = 1;
        var plan = Sweep.Plan(2_400_000_000, 2_405_000_000, 5e6, sim.Caps);
        var r = Sweep.Run(sim, plan, new RxConfig(plan[0].LoHz, 5e6, 5e6, 30, 30), 256, WindowKind.Hann, 0);
        Assert.Equal(1, r.Failed);
        Assert.Contains(r.Spectrum.Power, double.IsNaN);
        Assert.Contains(r.Spectrum.Power, p => !double.IsNaN(p));
    }

    [Fact]
    public void TraceModesAndDetectors()
    {
        Spectrum S(params double[] p) => new(Enumerable.Range(0, p.Length).Select(i => (double)i).ToArray(), p, 1);
        var t = new Trace();
        t.SetMode(TraceMode.MaxHold); t.Add(S(1, 5)); t.Add(S(3, 2));
        Assert.Equal([3, 5], t.Current!.Power);
        t.SetMode(TraceMode.Average); t.Add(S(1, 5)); t.Add(S(3, 1));
        Assert.Equal([2, 3], t.Current!.Power);
        t.Add(S(7, 7, 7));                                          // axis change restarts
        Assert.Equal(1, t.Count);
        var x = S(1, 9, 2, 4);
        Assert.Equal([9, 4], Trace.Detect(x, 2, Detector.Peak).Power);
        Assert.Equal([1, 2], Trace.Detect(x, 2, Detector.NegativePeak).Power);
        Assert.Equal([5, 3], Trace.Detect(x, 2, Detector.Rms).Power);
        Assert.Contains("1,,0", Trace.ToCsv(S(1, double.NaN), new Dictionary<string, string>()));
    }

    [Fact]
    public void RejectionSignsFollowTheWantedSideband()
    {
        const int n = 4096;
        var x = Tone(400, n, 0.5);
        foreach (var (cycles, a) in new[] { (0.0, 0.005), (-400.0, 0.0005) })
            x = x.Zip(Tone(cycles, n, a), (p, q) => p + q).ToArray();
        var s = Dsp.Compute(x, n, 0, WindowKind.Hann);
        Assert.Equal(40, Measure.Crr(s, 0, 400, 3).Db, 1);
        Assert.Equal(60, Measure.Irr(s, 0, 400, 3).Db, 1);
        Assert.False(Measure.Irr(s, 0, 1, 3).Valid);                // overlapping products
        Assert.False(Measure.Crr(s, 0, 5000, 3).Valid);             // not covered
        var wrong = Measure.Irr(s, 0, -400, 3);
        Assert.Equal(-60, wrong.Db, 1);
    }

    [Fact]
    public void DualChannelGainPhaseAndCoherence()
    {
        var sim = Sim(new SimTone(2_400_100_000, 0.5));
        var f = sim.Capture(4096);
        var r = Measure.Dual(f.Channels[0], f.Channels[1]);
        Assert.True(r.Valid);
        Assert.Equal(-6, r.GainDb, 2);
        Assert.Equal(30, r.PhaseDeg, 1);
        var a = Waveforms.Noise(1e6, 4096, 0.2, seed: 1).Iq;
        var b = Waveforms.Noise(1e6, 4096, 0.2, seed: 2).Iq;
        Assert.False(Measure.Dual(a, b).Valid);
        Assert.False(Measure.Dual(new Complex[64], new Complex[64]).Valid);
    }

    [Fact]
    public void LimitLineAtThresholdPasses()
    {
        var s = new Spectrum([0, 1, 2], [0.01, 0.1, 0.01], 1);
        Assert.True(Measure.Limit(s, [new(0, -10), new(2, -10)]).Pass);
        Assert.False(Measure.Limit(s, [new(0, -11), new(2, -11)]).Pass);
    }
}
