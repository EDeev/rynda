using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class AddSheetView : UserControl
{
    public AddSheetView()
    {
        InitializeComponent();
        Focusable = true;
        /* Esc и системная «Назад» Android (она приходит сюда той же клавишей) - на шаг назад, а не сразу закрыть лист */
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Escape or Key.BrowserBack && Model?.CloseOrBack() == true) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    AddViewModel? watched;

    /* Итог проверки или ошибка появились ниже видимого - прокрутить к ним: кнопки стоят сразу под итогом */
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (watched is not null) watched.PropertyChanged -= OnModel;
        watched = Model;
        if (watched is not null) watched.PropertyChanged += OnModel;
    }

    void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AddViewModel.Steps) && watched?.Steps.Count > 0 || e.PropertyName == nameof(AddViewModel.Error) && watched?.HasError == true)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Buttons.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
    }

    AddViewModel? Model => DataContext as AddViewModel;

    void OnKind(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: KindTile tile } || Model is not { } m) return;
        m.PickCommand.Execute(tile);
        /* На компьютере сразу можно печатать; на телефоне клавиатура закрыла бы половину листа до того, как его прочли */
        if (!m.Session.IsCompact) Avalonia.Threading.Dispatcher.UIThread.Post(() => AddressBox.Focus(), Avalonia.Threading.DispatcherPriority.Background);
    }

    void OnPreset(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string preset }) Model?.PresetCommand.Execute(preset);
    }

    void OnGroup(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: string group } && Model is { } m) m.Group = group;
    }

    void OnMore(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } m) return;
        m.IsMoreOpen = !m.IsMoreOpen;
        MoreArrow.RenderTransform = m.IsMoreOpen ? new RotateTransform(90) : null;
    }

    /* Enter: сначала проверить, потом добавить */
    void OnEnter(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Model is not { } m) return;
        System.Windows.Input.ICommand next = m.IsLink || m.IsEditing || m.IsChecked ? m.SaveCommand : m.CheckCommand;
        if (next.CanExecute(null)) next.Execute(null);
        HideKeyboard();
        e.Handled = true;
    }

    /* На телефоне клавиатура закрывает итог проверки: убрать её вместе с фокусом поля */
    void HideKeyboard()
    {
        if (Model?.Session.IsCompact == true) this.Focus();
    }

    void OnAction(object? sender, RoutedEventArgs e) => HideKeyboard();

    async void OnCopy(object? sender, RoutedEventArgs e) => await CopyAsync(AddViewModel.InstallCommand, CopyText);

    async void OnCopyUser(object? sender, RoutedEventArgs e)
    {
        if (Model is { } m) await CopyAsync(m.UserCommand, CopyUserText);
    }

    async Task CopyAsync(string text, TextBlock label)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        label.Text = Tr("Скопировано");
        await Task.Delay(2000);
        label.Text = Tr("Скопировать");
    }
}
