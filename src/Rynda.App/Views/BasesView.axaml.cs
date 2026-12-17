using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class BasesView : UserControl
{
    public BasesView() => InitializeComponent();

    void OnRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BaseRow row }) (DataContext as BasesViewModel)?.Open(row);
    }
}
