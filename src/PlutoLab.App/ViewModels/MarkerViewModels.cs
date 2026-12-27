using CommunityToolkit.Mvvm.ComponentModel;

namespace PlutoLab.App.ViewModels;

/// <summary>A diamond on a trace, in axis coordinates, with its label.</summary>
public sealed record PlotMarker(int Number, int Channel, double X, double Y, string Label, bool Active, bool Reference);

/// <summary>One row of the marker table.</summary>
public sealed partial class MarkerRowViewModel(int number, Action<int, bool> show) : ObservableObject
{
    public int Number { get; } = number;
    public string Name => $"M{Number}";
    [ObservableProperty] private string _trace = "";
    [ObservableProperty] private string _frequency = "";
    [ObservableProperty] private string _level = "";
    [ObservableProperty] private string _delta = "";
    [ObservableProperty] private bool _isShown = true;
    partial void OnIsShownChanged(bool value) => show(Number, value);
}
