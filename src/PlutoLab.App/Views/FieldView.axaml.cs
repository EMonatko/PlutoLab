using Avalonia.Controls;
using PlutoLab.App.ViewModels;

namespace PlutoLab.App.Views;

public partial class FieldView : UserControl
{
    public FieldView()
    {
        InitializeComponent();
        // Editing starts with the first keystroke or focus, so host refreshes cannot overwrite it.
        Input.GotFocus += (_, _) => { if (DataContext is FieldViewModel f) f.IsEditing = true; };
        Input.LostFocus += (_, _) => { if (DataContext is FieldViewModel f) f.IsEditing = false; };
    }
}
