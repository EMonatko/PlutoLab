using Avalonia;
using Avalonia.Controls;
using PlutoLab.Core.SelfCalibration;
using ScottPlot.Avalonia;

namespace PlutoLab.App.Views;

/// <summary>Held-out error before (orange) and after (green) correction for one category.</summary>
public sealed class CalGraph : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<ValidationPoint>?> PointsProperty =
        AvaloniaProperty.Register<CalGraph, IReadOnlyList<ValidationPoint>?>(nameof(Points));
    private readonly AvaPlot _plot = new();

    public CalGraph()
    {
        Content = _plot;
        WaterfallPlot.Style(_plot.Plot);
        _plot.UserInputProcessor.IsEnabled = false;
    }

    public string Category { get; set; } = "";
    public IReadOnlyList<ValidationPoint>? Points { get => GetValue(PointsProperty); set => SetValue(PointsProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != PointsProperty) return;
        var p = _plot.Plot;
        p.Clear();
        var rows = Points?.Where(x => x.Category == Category && x.Measured).ToArray() ?? [];
        if (rows.Length > 0)
        {
            double scale = Category == "Flatness" ? 1e-6 : 1;
            var x = rows.Select(r => r.At * scale).ToArray();
            var before = p.Add.Scatter(x, rows.Select(r => r.UncorrectedDb).ToArray());
            before.Color = ScottPlot.Color.FromHex("#FFB454");
            var after = p.Add.Scatter(x, rows.Select(r => r.CorrectedDb).ToArray());
            after.Color = ScottPlot.Color.FromHex("#6EE7A0");
            p.Axes.AutoScale();
        }
        p.Title(Category + " error, dB  (orange before, green after)", 11);
        p.Axes.Title.Label.ForeColor = ScottPlot.Color.FromHex("#A5B6CA");
        p.Layout.Fixed(new ScottPlot.PixelPadding(50, 12, 26, 34));
        _plot.Refresh();
    }
}
