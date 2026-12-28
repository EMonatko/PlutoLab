using Microsoft.Extensions.DependencyInjection;
using PlutoLab.App.ViewModels;
using PlutoLab.Core;

namespace PlutoLab.Tests;

public class GeneratorViewTests
{
    private static async Task<(ServiceProvider, ShellViewModel, ChannelViewModel)> Start()
    {
        var services = PlutoLab.App.App.BuildServices();
        var shell = services.GetRequiredService<ShellViewModel>();
        await shell.Connect();
        return (services, shell, shell.Generator.Channels[0]);
    }

    private static async Task Set(ShellViewModel shell, ChannelViewModel tx, string label, string text)
    {
        var field = tx.Fields.Single(f => f.Label == label);
        field.Text = text;
        await field.ApplyCommand.ExecuteAsync(null);
        Assert.False(field.HasError, field.Status);
        await shell.Refresh();
    }

    [Fact]
    public void PulseFiguresAreConsistent()
    {
        var p = new PulseTiming(1e-3, 2.5e-4, 1e-4);
        Assert.Equal((1000d, 25d, 7.5e-4), (p.PrfHz, p.DutyPercent, p.OffS));
        Assert.Equal(1e-4, PulseTiming.WidthFromDuty(1e-3, 10), 12);
    }

    [Fact]
    public async Task ControlsFollowTheWaveformAndNeverEnableRf()
    {
        var (services, shell, tx) = await Start();
        await using var _ = services;
        Assert.DoesNotContain(tx.Fields, f => f.Label == "Pulse width");
        tx.Kind = "PULSE";
        await shell.Refresh();
        await Set(shell, tx, "Duty cycle", "25");
        await Set(shell, tx, "Repetition frequency", "2 kHz");
        Assert.Equal(5e-4, tx.Fields.Single(f => f.Label == "Pulse period").Value, 1e-9);
        await Set(shell, tx, "Pulse delay", "50 us");
        foreach (var mode in tx.PreviewModes)
        {
            tx.PreviewMode = mode;
            Assert.NotNull(tx.Preview);
        }
        tx.PreviewMode = PreviewMode.Envelope;
        Assert.Contains(tx.Preview!.Notes, n => n.Text.Contains("delay 50 µs"));
        Assert.Equal("OFF", tx.State);
    }

    [Fact]
    public async Task EnvelopePreviewMatchesThePulseSettings()
    {
        var g = new GenChannel { Kind = "PULSE", PeriodS = 1e-3, WidthS = 2e-4, PulseDelayS = 1e-4, OffsetHz = 0, AmplitudeDbfs = -6 };
        var frame = PreviewFrames.Build(Instrument.Render(g, 4e6), g, PreviewMode.Envelope, 1);
        var on = frame.X.Where((_, i) => frame.Traces[0][i] > 0.1).ToArray();
        Assert.Equal(1e-4, on[0], 5e-6);
        Assert.Equal(3e-4, on[^1], 5e-6);
        Assert.Equal(Db.ToAmplitude(-6), frame.Traces[0].Max(), 1e-6);
        await Task.CompletedTask;
    }

    [Fact]
    public void SecondToneLevelKeepsThePeakWithinTheAmplitude()
    {
        var g = new GenChannel { Kind = "TTONE", AmplitudeDbfs = 0, Tone2Db = -20 };
        var tones = g.TwoTones();
        Assert.Equal(1, tones.Sum(t => t.Amplitude), 1e-12);
        Assert.Equal(-20, 20 * Math.Log10(tones[1].Amplitude / tones[0].Amplitude), 1e-9);
    }

    [Fact]
    public async Task ArbitraryIqIsUploadedThroughTheProtocol()
    {
        var (services, shell, tx) = await Start();
        await using var _ = services;
        var csv = string.Join("\n", Enumerable.Range(0, 640).Select(i => FormattableString.Invariant($"{0.5 * Math.Cos(2 * Math.PI * i / 64)},{0.5 * Math.Sin(2 * Math.PI * i / 64)}")));
        await tx.Import(new StringReader(csv));
        await shell.Refresh();
        Assert.Equal("", shell.Footer);
        Assert.Equal("ARB", tx.Kind);
        Assert.Contains("Calculated", tx.Note);
        await tx.Import(new StringReader(string.Join("\n", Enumerable.Repeat("2,0", 16))));
        Assert.Contains("full scale", shell.Footer);
    }
}
