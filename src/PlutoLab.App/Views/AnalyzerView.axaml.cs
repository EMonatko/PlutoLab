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
        Export.Click += async (_, _) => await Save((DataContext as AnalyzerViewModel)?.ToCsv(), "plutosa");
        ExportWaterfall.Click += async (_, _) => await Save((DataContext as AnalyzerViewModel)?.Waterfall.ToCsv(), "waterfall");
        ClearWaterfall.Click += (_, _) => (DataContext as AnalyzerViewModel)?.Waterfall.Clear();
        WaterfallChannel.SelectionChanged += (_, _) =>
        {
            if (DataContext is AnalyzerViewModel vm) vm.Waterfall.Channel = WaterfallChannel.SelectedIndex + 1;
        };
        SidebarToggle.IsCheckedChanged += (_, _) => Sidebar.IsVisible = SidebarToggle.IsChecked == true;
        DataContextChanged += (_, _) =>
        {
            if (DataContext is AnalyzerViewModel vm) vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(AnalyzerViewModel.ShowPlot) or nameof(AnalyzerViewModel.ShowWaterfall)) Arrange(vm);
            };
        };
    }

    public void ToggleControls() => SidebarToggle.IsChecked = SidebarToggle.IsChecked != true;

    /// <summary>Graph only: hides the controls, the marker table and the readouts.</summary>
    public void ToggleGraphOnly()
    {
        bool only = MarkerTable.Parent is Control { IsVisible: true };
        ((Control)MarkerTable.Parent!).IsVisible = !only;
        SidebarToggle.IsChecked = !only;
    }

    /// <summary>A hidden graph gives its row away; both visible share it and the splitter moves the border.</summary>
    private void Arrange(AnalyzerViewModel vm)
    {
        Graphs.RowDefinitions[0].Height = vm.ShowPlot ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Splitter.IsVisible = vm.ShowPlot && vm.ShowWaterfall;
        Graphs.RowDefinitions[2].Height = vm.ShowWaterfall ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private async Task Save(string? csv, string name)
    {
        if (string.IsNullOrEmpty(csv) || TopLevel.GetTopLevel(this) is not { } top) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.csv", DefaultExtension = "csv",
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(csv);
    }
}
