using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Устройство в списке: это устройство помечено, остальные можно отозвать */
public sealed record DeviceRow(Guid Id, string Name, string Subtitle, string Icon, bool IsCurrent)
{
    public bool CanRevoke => !IsCurrent;
    public string Title => IsCurrent ? Name + " · это устройство" : Name;
}

/* Настройки. Тема, масштаб и интервал обновления живут в AppSession; переключатели уведомлений и тихие часы пока
   только на устройстве (AppSettings): общих настроек в API ещё нет. */
public sealed partial class SettingsViewModel : ScreenViewModel
{
    readonly ClientOptions options;
    bool loading;

    public SettingsViewModel(AppSession session, IRyndaData data, ClientOptions options) : base(session, data)
    {
        this.options = options;
        session.PropertyChanged += OnSession;
        ReadSettings();
        ApiAddress = options.ApiBase.ToString().TrimEnd('/');
        Refresh();
    }

    public override string Title => "Настройки";

    /* Демо-режим: в настройках — плашка «это демо» и выход ко входу */
    public bool IsDemo => Session.IsDemo;

    [RelayCommand]
    void ExitDemo() => Session.ExitDemo();

    /* Снимок состояния: плашка «это снимок» и возврат к своим данным */
    public bool IsSnapshot => Session.IsSnapshot;
    public string SnapshotBanner => Session.SnapshotTitle is { } title ? $"Это {char.ToLowerInvariant(title[0])}{title[1..]}" : "";

    [RelayCommand]
    void CloseSnapshot() => Session.CloseSnapshot();

    // ----- Внешний вид -----

    public IReadOnlyList<SegItem> Themes { get; } = [new("Система", 0), new("Светлая", 1), new("Тёмная", 2)];
    public IReadOnlyList<SegItem> Scales { get; } = AppSession.Scales.Select(s => new SegItem($"{s} %", s)).ToList();
    public IReadOnlyList<SegItem> Intervals { get; } = AppSession.Intervals
        .Select(s => new SegItem(s < 60 ? $"{s} с" : $"{s / 60} мин", s)).ToList();

    /* Индексы сегментов связаны с сеансом: выбрал — сеанс сохранил и применил */
    public int ThemeIndex
    {
        get => (int)Session.Theme;
        set { if (value >= 0 && value != ThemeIndex) Session.SetTheme((ThemeMode)value); }
    }

    public int ScaleIndex
    {
        get => AppSession.Scales.ToList().IndexOf(Session.Scale);
        set { if (value >= 0 && value != ScaleIndex) Session.SetScale(AppSession.Scales[value]); }
    }

    public int IntervalIndex
    {
        get => AppSession.Intervals.ToList().IndexOf(Session.RefreshSeconds);
        set { if (value >= 0 && value != IntervalIndex) Session.SetRefreshSeconds(AppSession.Intervals[value]); }
    }

    void OnSession(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSession.Theme): OnPropertyChanged(nameof(ThemeIndex)); break;
            case nameof(AppSession.Scale): OnPropertyChanged(nameof(ScaleIndex)); break;
            case nameof(AppSession.RefreshSeconds): OnPropertyChanged(nameof(IntervalIndex)); break;
            case nameof(AppSession.State) or nameof(AppSession.ResponseMs): Refresh(); break;
            case nameof(AppSession.IsDemo): OnPropertyChanged(nameof(IsDemo)); break;
            case nameof(AppSession.IsSnapshot) or nameof(AppSession.SnapshotTitle):
                OnPropertyChanged(nameof(IsSnapshot));
                OnPropertyChanged(nameof(SnapshotBanner));
                break;
        }
    }

    // ----- Уведомления и тихие часы (на устройстве) -----

    [ObservableProperty] public partial bool NotifyDown { get; set; }
    [ObservableProperty] public partial bool NotifySite { get; set; }
    [ObservableProperty] public partial bool NotifyCert { get; set; }
    [ObservableProperty] public partial bool NotifyDisk { get; set; }
    [ObservableProperty] public partial bool NotifySlow { get; set; }
    [ObservableProperty] public partial bool QuietEnabled { get; set; }
    [ObservableProperty] public partial bool QuietSilent { get; set; }

    [ObservableProperty]
    public partial string QuietFrom { get; set; } = NotificationPolicy.DefaultQuietFrom;

    [ObservableProperty]
    public partial string QuietTo { get; set; } = NotificationPolicy.DefaultQuietTo;

    partial void OnNotifyDownChanged(bool value) => Save(s => s with { NotifyDown = value });
    partial void OnNotifySiteChanged(bool value) => Save(s => s with { NotifySite = value });
    partial void OnNotifyCertChanged(bool value) => Save(s => s with { NotifyCert = value });
    partial void OnNotifyDiskChanged(bool value) => Save(s => s with { NotifyDisk = value });
    partial void OnNotifySlowChanged(bool value) => Save(s => s with { NotifySlow = value });
    partial void OnQuietEnabledChanged(bool value) => Save(s => s with { QuietEnabled = value });
    partial void OnQuietSilentChanged(bool value) => Save(s => s with { QuietSilent = value });

    /* Время сохраняется, только когда набрано «ЧЧ:ММ»; пока нет — поле остаётся как есть и не портит настройку */
    partial void OnQuietFromChanged(string value) { if (ValidTime(value)) Save(s => s with { QuietFrom = value }); }
    partial void OnQuietToChanged(string value) { if (ValidTime(value)) Save(s => s with { QuietTo = value }); }

    public static bool ValidTime(string? text) => TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    void ReadSettings()
    {
        loading = true;
        var s = Session.Settings;
        NotifyDown = s.NotifyDown ?? true;
        NotifySite = s.NotifySite ?? true;
        NotifyCert = s.NotifyCert ?? true;
        NotifyDisk = s.NotifyDisk ?? true;
        NotifySlow = s.NotifySlow ?? false;
        QuietEnabled = s.QuietEnabled ?? false;
        QuietSilent = s.QuietSilent ?? false;
        QuietFrom = ValidTime(s.QuietFrom) ? s.QuietFrom! : NotificationPolicy.DefaultQuietFrom;
        QuietTo = ValidTime(s.QuietTo) ? s.QuietTo! : NotificationPolicy.DefaultQuietTo;
        loading = false;
    }

    void Save(Func<AppSettings, AppSettings> change)
    {
        if (!loading) Session.Update(change);
    }

    // ----- Подключение -----

    [ObservableProperty]
    public partial string ApiAddress { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApiHint))]
    public partial string? ApiHint { get; private set; }

    public bool HasApiHint => ApiHint is not null;

    [ObservableProperty]
    public partial string ConnectionDetail { get; private set; } = "";

    [ObservableProperty]
    public partial string ConnectionLabel { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsConnected { get; private set; }

    /* Адрес API: проверяется теми же правилами, что в ClientOptions; новый адрес вступает в силу после перезапуска */
    [RelayCommand]
    void ApplyApiAddress()
    {
        var text = ApiAddress.Trim();
        if (text.TrimEnd('/') == options.ApiBase.ToString().TrimEnd('/')) { ApiHint = null; return; }
        try
        {
            var normalized = ClientOptions.Normalize(new Uri(text, UriKind.Absolute));
            ApiHint = Session.Update(s => s with { ApiBase = normalized.ToString() })
                ? "Адрес сохранён. Он начнёт действовать после перезапуска."
                : Session.SaveProblem;
        }
        catch (Exception e) when (e is ArgumentException or UriFormatException)
        {
            ApiHint = e is UriFormatException ? "Нужен полный адрес, например https://panel.deev.su/rynda/api" : e.Message;
        }
    }

    void Refresh()
    {
        IsConnected = Session.State != ConnectionState.Offline;
        ConnectionLabel = IsConnected ? "Подключено" : "Нет связи";
        ConnectionDetail = IsConnected
            ? Session.ResponseMs is { } ms ? $"Ответ получен за {Math.Max(ms, 1)} мс" : "Ответ получен"
            : Session.UpdatedAt is { } at ? $"Последний ответ был в {Session.TimeText(at)}" : "Ответа ещё не было";
    }

    // ----- Работа без сети -----

    [ObservableProperty]
    public partial string CacheSize { get; private set; } = "";

    [RelayCommand]
    void ClearCache()
    {
        CacheSize = Data.ClearCache() ? Labels.Size(Data.CacheSizeBytes) : CacheSize;
    }

    // ----- Устройства -----

    [ObservableProperty]
    public partial IReadOnlyList<DeviceRow> Devices { get; private set; } = [];

    /* Устройство, для которого ждём подтверждения «Отозвать»; null — вопроса нет */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRevokeOpen), nameof(RevokeQuestion))]
    public partial DeviceRow? RevokeTarget { get; private set; }

    public bool IsRevokeOpen => RevokeTarget is not null;
    public string RevokeQuestion => RevokeTarget is { } d ? $"Отозвать «{d.Name}»?" : "";

    [RelayCommand]
    void AskRevoke(DeviceRow row) => RevokeTarget = row;

    [RelayCommand]
    void CancelRevoke() => RevokeTarget = null;

    public override bool CloseSheet()
    {
        if (RevokeTarget is null) return false;
        RevokeTarget = null;
        return true;
    }

    [RelayCommand]
    async Task Revoke()
    {
        if (RevokeTarget is not { } row) return;
        RevokeTarget = null;
        try
        {
            await Data.RevokeDeviceAsync(row.Id);
            await ReloadAsync();
        }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            ApiHint = e.Message;
        }
    }

    // ----- О приложении -----

    public string Version => $"Версия {AppInfo.Version}";

    [ObservableProperty]
    public partial string Watching { get; private set; } = "";

    protected override async Task LoadAsync(CancellationToken ct)
    {
        CacheSize = Labels.Size(Data.CacheSizeBytes);
        var servers = Data.ServersAsync(ct);
        var services = Data.ServicesAsync(ct);
        var devices = Data.DevicesAsync(ct);
        await Task.WhenAll(servers, services, devices);
        var n = servers.Result.Value.Servers.Count + services.Result.Value.Services.Count + services.Result.Value.Sites.Count;
        Watching = $"Следит за {n} серверами, сервисами и сайтами";
        var at = devices.Result.At;
        Devices = devices.Result.Value.Select(d => Row(d, at)).ToList();
        Refresh();
    }

    static DeviceRow Row(DeviceInfo d, DateTimeOffset now)
    {
        var (platform, icon) = d.Platform switch
        {
            "android" => ("Android", "Phone"),
            "cli" => ("Командная строка", "Terminal"),
            _ => ("Компьютер", "Laptop"),
        };
        var seen = d.LastSeenAt is { } at ? "был в сети " + Labels.Ago(at, now) : "ещё не был в сети";
        return new(d.Id, d.Name, $"{platform} · {seen}", icon, d.Current);
    }
}
