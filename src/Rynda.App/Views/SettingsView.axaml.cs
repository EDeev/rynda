using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // Адрес API проверяется и сохраняется, когда поле теряет фокус (и по Enter — привязка клавиши в разметке)
        this.FindControl<TextBox>("Api")!.LostFocus += OnApiLostFocus;
    }

    void OnApiLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel model) model.ApplyApiAddressCommand.Execute(null);
    }
}
