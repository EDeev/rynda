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
        this.FindControl<Button>("ExportConfig")!.Click += async (_, _) => await ExportAsync();
        this.FindControl<Button>("OpenSnapshot")!.Click += async (_, _) => await SnapshotDialogs.OpenAsync(this, Snapshots);
    }

    /* rynda.yml: системное окно «Сохранить как» */
    async Task ExportAsync()
    {
        if (DataContext is not SettingsViewModel model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage) return;
        if (await model.ExportAsync() is not { } text) return;
        var file = await storage.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = Tr("Сохранить rynda.yml"), SuggestedFileName = "rynda.yml", DefaultExtension = "yml", ShowOverwritePrompt = true,
        });
        if (file is null) return;
        try
        {
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
        }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or NotSupportedException)
        {
            App.Services.GetRequiredService<ShellViewModel>().ShowToast(Tr($"Файл не сохранился: {e.Message}"));
        }
    }

    static SnapshotService Snapshots => App.Services.GetRequiredService<SnapshotService>();

    void OnApiLostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel model) model.ApplyApiAddressCommand.Execute(null);
    }
}
