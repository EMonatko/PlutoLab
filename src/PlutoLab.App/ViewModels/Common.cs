using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PlutoLab.App.ViewModels;

public sealed class ActionViewModel(string label, Func<Task> run)
{
    public string Label { get; } = label;
    public IAsyncRelayCommand Command { get; } = new AsyncRelayCommand(run);
}

public static class Units
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public static string Hz(double v) => Math.Abs(v) switch
    {
        >= 1e9 => (v / 1e9).ToString("0.######", Inv) + " GHz",
        >= 1e6 => (v / 1e6).ToString("0.######", Inv) + " MHz",
        >= 1e3 => (v / 1e3).ToString("0.###", Inv) + " kHz",
        _ => v.ToString("0.##", Inv) + " Hz",
    };
}
