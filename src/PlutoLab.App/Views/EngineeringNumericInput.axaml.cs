using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PlutoLab.App.ViewModels;

namespace PlutoLab.App.Views;

public partial class EngineeringNumericInput : UserControl
{
    public EngineeringNumericInput()
    {
        InitializeComponent();
        // Tunnelling, so the arrow keys step the value before the text box uses them to move the caret.
        Input.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not EngineeringInputViewModel vm) return;
            var command = e.Key switch
            {
                Key.Enter => vm.ApplyCommand,
                Key.Up => vm.IncrementCommand,
                Key.Down => (System.Windows.Input.ICommand)vm.DecrementCommand,
                Key.Escape => vm.CancelCommand,
                _ => null,
            };
            if (command is null) return;
            command.Execute(null);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // The wheel changes a value only in the focused box, so scrolling the page cannot retune by accident.
        Input.PointerWheelChanged += (_, e) =>
        {
            if (!Input.IsFocused || DataContext is not EngineeringInputViewModel vm || e.Delta.Y == 0) return;
            if (e.Delta.Y > 0) vm.IncrementCommand.Execute(null); else vm.DecrementCommand.Execute(null);
            e.Handled = true;
        };
    }
}
