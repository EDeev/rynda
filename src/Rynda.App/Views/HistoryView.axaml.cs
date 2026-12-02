using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class HistoryView : UserControl
{
    public HistoryView() => InitializeComponent();

    /* Сервер: на компьютере — меню у чипа (поверх списка), на телефоне — лист */
    void OnServer(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not HistoryViewModel model || sender is not Button button) return;
        if (model.Session.IsCompact)
        {
            model.IsServerSheetOpen = true;
            return;
        }
        ServerPicker.Show(button, model.ServerOptions, code => model.PickServerCommand.Execute(code));
    }
}
