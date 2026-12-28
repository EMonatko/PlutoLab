using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PlutoLab.App.Services;
using PlutoLab.App.ViewModels;

namespace PlutoLab.Tests;

public class ViewModelTests
{
    private static async Task<(ServiceProvider, ShellViewModel)> Start()
    {
        var services = PlutoLab.App.App.BuildServices();
        var shell = services.GetRequiredService<ShellViewModel>();
        await shell.Connect();                                  // default is simulation
        return (services, shell);
    }

    private static EngineeringInputViewModel Field(IEnumerable<EngineeringInputViewModel> fields, string start) => fields.First(f => f.Label.StartsWith(start));

    [Fact]
    public async Task IqViewsShowDataForAStitchedSweepAndScaleToTheSignal()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        await shell.Refresh();
        var span = Field(shell.Analyzer.Fields, "Span");
        span.Text = "100 MHz";                                   // wider than one capture: stitched
        await span.ApplyCommand.ExecuteAsync(null);
        await shell.Analyzer.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
        foreach (var mode in AnalyzerViewModel.Modes.Where(m => m.Mode is DisplayMode.IqTime or DisplayMode.Constellation))
        {
            shell.Analyzer.Display = mode;
            await shell.Refresh();
            var frame = shell.Analyzer.Frame;
            Assert.NotNull(frame);
            double peak = frame.Traces.SelectMany(v => v).Max(Math.Abs);
            Assert.InRange(frame.Top, peak, peak * 3.5);
            Assert.Contains("RMS", shell.Analyzer.MarkerText);
            await shell.Analyzer.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
            await shell.Refresh();
            Assert.Equal(frame.Top, shell.Analyzer.Frame!.Top);      // the scale holds between acquisitions
        }
    }

    [Fact]
    public async Task StartsSimulatedWithOutputsOffAndShowsMarkerFromTheSameFrame()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        Assert.StartsWith("SIMULATION", shell.Status);
        Assert.Contains("RF off", shell.Status);
        await shell.Analyzer.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
        await shell.Analyzer.MarkerActions.First(a => a.Label == "Peak search").Command.ExecuteAsync(null);
        await shell.Refresh();
        var frame = shell.Analyzer.Frame!;
        Assert.Equal(2_400_500_000, Assert.Single(frame.Markers).X, 3000.0);
        Assert.StartsWith("M1  2.400", shell.Analyzer.MarkerText);
    }

    [Fact]
    public async Task FieldsApplyOnCommandKeepErrorsAndIgnoreRefreshWhileEditing()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        await shell.Refresh();
        var span = Field(shell.Analyzer.Fields, "Span");
        span.Text = "2 MHz";
        await span.ApplyCommand.ExecuteAsync(null);
        await shell.Refresh();
        Assert.Equal(("2", "MHz"), (span.Text, span.SelectedUnit));

        span.Text = "banana";
        await span.ApplyCommand.ExecuteAsync(null);
        Assert.True(span.HasError);
        span.Text = "9 GHz";
        await span.ApplyCommand.ExecuteAsync(null);
        Assert.StartsWith("Outside", span.Status);
        await shell.Refresh();
        Assert.Equal(2e6, span.Value);                           // nothing invalid reached the host
        Assert.Equal("9 GHz", span.Text);                        // and the typed request is still visible
        span.CancelCommand.Execute(null);
        Assert.Equal("2", span.Text);
    }

    [Fact]
    public async Task UnitChangeConvertsAndStepsAndAutoReachTheHost()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        await shell.Refresh();
        var center = Field(shell.Analyzer.Fields, "Center");
        center.SelectedUnit = "MHz";
        Assert.Equal("2401", center.Text);
        await center.IncrementCommand.ExecuteAsync(null);       // span / 10
        await shell.Refresh();
        Assert.Equal(2_401_400_000, center.Value);

        var rbw = Field(shell.Analyzer.Fields, "RBW");
        Assert.True(rbw.IsAuto);
        rbw.IsAuto = false;
        await shell.Refresh();
        Assert.True(rbw.Value > 0);
        rbw.IsAuto = true;
        await shell.Refresh();
        Assert.Equal(0, rbw.Value);
    }

    [Fact]
    public async Task DecimalCommaLocaleIsAccepted()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var (services, shell) = await Start();
            await using var _ = services;
            await shell.Refresh();
            var center = Field(shell.Analyzer.Fields, "Center");
            center.Text = "2,45 GHz";
            await center.ApplyCommand.ExecuteAsync(null);
            await shell.Refresh();
            Assert.Equal(2.45e9, center.Value);
            Assert.Equal("2.45", center.Text);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task GeneratorEnableAndGlobalOff()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        Assert.Equal(2, shell.Generator.Channels.Count);
        var tx1 = shell.Generator.Channels[0];
        Assert.Equal("OFF", tx1.State);
        await tx1.ToggleCommand.ExecuteAsync(null);
        await shell.Refresh();
        Assert.Equal("ON", tx1.State);
        Assert.NotNull(tx1.Preview);
        await shell.AllOffCommand.ExecuteAsync(null);
        await shell.Refresh();
        Assert.Equal("OFF", tx1.State);
        Assert.Equal("All RF off.", shell.Footer);
    }

    [Fact]
    public async Task UnreachableHostIsReportedAsUnknownNotOff()
    {
        var services = PlutoLab.App.App.BuildServices();
        await using var _ = services;
        var shell = services.GetRequiredService<ShellViewModel>();
        (shell.Kind, shell.Port) = (ConnectionKind.Remote, 1);
        await shell.Connect();
        Assert.Contains("unknown", shell.Status);
        await shell.AllOffCommand.ExecuteAsync(null);
        Assert.StartsWith("ALL RF OFF NOT CONFIRMED", shell.Footer);
    }

    [Fact]
    public void SettingsNeverHoldRfStateOrToken()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "s.json");
        new AppSettings(1, ConnectionKind.Remote, "10.0.0.2", 5027, "usb:").Save(path);
        Assert.Equal("10.0.0.2", AppSettings.Load(path).Address);
        Assert.DoesNotContain("oken", File.ReadAllText(path));
        File.WriteAllText(path, "garbage");
        Assert.Equal(ConnectionKind.Simulated, AppSettings.Load(path).Kind);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }
}
