using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rynda.App.Services;
using Rynda.Client;

namespace Rynda.App.Views;

/* Системные окна выбора файла для снимка (на компьютере и на телефоне — через StorageProvider) */
public static class SnapshotDialogs
{
    static FilePickerFileType FileType => new(Tr("Снимок Rynda")) { Patterns = ["*" + SnapshotArchive.Extension] };

    public static async Task SaveAsync(Visual anchor, SnapshotService snapshots)
    {
        if (TopLevel.GetTopLevel(anchor)?.StorageProvider is not { CanSave: true } storage) return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Tr("Сохранить снимок"),
            SuggestedFileName = snapshots.SuggestedName(),
            DefaultExtension = SnapshotArchive.Extension.TrimStart('.'),
            FileTypeChoices = [FileType],
            ShowOverwritePrompt = true,
        });
        if (file is not null) await snapshots.SaveAsync(file);
    }

    public static async Task OpenAsync(Visual anchor, SnapshotService snapshots)
    {
        if (TopLevel.GetTopLevel(anchor)?.StorageProvider is not { CanOpen: true } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Tr("Открыть снимок"),
            AllowMultiple = false,
            FileTypeFilter = [FileType],
        });
        if (files.Count == 1) await snapshots.OpenAsync(files[0]);
    }
}
