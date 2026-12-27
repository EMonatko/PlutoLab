using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PlutoLab.App.ViewModels;

/// <summary>A value with a unit. Sent on Enter only; Escape restores the host's value.</summary>
public sealed partial class FieldViewModel : ObservableObject
{
    private readonly Func<string, Task> _apply;
    private string _hostValue = "";
    [ObservableProperty] private string _text = "";

    public FieldViewModel(string label, Func<string, Task> apply) { Label = label; _apply = apply; }

    public string Label { get; }
    public bool IsEditing { get; set; }

    /// <summary>Host refresh. Never overwrites what the user is typing.</summary>
    public void Update(string hostValue)
    {
        _hostValue = hostValue;
        if (!IsEditing) Text = hostValue;
    }

    [RelayCommand]
    private async Task Apply()
    {
        var input = Text.Trim();
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (separator != ".") input = input.Replace(separator, ".");
        if (input.Length == 0) return;
        IsEditing = false;
        await _apply(input);
    }

    [RelayCommand]
    private void Cancel() { IsEditing = false; Text = _hostValue; }
}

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
    public static string Number(double v) => v.ToString("0.##", Inv);
}
