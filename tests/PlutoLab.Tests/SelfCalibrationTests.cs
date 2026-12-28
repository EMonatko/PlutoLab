using System.Text.Json;
using PlutoLab.App.ViewModels;
using PlutoLab.Core;
using PlutoLab.Core.SelfCalibration;

namespace PlutoLab.Tests;

public class SelfCalibrationTests
{
    private static string Temp() => Path.Combine(Path.GetTempPath(), "plutolab-cal-" + Guid.NewGuid().ToString("N"));

    private static readonly SelfCalConfig Config = new()
    {
        OperatorConfirmed = true, Averages = 2, FftSize = 2048,
        StartHz = 2.40e9, StopHz = 2.48e9, StepHz = 20e6,
    };

    private static (Instrument, SimulatedPluto, SelfCalibrationService) Rig(SimImpairments? e = null, Action<SimOptions>? change = null)
    {
        var options = new SimOptions { LoopbackLossDb = 30, Impairments = e ?? SimImpairments.Typical() };
        options.Tones.Clear();
        options.NoiseRms = 5e-5;
        change?.Invoke(options);
        var device = new SimulatedPluto(options);
        return (new Instrument(device, false), device, new SelfCalibrationService(new CalibrationProfileRepository(Temp())));
    }

    private static async Task<CalStatus> Run(SelfCalibrationService cal, Instrument i, SelfCalConfig c)
    {
        cal.Start(i, c);
        await cal.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        return cal.Status();
    }

    [Fact]
    public async Task CorrectionsReduceTheInjectedErrors()
    {
        var (i, device, cal) = Rig();
        var s = await Run(cal, i, Config);
        Assert.Equal(CalState.Completed, s.State);
        var p = s.Result!;
        Assert.True(p.Passed, string.Join("; ", p.Validation.Select(v => $"{v.Category} {v.MaxAbsDb:F2} {v.Failed}")));
        foreach (var v in p.Validation)
        {
            Assert.True(v.Points > 0);
            Assert.True(v.MaxAbsDb < v.MaxAbsUncorrectedDb / 2, $"{v.Category}: {v.MaxAbsUncorrectedDb:F2} -> {v.MaxAbsDb:F2}");
        }
        // The table recovers the injected RX gain error, relative to the reference gain.
        var e = device.Options.Impairments;
        foreach (var point in p.RelativeRxGain!.Points)
            Assert.Equal(-(e.RxGainErrorDb(point.At) - e.RxGainErrorDb(40)), point.CorrectionDb, 0.1);
        Assert.Equal(SelfCalProfile.Unavailable, p.AbsoluteRx);
        Assert.Equal(SelfCalProfile.Unavailable, p.AbsoluteTx);
        Assert.Null(i.ReservedBy);
        Assert.All(i.Outputs, o => Assert.Equal(OutputState.Off, o));
        Assert.Null(device.ActiveTx);
        Assert.Empty(p.Raw);                                       // status is sent without raw data
        Assert.NotEmpty(cal.Repository.Load(p.Id).Raw);
    }

    [Fact]
    public async Task FrequencyLossAndCableProfileAreSeparated()
    {
        var (i, _, cal) = Rig(new SimImpairments());
        // A cable profile the simulated path does not have shows up as response of the opposite sign.
        var c = Config with { CableLoss = [new(2.40e9, 0), new(2.48e9, 2)] };
        var p = (await Run(cal, i, c)).Result!;
        var first = p.CombinedFlatness!.Points[0];
        var last = p.CombinedFlatness.Points[^1];
        Assert.Equal(2, first.CorrectionDb - last.CorrectionDb, 0.1);
    }

    [Fact]
    public async Task DriftIsFittedOnlyWithEnoughTemperatureChangeAndNotExtrapolated()
    {
        var (i, _, cal) = Rig(new SimImpairments { DriftDbPerKelvin = -0.02 }, o => o.WarmUpPerCaptureC = 0.1);
        var drift = (await Run(cal, i, Config)).Result!.CombinedDrift!;
        Assert.Equal(-0.02, drift.DbPerKelvin, 0.005);
        Assert.Null(drift.Correction(drift.MaxC + 1));
        Assert.NotNull(drift.Correction(drift.MinC));

        var (steady, _, other) = Rig();
        Assert.Null((await Run(other, steady, Config)).Result!.CombinedDrift);
    }

    [Fact]
    public async Task CompressionClippingAndNoiseAreRejectedNotCalibrated()
    {
        var (i, _, cal) = Rig(new SimImpairments { CompressionAt = 0.004 });
        var s = await Run(cal, i, Config);
        Assert.Equal(CalState.Failed, s.State);
        Assert.Contains("Compression", s.Message);

        var (noisy, _, other) = Rig(new SimImpairments(), o => o.NoiseRms = 0.03);
        var n = await Run(other, noisy, Config);
        Assert.Equal(CalState.Failed, n.State);
        Assert.Contains("noise floor", n.Message);
    }

    [Fact]
    public async Task CommunicationFailureEndsWithOutputsOffAndNothingSaved()
    {
        var (i, device, cal) = Rig(change: o => o.FailAfterCaptures = 25);
        var s = await Run(cal, i, Config);
        Assert.Equal(CalState.Failed, s.State);
        Assert.Contains("Communication", s.Message);
        Assert.Null(device.ActiveTx);
        Assert.Null(i.ReservedBy);
        Assert.Empty(cal.Repository.List());
    }

    [Theory]
    [InlineData(false, 30, "Confirm")]
    [InlineData(true, 0, "Unsafe")]
    public void UnsafeOrUnconfirmedRunsNeverTransmit(bool confirmed, double attenuator, string reason)
    {
        var (i, device, cal) = Rig();
        var e = Assert.ThrowsAny<Exception>(() => cal.Start(i, Config with { OperatorConfirmed = confirmed, ExternalAttenDb = attenuator }));
        Assert.Contains(reason, e.Message);
        Assert.Null(device.ActiveTx);
        Assert.Null(i.ReservedBy);
    }

    [Fact]
    public async Task ReservationBlocksOtherChangesAndAllOffAborts()
    {
        var session = new HardwareSession { CalibrationDirectory = Temp() };
        session.Connect("sim");
        var handler = new RequestHandler(session);
        var request = "CAL START " + JsonSerializer.Serialize(Config with { Averages = 100, FftSize = 16384 });
        Assert.Empty(handler.Handle(request).Errors);
        var other = new RequestHandler(session);
        Assert.StartsWith("-221", other.Handle("SA FREQ:CENT 2.45GHZ").Errors[0]);
        Assert.StartsWith("-221", other.Handle("SG OUTP1 ON").Errors[0]);
        Assert.StartsWith("-221", other.Handle("SA INIT").Errors[0]);
        Assert.NotEmpty(other.Handle("CONNECT sim").Errors);
        Assert.NotEmpty(other.Handle("SNAP").Data!);                       // watching is still allowed
        handler.Handle("CAL PAUSE");
        Assert.Contains("Paused", JsonSerializer.Serialize(session.SelfCalibration.Status().State.ToString()));
        Assert.Empty(other.Handle("OFF").Errors);
        await session.SelfCalibration.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(CalState.Aborted, session.SelfCalibration.Status().State);
        Assert.Empty(other.Handle("SA FREQ:CENT 2.45GHZ").Errors);
        Assert.All(session.Current.Outputs, o => Assert.Equal(OutputState.Off, o));
    }

    [Fact]
    public async Task DefaultWizardSettingsPassOnTheBuiltInSimulator()
    {
        var session = new HardwareSession { CalibrationDirectory = Temp() };
        session.Connect("sim");
        session.SelfCalibration.Start(session.Current, new SelfCalConfig { OperatorConfirmed = true });
        await session.SelfCalibration.Completion.WaitAsync(TimeSpan.FromSeconds(120));
        var s = session.SelfCalibration.Status();
        Assert.Equal(CalState.Completed, s.State);
        Assert.True(s.Result!.Passed, string.Join("; ", s.Result.Validation.Select(v => $"{v.Category} {v.MaxAbsDb:F2} {v.Failed}")));
    }

    [Fact]
    public void CableLossTextIsParsedStrictly()
    {
        Assert.Equal([new CableLossPoint(2.4e9, 0.8), new CableLossPoint(2.48e9, 2)], SelfCalViewModel.ParseCableLoss("2400:0.8; 2480:2"));
        Assert.Throws<FormatException>(() => SelfCalViewModel.ParseCableLoss("2400=1"));
        Assert.Throws<FormatException>(() => SelfCalViewModel.ParseCableLoss("2400:-3"));
    }

    [Fact]
    public async Task ProfilesActivateAndRollBackForTheSameDeviceOnly()
    {
        var (i, _, cal) = Rig();
        var first = (await Run(cal, i, Config)).Result!;
        var second = (await Run(cal, i, Config)).Result!;
        var repo = cal.Repository;
        repo.Activate(first.Id, i.Caps);
        repo.Activate(second.Id, i.Caps);
        repo.Rollback();
        Assert.Equal(first.Id, repo.ActiveId);
        Assert.Throws<InvalidOperationException>(() => repo.Activate(first.Id, i.Caps with { Serial = "other" }));
        Assert.Throws<ArgumentException>(() => repo.Load("..\\secret"));
    }
}
