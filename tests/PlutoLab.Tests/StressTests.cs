using System.Text.Json;
using PlutoLab.Core.Diagnostics;

namespace PlutoLab.Tests;

public class StressTests
{
    private static string Temp() => Path.Combine(Path.GetTempPath(), "plutolab-stress-" + Guid.NewGuid().ToString("N"));

    /// <summary>A device that works, then is gone for good.</summary>
    private sealed class Vanishing(Func<bool> gone) : IPlutoDevice
    {
        private readonly SimulatedPluto _inner = new();
        public DeviceCaps Caps => _inner.Caps;
        public RxConfig ConfigureRx(RxConfig r) => gone() ? throw new IOException("gone") : _inner.ConfigureRx(r);
        public SampleFrame Capture(int n, CancellationToken ct = default) => gone() ? throw new IOException("gone") : _inner.Capture(n, ct);
        public void StartTx(TxPlan p) => _inner.StartTx(p);
        public void AllTxOff() => _inner.AllTxOff();
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public async Task LosingTheDeviceStopsTheRunAtOnce()
    {
        int opened = 0;
        var runner = new StressRunner();
        runner.Start(new StressOptions { DurationSeconds = 30, IterationScale = 0.01 }, new SimulatedPluto().Caps,
            () => ++opened > 1 ? throw new IOException("No IIO context") : new Vanishing(() => true), true, Temp(), "", "");
        await runner.Completion.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(StressState.Failed, runner.State);
        Assert.Single(runner.Report!.Failures);
        Assert.All(runner.Report.Workloads.Skip(1), w => Assert.Equal("NOT RUN", w.Verdict));
    }

    [Fact]
    public async Task DiagnosticsRunUnderAReservationAndAllOffAbortsThem()
    {
        var session = new HardwareSession { DiagnosticsDirectory = Temp() };
        session.Connect("sim");
        var h = new RequestHandler(session);
        Assert.Empty(h.Handle("DIAG START " + JsonSerializer.Serialize(new StressOptions { DurationSeconds = 120 })).Errors);
        Assert.StartsWith("-221", h.Handle("SG OUTP1 ON").Errors[0]);
        Assert.Empty(h.Handle("OFF").Errors);
        await session.Diagnostics.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(StressState.Aborted, session.Diagnostics.State);
        Assert.Null(session.Current.ReservedBy);
        Assert.All(session.Current.Outputs, o => Assert.Equal(OutputState.Off, o));
        Assert.True(File.Exists(session.Diagnostics.Status().ReportPath));
    }

    [Fact]
    public void ReceiveOnlyCannotTransmitAndLoopbackNeedsAuthorization()
    {
        var caps = new SimulatedPluto().Caps;
        var guard = new GuardedDevice(new SimulatedPluto(), false, true, new Counters());
        Assert.Throws<InvalidOperationException>(() => guard.StartTx(new TxPlan(2.4e9, 4e6, [])));
        Assert.DoesNotContain(StressRunner.Workloads(new StressOptions { Mode = StressMode.RxOnly }, true), w => w.NeedsTx);
        var loop = new StressOptions { Mode = StressMode.Loopback, ExternalAttenDb = 30, ExpectedSerial = caps.Serial };
        Assert.Throws<InvalidOperationException>(() => loop.Check(caps));
        Assert.Throws<InvalidOperationException>(() => (loop with { OperatorConfirmed = true, ExternalAttenDb = 0 }).Check(caps));
        Assert.Throws<InvalidOperationException>(() => (loop with { OperatorConfirmed = true, ExpectedSerial = "other" }).Check(caps));
        (loop with { OperatorConfirmed = true }).Check(caps);
    }
}
