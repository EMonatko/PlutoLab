using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PlutoLab.Tests;

public class InstrumentTests
{
    private static (Instrument, SimulatedPluto) Make()
    {
        var sim = new SimulatedPluto(new SimOptions { LoopbackLossDb = 20 });
        return (new Instrument(sim, false), sim);
    }

    private static string Ask(ScpiSession s, string m) => Encoding.ASCII.GetString(s.Execute(m)!);

    [Fact]
    public void ScpiFormsChainingAndErrors()
    {
        var (i, _) = Make();
        var s = new ScpiSession(i, ScpiPersonality.Analyzer);
        Assert.Null(s.Execute("SENSe:FREQuency:CENTer 2.4005GHz;SPAN 2 MHz"));
        Assert.Equal("2400500000;2000000", Ask(s, "freq:cent?;span?"));
        Assert.Equal("1", Ask(s, "*OPC?"));
        s.Execute("FREQ:CENT 99GHZ"); s.Execute("BOGUS"); s.Execute("FREQ:SPAN 5 DBM"); s.Execute("FREQ:CENT");
        Assert.StartsWith("-222", Ask(s, "SYST:ERR?"));
        Assert.StartsWith("-113", Ask(s, "SYST:ERR?"));
        Assert.StartsWith("-131", Ask(s, "SYST:ERR?"));
        Assert.StartsWith("-109", Ask(s, "SYST:ERR?"));
        Assert.Equal("0,\"No error\"", Ask(s, "SYST:ERR?"));
        Assert.Equal("2400500000", Ask(s, "FREQ:CENT?"));
    }

    [Fact]
    public void AnalyzerPeakAndBinaryTrace()
    {
        var (i, _) = Make();
        var s = new ScpiSession(i, ScpiPersonality.Analyzer);
        s.Execute("FREQ:CENT 2.401GHZ;SPAN 4MHZ;:INIT");
        s.Execute("CALC:MARK1:MAX");
        Assert.Equal(2_400_500_000, double.Parse(Ask(s, "CALC:MARK1:X?"), System.Globalization.CultureInfo.InvariantCulture), 3000.0);
        Assert.Equal(-12, double.Parse(Ask(s, "CALC:MARK1:Y?"), System.Globalization.CultureInfo.InvariantCulture), 1.6);
        var ascii = Ask(s, "TRAC:DATA? TRACE1").Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        s.Execute("FORM REAL,32;:FORM:BORD SWAP");
        var block = s.Execute("TRAC1:DATA?")!;
        int digits = block[1] - '0';
        Assert.Equal((byte)'#', block[0]);
        Assert.Equal(ascii.Length * 4, int.Parse(Encoding.ASCII.GetString(block, 2, digits)));
        Assert.Equal(ascii[10], BitConverter.ToSingle(block, 2 + digits + 40), 3);
        Assert.Equal(0, s.ErrorCount);
    }

    [Fact]
    public void GeneratorLoopbackAndOffByAllOff()
    {
        var (i, sim) = Make();
        var sg = new ScpiSession(i, ScpiPersonality.Generator);
        sg.Execute("PLUT:SOUR1:OFFS 250kHz;ATT 10;:PLUT:TX:LO 2.402GHZ;:OUTP1 ON");
        Assert.Equal("1", Ask(sg, "OUTP1?"));
        i.SetAnalyzer(s => s with { CenterHz = 2_402_000_000, SpanHz = 2_000_000 });
        var t = i.Acquire().Traces[0]!;
        // -6 dBFS generator, 10 dB attenuation, 20 dB simulated loss.
        Assert.Equal(-36, t.LevelDb(Markers.Nearest(t, 2_402_250_000)), 1.6);
        sg.Execute("OUTP:ALL:OFF");
        Assert.Equal("0", Ask(sg, "OUTP1?"));
        Assert.Null(sim.ActiveTx);
        Assert.Equal(0, sg.ErrorCount);
    }

    [Fact]
    public void SharedLoConflictAndRejectedChangeKeepState()
    {
        var (i, sim) = Make();
        var sg = new ScpiSession(i, ScpiPersonality.Generator);
        sg.Execute("OUTP1 ON;:OUTP2 ON");
        sg.Execute("SOUR2:FREQ 2.45GHZ");
        Assert.StartsWith("-221", Ask(sg, "SYST:ERR?"));
        Assert.Equal(2_400_000_000, i.TxLoHz);
        sg.Execute("PLUT:SOUR1:OFFS 30MHZ");
        Assert.NotNull(Ask(sg, "SYST:ERR?"));
        Assert.Equal(500_000, i.Channels[0].OffsetHz);
        Assert.Equal(2, sim.ActiveTx!.Channels.Length);
        sg.Execute("SOUR1:POW -10DBM");
        Assert.Contains("no calibration", Ask(sg, "SYST:ERR?"));
    }

    [Fact]
    public void ResetAndRestartNeverEnableOutput()
    {
        var (i, sim) = Make();
        i.SetOutput(0, true);
        i.Reset();
        Assert.All(i.Outputs, o => Assert.Equal(OutputState.Off, o));
        Assert.Null(sim.ActiveTx);
        Assert.All(Make().Item1.Outputs, o => Assert.Equal(OutputState.Off, o));
    }

    private sealed class FailingTx(bool offAlsoFails) : IPlutoDevice
    {
        private readonly SimulatedPluto _s = new();
        public DeviceCaps Caps => _s.Caps with { Simulated = false };
        public RxConfig ConfigureRx(RxConfig r) => _s.ConfigureRx(r);
        public SampleFrame Capture(int n, CancellationToken ct = default) => _s.Capture(n, ct);
        public void StartTx(TxPlan p) => throw new IOException("boom");
        public void AllTxOff() { if (offAlsoFails) throw new IOException("lost"); }
        public void Dispose() { }
    }

    [Fact]
    public void HardwareTxIsGatedAndFailuresAreHonest()
    {
        Assert.Throws<InvalidOperationException>(() => new Instrument(new FailingTx(false), false).SetOutput(0, true));
        var ok = new Instrument(new FailingTx(false), true);
        Assert.Throws<IOException>(() => ok.SetOutput(0, true));
        Assert.Equal(OutputState.Off, ok.Outputs[0]);
        var lost = new Instrument(new FailingTx(true), true);
        Assert.Throws<IOException>(() => lost.SetOutput(0, true));
        Assert.Equal(OutputState.Unknown, lost.Outputs[0]);
        Assert.Throws<InvalidOperationException>(() => lost.SetOutput(0, true));
        Assert.Throws<IOException>(lost.AllOff);
    }

    [Fact]
    public async Task SweepListStepsThenTurnsOffAndCancels()
    {
        var (i, sim) = Make();
        var seen = new List<double>();
        var points = Instrument.Ramp(2_410_000_000, 2_400_000_000, 3, 30, 10);
        await i.StartSweepList(0, points, 1, (_, _) => { seen.Add(sim.ActiveTx!.LoHz + 500_000); return Task.CompletedTask; });
        Assert.Equal([2_410_000_000, 2_405_000_000, 2_400_000_000], seen);
        Assert.Null(sim.ActiveTx);
        var run = i.StartSweepList(0, points, 1, (_, ct) => Task.Delay(Timeout.Infinite, ct));
        while (sim.ActiveTx is null) await Task.Delay(5);
        i.AllOff();
        await run;
        Assert.Null(sim.ActiveTx);
        Assert.Equal("cancelled", i.SweepState.Error);
        Assert.Throws<ArgumentException>(() => Instrument.Ramp(0, 1, 1, 0, 1));
    }

    [Fact]
    public async Task TcpAndPipeServeTheSameInstrument()
    {
        var (i, _) = Make();
        using var stop = new CancellationTokenSource();
        var port = new TaskCompletionSource<int>();
        var tcp = Ipc.ServeScpiAsync(i, ScpiPersonality.Analyzer, new IPEndPoint(IPAddress.Loopback, 0), stop.Token, port.SetResult);
        var name = "plutolab-test-" + Guid.NewGuid().ToString("N")[..8];
        var pipe = Ipc.ServeAsync(i, stop.Token, name);

        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, await port.Task);
        var stream = c.GetStream();
        await stream.WriteAsync("FREQ:CE"u8.ToArray());                // fragmented on purpose
        await Task.Delay(20);
        await stream.WriteAsync("NT 2.4GHZ\nFREQ:CENT?\n"u8.ToArray());
        var reader = new StreamReader(stream);
        Assert.Equal("2400000000", await reader.ReadLineAsync());

        await using var a = new InstrumentClient(name);
        await using var b = new InstrumentClient(name);
        await a.SendAsync("SA FREQ:SPAN 2MHZ;:INIT");
        var snap = await b.SnapshotAsync();
        Assert.Equal(2_000_000, snap.Analyzer.SpanHz);
        Assert.Equal(2, snap.LevelsDb!.Length);
        Assert.NotEmpty((await a.SendAsync("SG FREQ:CENT 1GHZ")).Errors);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tcp, pipe));
    }
}
