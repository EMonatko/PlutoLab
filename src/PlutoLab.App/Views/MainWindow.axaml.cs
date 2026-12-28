using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PlutoLab.App.ViewModels;

namespace PlutoLab.App.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(90) };

    public MainWindow()
    {
        InitializeComponent();
        _timer.Tick += async (_, _) => { if (DataContext is ShellViewModel vm) await vm.Refresh(); };
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F11) WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;
            var analyzer = this.GetVisualDescendants().OfType<AnalyzerView>().FirstOrDefault();
            if (e.Key == Key.F9) analyzer?.ToggleControls();
            if (e.Key == Key.F10) { analyzer?.ToggleGraphOnly(); e.Handled = true; }
        };
    }

    /// <summary>Renders the window to a PNG (used for UI evidence).</summary>
    public void Screenshot(string path)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height));
        bitmap.Render(this);
        bitmap.Save(path, new PngBitmapEncoderOptions());
    }
}
