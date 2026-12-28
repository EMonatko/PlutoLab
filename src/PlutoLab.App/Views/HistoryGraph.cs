using Avalonia;
using Avalonia.Controls;
using PlutoLab.Core.Diagnostics;
using ScottPlot.Avalonia;

namespace PlutoLab.App.Views;

/// <summary>One figure of a stress run against time.</summary>
public sealed class HistoryGraph : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<StressSample>?> SamplesProperty =
        AvaloniaProperty.Register<HistoryGraph, IReadOnlyList<StressSample>?>(nameof(Samples));
    private readonly AvaPlot _plot = new();

    public HistoryGraph()
    {
        Content = _plot;
        WaterfallPlot.Style(_plot.Plot);
        _plot.UserInputProcessor.IsEnabled = false;
    }

    public string Figure { get; set; } = "CPU %";
    public IReadOnlyList<StressSample>? Samples { get => GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SamplesProperty) return;
        double? Value(StressSample s) => Figure switch
        {
            "CPU %" => s.CpuPercent, "Memory MB" => s.PrivateMb, "MS/s" => s.SamplesPerSecond / 1e6, _ => s.TemperatureC,
        };
        var p = _plot.Plot;
        p.Clear();
        var rows = Samples?.Where(s => Value(s) is not null).ToArray() ?? [];
        if (rows.Length > 1)
        {
            var line = p.Add.Scatter(rows.Select(r => r.Seconds).ToArray(), rows.Select(r => Value(r)!.Value).ToArray());
            line.Color = ScottPlot.Color.FromHex("#43C8FF");
            line.MarkerSize = 0;
            p.Axes.AutoScale();
        }
        p.Title(Figure, 11);
        p.Axes.Title.Label.ForeColor = ScottPlot.Color.FromHex("#A5B6CA");
        p.Layout.Fixed(new ScottPlot.PixelPadding(50, 12, 26, 34));
        _plot.Refresh();
    }
}
