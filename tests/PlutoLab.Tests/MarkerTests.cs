using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using PlutoLab.App.ViewModels;
using PlutoLab.App.Views;
using PlutoLab.Core;

namespace PlutoLab.Tests;

public class MarkerTests
{
    private static async Task<(ServiceProvider, ShellViewModel)> Start()
    {
        var services = PlutoLab.App.App.BuildServices();
        var shell = services.GetRequiredService<ShellViewModel>();
        await shell.Connect();
        await shell.Analyzer.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
        await shell.Refresh();
        return (services, shell);
    }

    private static async Task Do(ShellViewModel shell, string action)
    {
        await shell.Analyzer.MarkerActions.First(a => a.Label == action).Command.ExecuteAsync(null);
        await shell.Refresh();
    }

    [Fact]
    public async Task DiamondsSitOnTheirOwnChannelTrace()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        var sa = shell.Analyzer;
        await Do(shell, "Peak search");
        await Do(shell, "Add");
        sa.ActiveChannel = 2;
        await shell.Refresh();
        await Do(shell, "Peak search");

        var frame = sa.Frame!;
        Assert.Equal([1, 2], frame.Markers.Select(m => m.Channel).Order());
        foreach (var m in frame.Markers)
        {
            var trace = frame.Traces[Array.IndexOf(frame.Channels, m.Channel)];
            Assert.Equal(trace[Array.IndexOf(frame.X, m.X)], m.Y);
            Assert.Equal(trace.Where(double.IsFinite).Max(), m.Y);
        }
        Assert.StartsWith("RX2", sa.Markers.Single(r => r.Number == 2).Trace);
    }

    [Fact]
    public async Task TwelveMarkersDeltaVisibilityAndNewData()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        var sa = shell.Analyzer;
        for (int i = 0; i < 13; i++) await Do(shell, "Add");
        Assert.Equal(12, sa.Markers.Count);

        sa.Select(3);
        await Do(shell, "Peak search");
        double peak = sa.Frame!.Markers.Single(m => m.Number == 3).X;
        await Do(shell, "Delta on/off");
        await sa.PlaceMarker(peak + 1e6);
        await shell.Refresh();
        Assert.StartsWith("Δ ", sa.Markers.Single(r => r.Number == 3).Delta);
        var pair = sa.Frame!.Markers.Where(m => m.Number == 3).OrderBy(m => m.X).ToArray();
        Assert.Equal(1e6, pair[^1].X - pair[0].X, 5000.0);
        Assert.Equal([false, true], pair.Select(m => m.Reference).Order());   // marker and its reference

        sa.Markers.Single(r => r.Number == 5).IsShown = false;
        await sa.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
        await shell.Refresh();
        Assert.DoesNotContain(sa.Frame!.Markers, m => m.Number == 5);
        Assert.Equal(peak + 1e6, sa.Frame.Markers.Single(m => m.Number == 3 && !m.Reference).X, 5000.0);

        await Do(shell, "All off");
        Assert.Empty(sa.Markers);
        Assert.Empty(sa.Frame!.Markers);
    }

    [Fact]
    public async Task DraggedAndOffScreenMarkersAreHandled()
    {
        var (services, shell) = await Start();
        await using var _ = services;
        var sa = shell.Analyzer;
        await Do(shell, "Add");
        await sa.DragMarker(1, 2_402_000_000);
        await shell.Refresh();
        Assert.Equal(2_402_000_000, Assert.Single(sa.Frame!.Markers).X, 5000.0);

        var center = sa.Fields.First(f => f.Label == "Center");
        center.Text = "2.45 GHz";
        await center.ApplyCommand.ExecuteAsync(null);
        await sa.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null);
        await shell.Refresh();
        Assert.Contains("off screen", sa.Markers[0].Frequency);
        Assert.Empty(sa.Frame!.Markers);                                  // never clamped onto the edge
    }

    [Fact]
    public void ScpiAssignsTracesAndReportsThePointsOfTraceData()
    {
        var instrument = new Instrument(new SimulatedPluto(new SimOptions { LoopbackLossDb = 20 }), false);
        var scpi = new ScpiSession(instrument, ScpiPersonality.Analyzer);
        string Ask(string q) => System.Text.Encoding.ASCII.GetString(scpi.Execute(q)!);
        scpi.Execute("FREQ:CENT 2.401GHZ;SPAN 4MHZ;:INIT;:CALC:MARK2:TRAC 2;:CALC:MARK2:MAX");
        var trace = Ask("TRAC:DATA? TRACE2").Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(trace.Max(), double.Parse(Ask("CALC:MARK2:Y?"), CultureInfo.InvariantCulture), 3);
        Assert.Equal("2", Ask("CALC:MARK2:TRAC?"));
        scpi.Execute("CALC:MARK:AOFF");
        Assert.Equal("0", Ask("CALC:MARK2:STAT?"));
        scpi.Execute("CALC:MARK13:STAT ON");
        Assert.StartsWith("-114", Ask("SYST:ERR?"));
    }

    [Fact]
    public void LabelsDoNotOverlapAndStayOnThePlot()
    {
        var crowded = Enumerable.Range(0, 12).Select(i => (500.0 + i * 3, 200.0, 140.0, 32.0)).ToArray();
        var boxes = LabelLayout.Place(crowded, 1100, 450);
        for (int i = 0; i < boxes.Length; i++)
        {
            Assert.InRange(boxes[i].X, 0, 1100 - 140);
            Assert.InRange(boxes[i].Y, 0, 450 - 32);
            for (int j = 0; j < i; j++) Assert.False(boxes[i].Overlaps(boxes[j]), $"{i} covers {j}");
        }
    }
}

public class DisplayTests
{
    private static double?[] Row(double level) => Enumerable.Repeat<double?>(level, 8).ToArray();
    private static readonly double[] Axis = Enumerable.Range(0, 8).Select(i => 1e6 + i).ToArray();

    [Fact]
    public void WaterfallIsBoundedAndSegmentsOnSettingChanges()
    {
        var w = new WaterfallHistory { Duration = TimeSpan.FromHours(1) };
        var t = DateTimeOffset.UnixEpoch;
        for (int i = 0; i < 2000; i++) w.Add(t.AddSeconds(i), Axis, Row(-50), "a");
        Assert.Equal(WaterfallHistory.HardRowLimit, w.Count);
        w.Duration = TimeSpan.FromSeconds(10);
        w.Add(t.AddSeconds(3000), Axis, Row(-50), "a");
        Assert.Equal(1, w.Count);
        Assert.False(w.Add(t.AddSeconds(3000), Axis, Row(-50), "a"));     // the same frame twice
        w.Add(t.AddSeconds(3001), Axis, Row(-50), "a");
        w.Add(t.AddSeconds(3002), Axis, Row(-50), "b");
        Assert.Equal(1, w.Count);
        w.Paused = true;
        Assert.False(w.Add(t.AddSeconds(3003), Axis, Row(-50), "b"));
        Assert.Equal(3, w.ToCsv("dBFS").TrimEnd().Split('\n').Length);
    }

    [Fact]
    public async Task ModesUseTheSameAcquisitionAndZeroSpanRestoresTheSpan()
    {
        var services = PlutoLab.App.App.BuildServices();
        await using var _ = services;
        var shell = services.GetRequiredService<ShellViewModel>();
        await shell.Connect();
        var sa = shell.Analyzer;
        async Task Single() { await sa.Actions.First(a => a.Label == "Single").Command.ExecuteAsync(null); await shell.Refresh(); }
        DisplayModeChoice Mode(DisplayMode m) => sa.DisplayModes.Single(x => x.Mode == m);
        await Single();

        sa.Display = Mode(DisplayMode.SpectrumWaterfall);
        await Single();
        await Single();
        Assert.True(sa.ShowPlot && sa.ShowWaterfall);
        Assert.True(sa.Waterfall.Rows >= 2);
        var axis = sa.Waterfall.Frame!.Axis;
        Assert.Equal((2_399_000_000, 2_403_000_000), (axis[0], axis[^1]));

        sa.Display = Mode(DisplayMode.Constellation);
        await Single();
        Assert.True(sa.Frame!.Points);
        sa.Display = Mode(DisplayMode.IqTime);
        await Single();
        Assert.Equal(2, sa.Frame!.Traces.Length);

        sa.Display = Mode(DisplayMode.ZeroSpan);
        await Single();
        Assert.True(sa.Frame!.TimeAxis);
        sa.Display = Mode(DisplayMode.Spectrum);
        await Single();
        Assert.Equal(4e6, sa.Fields.First(f => f.Label == "Span").Value);
    }
}
