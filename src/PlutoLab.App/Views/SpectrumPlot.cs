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
    private int _dragging;

    public SpectrumPlot()
    {
        Content = _plot;
        Focusable = true;
        var p = _plot.Plot;
        WaterfallPlot.Style(p);
        _plot.UserInputProcessor.IsEnabled = false;          // axes follow the instrument, not the mouse
        _plot.PointerPressed += (_, e) =>
        {
            Focus();
            if (Frame is null || !e.GetCurrentPoint(_plot).Properties.IsLeftButtonPressed) return;
            var pixel = Pixel(e);
            var hit = Frame.Markers.Where(m => !m.Reference)
                .Select(m => (m, d: Distance(_plot.Plot.GetPixel(new ScottPlot.Coordinates(m.X, Math.Min(m.Y, Frame.Top))), pixel)))
                .Where(t => t.d <= 14 * _plot.DisplayScale)
                .OrderBy(t => t.d).ThenByDescending(t => t.m.Active)
                .Select(t => t.m).FirstOrDefault();
            if (hit is null) { Clicked?.Invoke(Axis(pixel)); return; }
            _dragging = hit.Number;
            e.Pointer.Capture(_plot);
            MarkerSelected?.Invoke(hit.Number);
        };
        _plot.PointerMoved += (_, e) =>
        {
            if (_dragging != 0 && Frame is not null) MarkerDragged?.Invoke(_dragging, Axis(Pixel(e)));
        };
        _plot.PointerReleased += (_, e) => { _dragging = 0; e.Pointer.Capture(null); };
        _plot.PointerCaptureLost += (_, _) => _dragging = 0;
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right) { Stepped?.Invoke(e.Key == Key.Left ? -1 : 1); e.Handled = true; }
        };
    }

    public PlotFrame? Frame { get => GetValue(FrameProperty); set => SetValue(FrameProperty, value); }
    public event Action<double>? Clicked;
    public event Action<int>? Stepped;
    public event Action<int>? MarkerSelected;
    public event Action<int, double>? MarkerDragged;

    private ScottPlot.Pixel Pixel(PointerEventArgs e)
    {
        var at = e.GetPosition(_plot);
        return new((float)(at.X * _plot.DisplayScale), (float)(at.Y * _plot.DisplayScale));
    }

    private static double Distance(ScottPlot.Pixel a, ScottPlot.Pixel b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private double Axis(ScottPlot.Pixel pixel) =>
        Frame is { X.Length: > 1 } f ? Math.Clamp(_plot.Plot.GetCoordinates(pixel).X, f.X[0], f.X[^1]) : 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FrameProperty) Render();
    }

    private static ScottPlot.Color ColorOf(int channel) => ScottPlot.Color.FromHex(Colors[(channel - 1) % Colors.Length]);

    private void DrawMarkers(ScottPlot.Plot p, PlotFrame f)
    {
        if (f.Markers.Length == 0 || f.Points) return;
        double bottom = f.Top - 10 * f.PerDiv, scale = _plot.DisplayScale > 0 ? _plot.DisplayScale : 1;
        var data = p.RenderManager.LastRender.DataRect;
        double width = data.Width > 0 ? data.Width / scale : Math.Max(100, Bounds.Width - 70);
        double height = data.Height > 0 ? data.Height / scale : Math.Max(60, Bounds.Height - 45);
        double perPixelX = (f.X[^1] - f.X[0]) / width, perPixelY = (f.Top - bottom) / height;

        // The active marker is placed first so it gets the best spot.
        var markers = f.Markers.OrderByDescending(m => m.Active).ThenBy(m => m.Number).ToArray();
        var anchors = markers.Select(m =>
        {
            var lines = m.Label.Split('\n');
            return ((m.X - f.X[0]) / perPixelX, (f.Top - Math.Clamp(m.Y, bottom, f.Top)) / perPixelY,
                    lines.Max(l => l.Length) * 6.2 + 6, lines.Length * 14 + 4.0);
        }).ToArray();
        var boxes = LabelLayout.Place(anchors, width, height);

        for (int i = 0; i < markers.Length; i++)
        {
            var m = markers[i];
            var color = ColorOf(m.Channel);
            double y = Math.Clamp(m.Y, bottom, f.Top);       // a level above the screen stays visible at the edge
            if (f.CursorLines && !m.Reference) p.Add.VerticalLine(m.X, 1, color.WithAlpha(.5), ScottPlot.LinePattern.Dotted);
            p.Add.Marker(m.X, y, m.Reference ? ScottPlot.MarkerShape.OpenDiamond : ScottPlot.MarkerShape.FilledDiamond,
                         m.Active ? 15 : 11, color);
            var text = p.Add.Text(m.Label, f.X[0] + boxes[i].X * perPixelX, f.Top - boxes[i].Y * perPixelY);
            text.LabelFontSize = 11;
            text.LabelFontColor = color;
            text.LabelBackgroundColor = ScottPlot.Color.FromHex("#050B10").WithAlpha(.8);
            text.LabelBorderColor = m.Active ? color : ScottPlot.Colors.Transparent;
            text.LabelAlignment = ScottPlot.Alignment.UpperLeft;
        }
    }

    private void Render()
    {
        var p = _plot.Plot;
        p.Clear();
        if (Frame is { X.Length: > 1 } f)
        {
            for (int c = 0; c < f.Traces.Length; c++)
            {
                int channel = f.Channels[c];
                if (f.Points)
                {
                    var dots = p.Add.ScatterPoints(f.X, f.Traces[c], ColorOf(channel));
                    dots.MarkerSize = 3;
                    continue;
                }
                var line = p.Add.ScatterLine(f.X, f.Traces[c], ColorOf(channel));
                line.LineWidth = 1;
                line.LinePattern = channel == 1 ? ScottPlot.LinePattern.Solid : ScottPlot.LinePattern.Dashed;
            }
            DrawMarkers(p, f);
            foreach (var note in f.Notes)
            {
                var text = p.Add.Text(note.Text, note.X, note.Y);
                text.LabelFontSize = 11;
                text.LabelFontColor = ScottPlot.Color.FromHex("#DCE8F5");
                text.LabelBackgroundColor = ScottPlot.Color.FromHex("#050B10").WithAlpha(.8);
            }
            if (f.Points) p.Axes.SetLimits(-f.Top, f.Top, -f.Top, f.Top);     // follows the signal level
            else p.Axes.SetLimits(f.X[0], f.X[^1], f.Top - 10 * f.PerDiv, f.Top);
            p.YLabel(f.Unit);
            p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            {
                LabelFormatter = f.Points ? v => $"{v:0.####}" : f.TimeAxis ? v => $"{v * 1000:0.####} ms" : Units.Hz,
            };
        }
        _plot.Refresh();
    }
}
