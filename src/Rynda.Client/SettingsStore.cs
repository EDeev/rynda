using System.Text.Json;

namespace Rynda.Client;

/* Настройки устройства (#16; что именно настраивается — #23). Пока — адрес API. Хранятся файлом settings.json в папке
   данных приложения: на ноутбуке ~/.local/share/Rynda, на телефоне — личная папка приложения. Общие для всех устройств
   настройки (тема, тихие часы) поедут через API (docs/api-design.md, /settings) — здесь только своё для устройства. */
public sealed record AppSettings
{
    public string? ApiBase { get; init; }
    /* Отпечаток ключа этого сервера, если сертификат у него свой: приходит вместе с кодом подключения */
    public string? ApiPin { get; init; }

    /* Постоянный идентификатор установки — для входа (повторный вход той же установки заменяет прежнюю запись
       устройства). У окна и у командной строки — свои: вход из rynda не выкидывает окно на том же компьютере */
    public Guid? InstallationId { get; init; }
    public Guid? CliInstallationId { get; init; }

    /* Интерфейс окна и телефона: как часто обновлять данные (секунды: 15, 30, 60, 300; не задано — 30) и тема
       («light», «dark»; не задана — как в системе) */
    public int? RefreshSeconds { get; init; }
    public string? Theme { get; init; }

    /* Язык окна, телефона и командной строки: "ru" или "en"; не задан - русский */
    public string? Language { get; init; }

    /* Масштаб интерфейса, % (90, 100, 110, 125; не задан — 100) */
    public int? Scale { get; init; }

    /* Уведомления и тихие часы. Пока хранятся только на устройстве (общих настроек в API ещё нет); не задано — включено,
       кроме тихих часов. Время — «ЧЧ:ММ» */
    public bool? NotifyDown { get; init; }
    public bool? NotifySite { get; init; }
    public bool? NotifyCert { get; init; }
    public bool? NotifyDisk { get; init; }
    public bool? NotifySlow { get; init; }
    public bool? QuietEnabled { get; init; }
    public string? QuietFrom { get; init; }
    public string? QuietTo { get; init; }
    public bool? QuietSilent { get; init; }

    /* Адрес из настроек; не задан — ClientOptions.IsSet = false. Неверный адрес в файле не роняет приложение, но и не
       подменяется молча: ошибку показывает Load */
    public ClientOptions ToClientOptions() =>
        ApiBase is null ? new ClientOptions() : new ClientOptions { ApiBase = new Uri(ApiBase), Pin = ApiPin };
}

public sealed class SettingsStore(string directory)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static SettingsStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Rynda"));

    public string FilePath => Path.Combine(directory, "settings.json");

    /* Файл есть, а прочитать его не вышло — сохранять поверх нельзя: в нём настоящие настройки, а у нас — умолчания */
    bool unreadable;

    /* Никогда не бросает: Load вызывается при запуске, и любая беда с файлом (нет прав, занят, испорчен, не отложился)
       оборачивается настройками по умолчанию и словами «почему» для человека, а не приложением, которое не открывается.
       Испорченный файл откладывается рядом (settings.json.broken-<время>) — настройки не теряются молча */
    public (AppSettings Settings, string? Problem) Load()
    {
        unreadable = false;   // каждая загрузка решает заново: файл могли починить
        if (!File.Exists(FilePath)) return (WithKnownServer(new AppSettings()), null);
        string text;
        try
        {
            text = File.ReadAllText(FilePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            /* Прочитать нельзя — файл не трогаем: беда может быть временной (занят), а настройки в нём целы */
            unreadable = true;
            return (new AppSettings(), Tr($"Настройки не прочитались ({e.Message}) — работаю с настройками по умолчанию. Файл: {FilePath}"));
        }
        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(text) ?? new AppSettings();
            _ = s.ToClientOptions();   // проверить адрес сразу, а не при первом запросе
            return (WithKnownServer(s), null);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or UriFormatException)
        {
            return (new AppSettings(), Tr($"Настройки сброшены: файл испорчен ({e.Message}). {KeepAside()}"));
        }
    }

    /* Адрес в настройках не записан, а вход на этом устройстве есть - адрес берётся из него. Вход в API на своём компьютере
       (разработка) уступает входу на сервер */
    AppSettings WithKnownServer(AppSettings s)
    {
        if (s.ApiBase is not null || FileTokenStore.SavedApis(directory).OrderBy(a => a.IsLoopback).FirstOrDefault() is not { } api) return s;
        var known = s with { ApiBase = api.AbsoluteUri };
        /* Записать сразу: после выхода файла входа уже не будет. Не вышло - в следующий раз */
        try { Save(known); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return known;
    }

    /* Испорченный файл — в сторону (settings.json.broken-<время>), чтобы следующий запуск не спотыкался о него снова;
       не вышло (нет прав на папку) — оставляем на месте и говорим об этом */
    string KeepAside()
    {
        var kept = $"{FilePath}.broken-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
        try
        {
            File.Move(FilePath, kept);
            return Tr($"Прежний файл сохранён: {kept}");
        }
        catch (FileNotFoundException)
        {
            /* Два запуска сразу: другой успел отложить файл первым — он цел, просто уже не здесь */
            return Tr("Прежний файл уже отложен рядом (settings.json.broken-…) другим запуском Rynda");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unreadable = true;   // испорченный файл остался на месте — затирать его сохранением тоже нельзя
            return Tr($"Прежний файл отложить не удалось ({e.Message}), он остался: {FilePath}");
        }
    }

    /* Через временный файл: оборвавшаяся запись (сел телефон) не оставит полупустой settings.json.
       Если при запуске файл не прочитался, сохранение отказывает словами, а не затирает его умолчаниями */
    public void Save(AppSettings settings)
    {
        if (unreadable)
            throw new InvalidOperationException(
                Tr($"Настройки при запуске не прочитались — сохранение затёрло бы их. Проверьте файл {FilePath} и перезапустите Rynda"));
        Directory.CreateDirectory(directory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
