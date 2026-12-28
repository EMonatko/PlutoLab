using Avalonia;
using Avalonia.Controls;
using PlutoLab.App.ViewModels;
using ScottPlot.Avalonia;

namespace PlutoLab.App.Views;

/// <summary>Heat map with the spectrum's frequency axis; newest data at the top.</summary>
public sealed class WaterfallPlot : UserControl
{
    public static readonly StyledProperty<WaterfallFrame?> FrameProperty = AvaloniaProperty.Register<WaterfallPlot, WaterfallFrame?>(nameof(Frame));
    private const int MaxDrawnRows = 300;
    private readonly AvaPlot _plot = new();

    public WaterfallPlot()
    {
        Content = _plot;
        var p = _plot.Plot;
        Style(p);
        _plot.UserInputProcessor.IsEnabled = false;
    }

    /// <summary>Shared by both graphs so their frequency axes line up.</summary>
    internal static void Style(ScottPlot.Plot p)
    {
        p.FigureBackground.Color = ScottPlot.Color.FromHex("#0B111B");
        p.DataBackground.Color = ScottPlot.Color.FromHex("#050B10");
        p.Axes.Color(ScottPlot.Color.FromHex("#A5B6CA"));
        p.Grid.MajorLineColor = ScottPlot.Color.FromHex("#294154");
        p.Layout.Fixed(new ScottPlot.PixelPadding(70, 16, 34, 10));
    }

    public WaterfallFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FrameProperty) Render();
    }

    private void Render()
    {
        var p = _plot.Plot;
        p.Clear();
        if (Frame is { Rows.Length: > 0, Axis.Length: > 1 } f)
        {
            // Rows are placed by age, so a gap in acquisition shows as a gap and not as compressed time.
            var newest = f.Rows[^1].Time;
            double oldest = Math.Max(1, (newest - f.Rows[0].Time).TotalSeconds);
            int height = Math.Min(MaxDrawnRows, f.Rows.Length), width = f.Axis.Length;
            var cells = new double[height, width];
            for (int r = 0; r < height; r++) for (int c = 0; c < width; c++) cells[r, c] = double.NaN;
            foreach (var row in f.Rows)
            {
                double age = (newest - row.Time).TotalSeconds;
                int r = Math.Clamp((int)(age / oldest * (height - 1)), 0, height - 1);
                for (int c = 0; c < width; c++)
                    if (double.IsNaN(cells[r, c]) || row.Levels[c] > cells[r, c]) cells[r, c] = row.Levels[c];
            }
            var map = p.Add.Heatmap(cells);
            map.Colormap = f.Palette switch
            {
                "Turbo" => new ScottPlot.Colormaps.Turbo(), "Inferno" => new ScottPlot.Colormaps.Inferno(),
                "Grayscale" => new ScottPlot.Colormaps.Grayscale(), _ => new ScottPlot.Colormaps.Viridis(),
            };
            map.ManualRange = new ScottPlot.Range(f.Min, f.Max);
            map.Position = new ScottPlot.CoordinateRect(f.Axis[0], f.Axis[^1], -oldest, 0);
            p.Axes.SetLimits(f.Axis[0], f.Axis[^1], -oldest, 0);
            p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic { LabelFormatter = Units.Hz };
            p.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            {
                LabelFormatter = v => newest.AddSeconds(v).LocalDateTime.ToString("HH:mm:ss"),
            };
        }
        _plot.Refresh();
    }
}
