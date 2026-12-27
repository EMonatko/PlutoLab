using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using PlutoLab.App.ViewModels;
using ScottPlot.Avalonia;

namespace PlutoLab.App.Views;

/// <summary>ScottPlot wrapper driven by one bindable <see cref="PlotFrame"/>.</summary>
public sealed class SpectrumPlot : UserControl
{
    public static readonly StyledProperty<PlotFrame?> FrameProperty = AvaloniaProperty.Register<SpectrumPlot, PlotFrame?>(nameof(Frame));
    private static readonly string[] Colors = ["#FFE05A", "#43C8FF"];
    private readonly AvaPlot _plot = new();

    public SpectrumPlot()
    {
        Content = _plot;
        Focusable = true;
        var p = _plot.Plot;
        p.FigureBackground.Color = ScottPlot.Color.FromHex("#0B111B");
        p.DataBackground.Color = ScottPlot.Color.FromHex("#050B10");
        p.Axes.Color(ScottPlot.Color.FromHex("#A5B6CA"));
        p.Grid.MajorLineColor = ScottPlot.Color.FromHex("#294154");
        _plot.UserInputProcessor.IsEnabled = false;          // axes follow the instrument, not the mouse
        _plot.PointerPressed += (_, e) =>
        {
            Focus();
            if (Frame is null) return;
            var at = e.GetPosition(_plot);
            var c = _plot.Plot.GetCoordinates((float)(at.X * _plot.DisplayScale), (float)(at.Y * _plot.DisplayScale));
            Clicked?.Invoke(c.X);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right) { Stepped?.Invoke(e.Key == Key.Left ? -1 : 1); e.Handled = true; }
        };
    }

    public PlotFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public event Action<double>? Clicked;
    public event Action<int>? Stepped;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FrameProperty) Render();
    }

    private void Render()
    {
        var p = _plot.Plot;
        p.Clear();
        if (Frame is { X.Length: > 1 } f)
        {
            for (int c = 0; c < f.Traces.Length; c++)
            {
                var line = p.Add.ScatterLine(f.X, f.Traces[c], ScottPlot.Color.FromHex(Colors[c % 2]));
                line.LineWidth = 1;
                line.LinePattern = c == 0 ? ScottPlot.LinePattern.Solid : ScottPlot.LinePattern.Dashed;
            }
            if (f.MarkerX is { } x) p.Add.VerticalLine(x, 1, ScottPlot.Colors.White);
            p.Axes.SetLimits(f.X[0], f.X[^1], f.Top - 10 * f.PerDiv, f.Top);
            p.YLabel(f.Unit);
            p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            {
                LabelFormatter = f.TimeAxis ? v => $"{v * 1000:0.###} ms" : Units.Hz,
            };
        }
        _plot.Refresh();
    }
}
