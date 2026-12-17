using Avalonia.Controls;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class AlertsView : UserControl
{
    public AlertsView() => InitializeComponent();

    AlertsViewModel? Model => DataContext as AlertsViewModel;

    /* Меню сроков заглушки под кнопкой карточки: 1 ч, 4 ч, до утра, сутки */
    void OnMute(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || sender is not Button { DataContext: ActiveAlert alert } button) return;
        var menu = new MenuFlyout();
        foreach (var choice in AlertsViewModel.DurationChoices)
        {
            var item = new MenuItem { Header = choice.Label };
            item.Click += async (_, _) => await model.MuteAsync(alert, choice.Key);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    void OnExtend(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || sender is not Button { DataContext: SilenceRow row } button) return;
        var menu = new MenuFlyout();
        foreach (var (label, hours) in new[] { (Tr("на 1 час"), 1.0), (Tr("на 4 часа"), 4.0), (Tr("на сутки"), 24.0) })
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) => await model.ExtendAsync(row, hours);
            menu.Items.Add(item);
        }
        menu.ShowAt(button);
    }

    async void OnRemove(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && sender is Button { DataContext: SilenceRow row }) await model.RemoveAsync(row);
    }
}
