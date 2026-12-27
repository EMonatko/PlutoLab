using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

/// <summary>
/// One numeric parameter. The host's value is held in canonical units; what the user types is a request
/// that stays visibly unapplied until Enter, and is checked against the limits before it is sent.
/// </summary>
public sealed partial class EngineeringInputViewModel : ObservableObject
{
    private readonly Func<double, Task> _apply;
    private double _value, _host;
    private Limits _limits = new(double.MinValue, double.MaxValue, 0, 1);
    private bool _writing, _unitChosen, _received;

    [ObservableProperty] private string _text = "";
    [ObservableProperty] private string _selectedUnit;
    [ObservableProperty] private string _limitsText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _hasError;
    [ObservableProperty] private bool _isAuto;

    public EngineeringInputViewModel(string label, string tooltip, Quantity quantity, Func<double, Task> apply, string? autoLabel = null)
    {
        (Label, Tooltip, Quantity, AutoLabel, _apply) = (label, tooltip, quantity, autoLabel, apply);
        UnitNames = Engineering.Units(quantity).Select(u => u.Symbol).ToArray();
        _selectedUnit = Engineering.Best(quantity, 0).Symbol;
    }

    public string Label { get; }
    public string Tooltip { get; }
    public Quantity Quantity { get; }
    public IReadOnlyList<string> UnitNames { get; }
    public bool HasUnitChoice => UnitNames.Count > 1;
    public string SingleUnit => UnitNames[0];
    /// <summary>"Auto", "Off" or "Zero span": the explicit form of a zero value. Null when there is none.</summary>
    public string? AutoLabel { get; }
    public bool HasAuto => AutoLabel is not null;
    public bool IsManual => !IsAuto;
    /// <summary>Value used when the selector is switched back to manual.</summary>
    public double ManualDefault { get; set; }
    public double Value => _host;
    /// <summary>True while the box holds something that has not been sent.</summary>
    public bool IsEditing { get; private set; }

    private EngUnit Unit => Engineering.Units(Quantity).First(u => u.Symbol == SelectedUnit);

    /// <summary>Host refresh. Never overwrites what the user is typing.</summary>
    public void Update(double value, Limits limits, string applied = "")
    {
        bool changed = !_received || value != _host || limits != _limits;
        (_host, _limits, _received) = (value, limits, true);
        LimitsText = $"{Engineering.Display(Quantity, limits.Min)} … {Engineering.Display(Quantity, limits.Max)}";
        if (IsEditing) return;
        Status = applied;
        HasError = false;
        if (!changed) return;
        _value = value;
        Show();
    }

    private void Show()
    {
        _writing = true;
        IsAuto = HasAuto && _value == 0;
        if (!_unitChosen && !IsAuto) SelectedUnit = Engineering.Best(Quantity, _value).Symbol;
        Text = IsAuto ? "" : Engineering.Number(_value, Unit);
        _writing = false;
    }

    partial void OnTextChanged(string value)
    {
        if (_writing) return;
        IsEditing = true;
        var error = Parse(out _, out _);
        HasError = error is not null;
        Status = error ?? "Not applied: Enter applies, Esc reverts";
    }

    partial void OnSelectedUnitChanged(string? oldValue, string newValue)
    {
        if (_writing || newValue is null) return;
        _unitChosen = true;
        if (IsEditing) OnTextChanged(Text);     // a typed number now means the new unit
        else Show();                            // the same value, converted
    }

    partial void OnIsAutoChanged(bool value)
    {
        OnPropertyChanged(nameof(IsManual));
        if (_writing) return;
        IsEditing = false;
        _ = Send(value ? 0 : _limits.Clamp(ManualDefault));
    }

    /// <summary>Returns the reason the typed text cannot be applied, or null.</summary>
    private string? Parse(out double canonical, out EngUnit unit)
    {
        var input = Text.Trim();
        var separator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        if (separator != ".") input = input.Replace(separator, ".");
        if (!Engineering.TryParse(Quantity, input, Unit, out canonical, out unit))
            return $"Not a number with a unit of {string.Join(", ", UnitNames)}";
        return _limits.Contains(canonical) ? null : $"Outside {LimitsText}";
    }

    private async Task Send(double canonical)
    {
        _value = canonical;
        Show();
        Status = "";
        HasError = false;
        await _apply(canonical);
    }

    [RelayCommand]
    private Task Apply()
    {
        if (!IsEditing) return Task.CompletedTask;
        var error = Parse(out var canonical, out var unit);
        if (error is not null) { HasError = true; Status = error; return Task.CompletedTask; }
        _writing = true;
        if (unit.Symbol != SelectedUnit) { SelectedUnit = unit.Symbol; _unitChosen = true; }
        _writing = false;
        IsEditing = false;
        return Send(_limits.Round(canonical));
    }

    [RelayCommand]
    private void Cancel()
    {
        IsEditing = false;
        HasError = false;
        Status = "";
        _value = _host;
        Show();
    }

    [RelayCommand] private Task Increment() => Nudge(1);
    [RelayCommand] private Task Decrement() => Nudge(-1);

    private Task Nudge(int direction)
    {
        if (IsAuto) return Task.CompletedTask;
        double from = IsEditing && Parse(out var typed, out _) is null ? typed : _value;
        IsEditing = false;
        return Send(_limits.Clamp(from + direction * _limits.Step));
    }
}
