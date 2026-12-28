using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PlutoLab.Libiio;

namespace PlutoLab.Tests;

/// <summary>Regressions for defects found in the C3 review. BUG numbers refer to docs/BUG_TRACKER.md.</summary>
public class ReliabilityTests
{
    /// <summary>A simulator whose captures can be observed from the test.</summary>
    private sealed class Hooked : IPlutoDevice
    {
        private readonly SimulatedPluto _inner = new();
        public Action<int>? OnCapture;
        private int _captures;
        public DeviceCaps Caps => _inner.Caps;
        public RxConfig ConfigureRx(RxConfig r) => _inner.ConfigureRx(r);
        public SampleFrame Capture(int n, CancellationToken ct = default) { OnCapture?.Invoke(++_captures); return _inner.Capture(n, ct); }
        public void StartTx(TxPlan p) => _inner.StartTx(p);
        public void AllTxOff() => _inner.AllTxOff();
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public void BUG001_SettingsChangedDuringAcquisitionDoNotBlockOtherCallers()
    {
        var device = new Hooked();
        var i = new Instrument(device, false);
        bool readable = false;
        device.OnCapture = n =>
        {
            if (n == 1) i.SetAnalyzer(s => s with { CenterHz = s.CenterHz + 1e6 });       // forces a retry
            if (n == 2) readable = Task.Run(() => i.Analyzer).Wait(TimeSpan.FromSeconds(2));
        };
        var data = i.Acquire();
        Assert.True(readable, "The settings lock was held during the retried acquisition.");
        Assert.Equal(i.Analyzer.CenterHz - data.Info.SampleRateHz, data.Info.LoHz, data.Info.SampleRateHz);
    }

    [Fact]
    public async Task BUG004_AnOverlongLineEndsTheConnectionWithoutBeingBuffered()
    {
        using var session = new HardwareSession();
        session.Connect("sim");
        using var stop = new CancellationTokenSource();
        var port = new TaskCompletionSource<int>();
        var server = Ipc.ServeTcpAsync(session, new IPEndPoint(IPAddress.Loopback, 0), "secret-token", stop.Token, port.SetResult);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, await port.Task);
        var stream = client.GetStream();
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)'A');                                  // never a newline
        var closed = false;
        var sw = Stopwatch.StartNew();
        try
        {
            for (int n = 0; n < 64 && sw.Elapsed < TimeSpan.FromSeconds(10); n++) await stream.WriteAsync(chunk);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            closed = await stream.ReadAsync(new byte[16], limit.Token) == 0;
        }
        catch (IOException) { closed = true; }
        catch (OperationCanceledException) { }
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }
        Assert.True(closed, "The server kept accepting an endless line from an unauthenticated client.");
    }

    [Fact]
    public async Task BUG006_OnlyOneSweepCanStartWhenTwoAreRequestedAtOnce()
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            using var i = new Instrument(new SimulatedPluto(), false);
            var points = Instrument.Ramp(2.4e9, 2.41e9, 2, 40, 1);
            var hold = new TaskCompletionSource();
            using var go = new Barrier(2);
            int started = 0;
            var both = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
            {
                go.SignalAndWait();
                try { i.StartSweepList(0, points, delay: (_, ct) => hold.Task.WaitAsync(ct)); Interlocked.Increment(ref started); }
                catch (InvalidOperationException) { }
            })).ToArray();
            foreach (var t in both) t.Start();
            foreach (var t in both) t.Join();
            hold.SetResult();
            i.StopSweepList();
            Assert.Equal(1, started);
        }
        await Task.CompletedTask;
    }

    /// <summary>A libiio XML context without the AD9361 devices: opening must fail and free the context.</summary>
    [Fact]
    public void BUG003_FailedOpenDoesNotLeakTheContext()
    {
        var xml = Path.Combine(Path.GetTempPath(), $"plutolab-{Guid.NewGuid():N}.xml");
        var attributes = string.Concat(Enumerable.Range(0, 400).Select(n => $"<attribute name=\"filler{n}\" />"));
        File.WriteAllText(xml, "<?xml version=\"1.0\" encoding=\"utf-8\"?><context name=\"xml\">" +
                               $"<device id=\"iio:device0\" name=\"other\">{attributes}</device></context>");
        try
        {
            void Open() => Assert.Contains("ad9361-phy", Assert.Throws<IOException>(() => new LibiioPluto("xml:" + xml)).Message);
            using var me = Process.GetCurrentProcess();
            long Private() { GC.Collect(); me.Refresh(); return me.PrivateMemorySize64; }
            for (int n = 0; n < 300; n++) Open();
            long before = Private();
            for (int n = 0; n < 3000; n++) Open();
            long grown = Private() - before;
            Assert.True(grown < 30_000_000, $"Grew {grown / 1e6:F0} MB over 3000 failed opens.");
        }
        finally { File.Delete(xml); }
    }

    [Fact]
    public void BUG007_AResetOnOneInstrumentLeavesTheOtherAlone()
    {
        using var session = new HardwareSession();
        session.Connect("sim");
        var h = new RequestHandler(session);
        void Ok(string line) => Assert.Empty(h.Handle(line).Errors);
        Ok("SG PLUT:SOUR1:ATT 33");
        Ok("SG OUTP1 ON");
        Ok("SA FREQ:CENT 2.45GHZ");
        Ok("SA *RST");
        Assert.Equal(OutputState.On, session.Current.Outputs[0]);
        Assert.Equal(33, session.Current.Channels[0].AttenDb);
        Assert.Equal(2_401_000_000, session.Current.Analyzer.CenterHz);

        Ok("SA FREQ:CENT 2.45GHZ");
        Ok("SG *RST");
        Assert.Equal(OutputState.Off, session.Current.Outputs[0]);
        Assert.Equal(40, session.Current.Channels[0].AttenDb);
        Assert.Equal(2_450_000_000, session.Current.Analyzer.CenterHz);
    }
}
