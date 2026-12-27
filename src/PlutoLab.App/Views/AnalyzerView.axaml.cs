using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PlutoLab.App.ViewModels;

namespace PlutoLab.App.Views;

public partial class AnalyzerView : UserControl
{
    public AnalyzerView()
    {
        InitializeComponent();
        Plot.Clicked += x => (DataContext as AnalyzerViewModel)?.PlaceMarker(x);
        Plot.MarkerSelected += n => (DataContext as AnalyzerViewModel)?.Select(n);
        Plot.MarkerDragged += (n, x) => (DataContext as AnalyzerViewModel)?.DragMarker(n, x);
        Plot.Stepped += d => (DataContext as AnalyzerViewModel)?.StepMarker(d);
        Export.Click += async (_, _) =>
        {
            if (DataContext is not AnalyzerViewModel vm || TopLevel.GetTopLevel(this) is not { } top) return;
            var csv = vm.ToCsv();
            if (csv.Length == 0) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = $"plutosa-{DateTime.Now:yyyyMMdd-HHmmss}.csv", DefaultExtension = "csv",
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(csv);
        };
    }
}
