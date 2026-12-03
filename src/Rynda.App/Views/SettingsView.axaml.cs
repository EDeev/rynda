using Avalonia.Controls;
using Avalonia.Interactivity;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;

namespace Rynda.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // Адрес API проверяется и сохраняется, когда поле теряет фокус (и по Enter — привязка клавиши в разметке)
        this.FindControl<TextBox>("Api")!.LostFocus += OnApiLostFocus;
        this.FindControl<Button>("SaveSnapshot")!.Click += async (_, _) => await SnapshotDialogs.SaveAsync(this, Snapshots);
        this.FindControl<Button>("OpenSnapshot")!.Click += async (_, _) => await SnapshotDialogs.OpenAsync(this, Snapshots);
    }

    static SnapshotService Snapshots => App.Services.GetRequiredService<SnapshotService>();

    void OnApiLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel model) model.ApplyApiAddressCommand.Execute(null);
    }
}
