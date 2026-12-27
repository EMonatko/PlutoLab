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
    public async Task ScpiLocalAndRemoteShareOneSession()
    {
        using var hardware = new HardwareSession();
        hardware.Connect("sim");
        using var stop = new CancellationTokenSource();
        var scpiPort = new TaskCompletionSource<int>();
        var remotePort = new TaskCompletionSource<int>();
        var name = "plutolab-test-" + Guid.NewGuid().ToString("N")[..8];
        var servers = new[]
        {
            Ipc.ServeScpiAsync(hardware, ScpiPersonality.Analyzer, new IPEndPoint(IPAddress.Loopback, 0), stop.Token, scpiPort.SetResult),
            Ipc.ServeTcpAsync(hardware, new IPEndPoint(IPAddress.Loopback, 0), "correct-horse", stop.Token, remotePort.SetResult),
            Ipc.ServeAsync(hardware, stop.Token, name),
        };

        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, await scpiPort.Task);
        var stream = c.GetStream();
        await stream.WriteAsync("FREQ:CE"u8.ToArray());                // fragmented on purpose
        await Task.Delay(20);
        await stream.WriteAsync("NT 2.4GHZ\nFREQ:CENT?\n"u8.ToArray());
        Assert.Equal("2400000000", await new StreamReader(stream).ReadLineAsync());

        await using var local = new LocalInstrumentClient(name);
        await using var remote = new RemoteInstrumentClient("127.0.0.1", await remotePort.Task, "correct-horse");
        await local.SendAsync("SA FREQ:SPAN 2MHZ;:INIT");
        var snap = await remote.SnapshotAsync();
        Assert.Equal(2_000_000, snap!.Analyzer.SpanHz);
        Assert.Equal(2, snap.LevelsDb!.Length);
        await remote.SendAsync("SG OUTP1 ON");
        Assert.Equal(OutputState.On, (await local.SnapshotAsync())!.Outputs[0]);
        await local.SendAsync("OFF");
        Assert.Equal(OutputState.Off, (await remote.SnapshotAsync())!.Outputs[0]);

        await using var intruder = new RemoteInstrumentClient("127.0.0.1", await remotePort.Task, "wrong-token");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => intruder.SendAsync("SG OUTP1 ON"));
        await using var anonymous = new RemoteInstrumentClient("127.0.0.1", await remotePort.Task, null);
        Assert.NotEmpty((await anonymous.SendAsync("SG OUTP1 ON")).Errors);
        Assert.Equal(OutputState.Off, hardware.Current.Outputs[0]);

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(servers));
    }

    [Fact]
    public async Task SessionSwitchDisarmsAndSimulatedClientNeverOpensHardware()
    {
        var opened = 0;
        using var hardware = new HardwareSession(_ => { opened++; throw new IOException("no device"); });
        Assert.Throws<InvalidOperationException>(() => hardware.Current);
        hardware.Connect("sim").SetOutput(0, true);
        Assert.Throws<IOException>(() => hardware.Connect("ip:10.0.0.1"));     // old session survives
        Assert.Equal(OutputState.On, hardware.Current.Outputs[0]);
        Assert.Equal(OutputState.Off, hardware.Connect("sim").Outputs[0]);
        Assert.Throws<ArgumentException>(() => hardware.Connect("ftp:x"));
        await using var sim = new SimulatedInstrumentClient();
        Assert.NotEmpty((await sim.SendAsync("CONNECT ip:192.168.2.1")).Errors);
        Assert.True((await sim.SnapshotAsync())!.Caps.Simulated);
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task NetworkListenerRefusesMissingToken()
        => await Assert.ThrowsAsync<ArgumentException>(() => Ipc.ServeTcpAsync(new HardwareSession(), new IPEndPoint(IPAddress.Any, 0), null, default));
}
