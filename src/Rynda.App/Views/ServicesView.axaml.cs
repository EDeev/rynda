using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class ServicesView : UserControl
{
    public ServicesView()
    {
        InitializeComponent();
        this.FindControl<ServerPicker>("SheetPicker")!.Picked += OnPicked;
        // Узкое окно компьютера: герой и плитки друг под другом (стили класса narrow — в разметке)
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < 880);
    }

    ServicesViewModel? Model => DataContext as ServicesViewModel;

    void OnRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServiceRow row }) Model?.Open(row);
    }

    /* Компьютер — меню поверх списка, телефон — лист снизу */
    void OnServerChip(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || sender is not Control chip) return;
        if (model.Session.IsCompact) model.IsServerSheetOpen = true;
        else ServerPicker.Show(chip, model.ServerOptions, model.SelectServer, alignRight: true);
    }

    void OnPicked(object? sender, string code)
    {
        Model?.SelectServer(code);
    }

    void OnCloseSheet(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model) model.IsServerSheetOpen = false;
    }

    void OnScrim(object? sender, PointerPressedEventArgs e) => OnCloseSheet(sender, e);
}
