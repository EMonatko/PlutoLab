using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PlutoLab.App.ViewModels;

namespace PlutoLab.App.Views;

public partial class GeneratorView : UserControl
{
    public GeneratorView() => InitializeComponent();

    private async void ImportClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChannelViewModel channel } || TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "IQ waveform: one \"i,q\" row per sample, full scale ±1" });
        if (files.Count == 0) return;
        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        await channel.Import(reader);
    }
}
