using Avalonia.Platform.Storage;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Снимок состояния для окна: сохранить то, что открыто, в файл .rynda и открыть файл обратно (в том числе без сети).
   Выбор файла — у вида (системный диалог), здесь — работа с файлом и возврат на тот же экран при открытии. Сообщения
   человеку (Notice) показывает оболочка. */
public sealed class SnapshotService
{
    readonly AppSession session;
    readonly IRyndaData data;
    readonly TimeProvider time;
    bool busy;

    public SnapshotService(AppSession session, IRyndaData data, TimeProvider? time = null)
    {
        this.session = session;
        this.data = data;
        this.time = time ?? TimeProvider.System;
        session.SnapshotOpened += (_, manifest) => Restore(manifest);
    }

    /* Короткое сообщение для человека (сохранено, не получилось) */
    public event Action<string>? Notice;

    /* Имя файла по умолчанию: rynda-2026-12-02-2327 (расширение добавит диалог) */
    public string SuggestedName() => "rynda-" + TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).ToString("yyyy-MM-dd-HHmm");

    /* Что сейчас открыто: раздел (из «Настроек» — тот, что был до них), открытый сервер и период его графиков */
    public (string Section, string? Server, ChartRange Range) Capture()
    {
        var nav = session.Navigator;
        var section = nav.Current == Section.Settings ? nav.LastContent : nav.Current;
        if (section == Section.Servers && nav.Top(Section.Servers) is ServerViewModel server)
            return (SnapshotFiles.SectionName(section), server.ServerId, server.Range);
        return (SnapshotFiles.SectionName(section), null, ChartRange.Day);
    }

    /* Собрать снимок и записать в файл. Сначала целиком в памяти: сорвётся сбор — файл не тронут. Источник данных
       фиксируется в начале: если за время сбора его сменили (открыли снимок или демо), сохранение отменяется,
       смешанный архив не пишется */
    public Task SaveAsync(IStorageFile file, CancellationToken ct = default) =>
        SaveAsync(file.Name, file.TryGetLocalPath(), file.OpenWriteAsync, ct);

    /* То же без привязки к типу файла Avalonia: имя, локальный путь (null — хранилище без пути) и открытие потока записи */
    public async Task SaveAsync(string name, string? localPath, Func<Task<Stream>> openWrite, CancellationToken ct = default)
    {
        if (busy) return;
        busy = true;
        using var changed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        EventHandler onChanged = (_, _) => changed.Cancel();
        var generation = session.SourceGeneration;
        session.SourceChanged += onChanged;
        try
        {
            var (section, server, range) = Capture();
            var source = data is SwitchableRyndaData switchable ? switchable.Current : data;
            using var buffer = new MemoryStream();
            var warning = await SnapshotFiles.SaveAsync(source, buffer, section, server, range, time, changed.Token);
            if (generation != session.SourceGeneration) throw new OperationCanceledException();
            await WriteAsync(localPath, openWrite, buffer.ToArray(), changed.Token);
            Notice?.Invoke(warning is { Length: > 0 }
                ? Tr($"Снимок сохранён: {name}. Без: {warning}")
                : Tr($"Снимок сохранён: {name}"));
        }
        catch (OperationCanceledException) when (generation != session.SourceGeneration)
        {
            Notice?.Invoke(Tr("Снимок не сохранён: за это время сменился источник данных. Повторите."));
        }
        catch (OperationCanceledException) { }
        catch (SignInRequiredException) when (generation == session.SourceGeneration)
        {
            session.ForgetSignIn();
            Notice?.Invoke(Tr("Снимок не сохранён: вход больше не действует."));
        }
        catch (PasswordChangeRequiredException) when (generation == session.SourceGeneration)
        {
            session.RequirePasswordChange();
            Notice?.Invoke(Tr("Снимок не сохранён: смените временный пароль."));
        }
        /* Поздняя ошибка прежнего источника (его уже сменили) — как отменённое сохранение: сеанс не трогаем */
        catch (Exception e) when (e is SignInRequiredException or PasswordChangeRequiredException)
        {
            Notice?.Invoke(Tr("Снимок не сохранён: за это время сменился источник данных. Повторите."));
        }
        catch (Exception e) when (e is SnapshotException or ApiException or ApiUnavailableException or TokenStoreException
                                      or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Notice?.Invoke(Tr($"Снимок не сохранён: {e.Message}"));
        }
        finally
        {
            session.SourceChanged -= onChanged;
            busy = false;
        }
    }

    /* Локальный файл — через временный и атомарную замену; хранилище без пути (Android, SAF) — одним куском: старое
       содержимое не обрезается заранее, поток подрезается после записи нового */
    static async Task WriteAsync(string? localPath, Func<Task<Stream>> openWrite, byte[] bytes, CancellationToken ct)
    {
        if (localPath is { Length: > 0 })
        {
            SnapshotArchive.WriteFileAtomic(localPath, output => output.Write(bytes));
            return;
        }
        var started = false;   // поток открыт: провайдер мог уже обрезать старое содержимое
        try
        {
            await using var output = await openWrite();
            started = true;
            await output.WriteAsync(bytes, ct);
            await output.FlushAsync(ct);
            if (output.CanSeek) output.SetLength(bytes.Length);
        }
        catch (Exception e) when (started && e is IOException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException)
        {
            throw new IOException(Tr($"{e.Message} Файл мог остаться неполным — сохраните снимок ещё раз."), e);
        }
    }

    /* Открыть снимок из выбранного файла */
    public async Task OpenAsync(IStorageFile file, CancellationToken ct = default)
    {
        try
        {
            await using var input = await file.OpenReadAsync();
            Open(input, file.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Notice?.Invoke(Tr($"Снимок не открыт: {e.Message}"));
        }
    }

    /* Открыть снимок по пути (аргумент командной строки при запуске) */
    public void OpenPath(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            Open(input, Path.GetFileName(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Notice?.Invoke(Tr($"Снимок не открыт: {e.Message}"));
        }
    }

    void Open(Stream input, string name)
    {
        SnapshotContents contents;
        try { contents = SnapshotArchive.Read(input); }
        catch (Exception e) when (e is SnapshotException or InvalidDataException or System.Text.Json.JsonException)
        {
            Notice?.Invoke(Tr($"Не удалось открыть «{name}»: {e.Message}"));
            return;
        }
        session.OpenSnapshot(contents);
    }

    /* Вернуться на экран, с которого снимок сохранён: раздел и, если был открыт сервер, его экран с тем же периодом */
    void Restore(SnapshotManifest manifest)
    {
        var nav = session.Navigator;
        var section = SnapshotFiles.ParseSection(manifest.Section);
        nav.Select(section);
        if (section != Section.Servers || manifest.Server is not { } id) return;
        if (nav.Root(Section.Servers) is not ServersViewModel servers) return;
        var page = servers.OpenServer(id);
        var index = SnapshotArchive.Ranges.ToList().IndexOf(manifest.Range);
        if (index >= 0) page.PeriodIndex = index;
    }
}
