using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Тема: как в системе или принудительно */
public enum ThemeMode { System, Light, Dark }

/* Состояние всего приложения — одно на окно или телефон (синглтон). Здесь: связь («В сети» / «Есть сбой» /
   «Нет связи»), время последнего обновления, число алертов, единая команда «Обновить» и автообновление.
   Экраны подписываются на Refreshed и перечитывают свои данные; опрашивать сами по таймеру им не нужно. */
public sealed partial class AppSession : ObservableObject, IDisposable
{
    /* Допустимые интервалы автообновления, секунды; по умолчанию 30 */
    public static readonly IReadOnlyList<int> Intervals = [15, 30, 60, 300];

    /* Допустимый масштаб интерфейса, %; по умолчанию 100 */
    public static readonly IReadOnlyList<int> Scales = [90, 100, 110, 125];
    public const int DefaultInterval = 30;

    readonly IAccount account;
    readonly SettingsStore? settings;
    readonly TimeProvider time;
    readonly Action<Action> post;
    readonly ITimer timer;
    AppSettings current;
    bool started;

    /* post — как вернуться в поток интерфейса из таймера (в тестах — сразу вызвать) */
    public AppSession(IRyndaData data, IAccount account, SettingsStore? settings = null, TimeProvider? time = null,
        Action<Action>? post = null)
    {
        Data = data;
        this.account = account;
        this.settings = settings;
        this.time = time ?? TimeProvider.System;
        this.post = post ?? (a => Avalonia.Threading.Dispatcher.UIThread.Post(a));
        current = settings?.Load().Settings ?? new AppSettings();
        RefreshSeconds = Intervals.Contains(current.RefreshSeconds ?? 0) ? current.RefreshSeconds!.Value : DefaultInterval;
        Scale = Scales.Contains(current.Scale ?? 0) ? current.Scale!.Value : 100;
        Theme = current.Theme switch { "light" => ThemeMode.Light, "dark" => ThemeMode.Dark, _ => ThemeMode.System };
        NeedsSignIn = !account.IsSignedIn;
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        timer = this.time.CreateTimer(_ => post_Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public IRyndaData Data { get; }
    public Navigator Navigator { get; } = new();

    /* Одна команда обновления на всё приложение: логотип и клавиши R и F5 */
    public IAsyncRelayCommand RefreshCommand { get; }

    /* Данные обновились (успешно или нет): экран, который сейчас виден, перечитывает свои */
    public event EventHandler? Refreshed;

    /* Вошли в аккаунт (окном или родным диалогом Android) */
    public event EventHandler? SignedIn;

    [ObservableProperty]
    public partial ConnectionState State { get; private set; }

    /* Когда получены показанные данные (у сохранённых — когда были получены) */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdatedText))]
    public partial DateTimeOffset? UpdatedAt { get; private set; }

    /* Число активных алертов — бейдж на «Алертах» */
    [ObservableProperty]
    public partial int AlertCount { get; private set; }

    /* «Сингапур: не отвечает, Домашний сервер: диск 91%» — что не так, коротко; null — всё хорошо */
    [ObservableProperty]
    public partial string? ProblemText { get; private set; }

    /* Почему нет связи, словами для человека */
    [ObservableProperty]
    public partial string? OfflineReason { get; private set; }

    [ObservableProperty]
    public partial bool IsRefreshing { get; private set; }

    /* Нужен вход (токена нет или он больше не действует) */
    [ObservableProperty]
    public partial bool NeedsSignIn { get; private set; }

    /* Демо-режим: данные — встроенный снимок, без входа и без API */
    [ObservableProperty]
    public partial bool IsDemo { get; private set; }

    /* Вышли из демо — платформе снова показать вход (Android — родной диалог) */
    public event EventHandler? DemoExited;

    /* Источник данных сменился (демо ↔ свои данные, вход отозван): экраны закрывают листы и забывают показанное */
    public event EventHandler? SourceChanged;

    /* Нажали «Войти» на экране «Нужен вход» (Android): платформе показать родной диалог */
    public event EventHandler? SignInRequested;

    public void RequestSignIn() => SignInRequested?.Invoke(this, EventArgs.Empty);

    /* Экраны помечают себя устаревшими и забывают показанное, навигация — к корню разделов */
    void ChangeSource()
    {
        SourceChanged?.Invoke(this, EventArgs.Empty);
        Navigator.Reset();
    }

    /* Вход отклонён явно: вход отозван или в родном диалоге нажали «Позже» — Android закрывает содержимое экраном «Нужен вход».
       Отдельно от NeedsSignIn: при запуске токен подхватывается не сразу, и экран не должен мелькать */
    [ObservableProperty]
    public partial bool IsLocked { get; private set; }

    public void Lock()
    {
        IsLocked = true;
        NeedsSignIn = true;
    }

    /* Вход есть, но пароль временный: API требует его сменить */
    [ObservableProperty]
    public partial bool MustChangePassword { get; private set; }

    /* Телефонная раскладка (окно уже 720 px или Android): её выставляет оболочка */
    [ObservableProperty]
    public partial bool IsCompact { get; set; }

    /* Приложение на виду: свёрнутое окно или приложение в фоне не опрашивает API */
    [ObservableProperty]
    public partial bool IsActive { get; private set; } = true;

    [ObservableProperty]
    public partial int RefreshSeconds { get; private set; }

    [ObservableProperty]
    public partial ThemeMode Theme { get; private set; }

    /* Масштаб интерфейса, % — оболочка растягивает содержимое по нему */
    [ObservableProperty]
    public partial int Scale { get; private set; }

    /* За сколько миллисекунд пришёл последний ответ API; null — ещё не измеряли или связи нет */
    [ObservableProperty]
    public partial int? ResponseMs { get; private set; }

    /* Настройки устройства как есть (уведомления, тихие часы и т.п. читают отсюда) */
    public AppSettings Settings => current;

    public bool IsOffline => State == ConnectionState.Offline;

    /* «обновлено в 23:27» или, если связи нет, «данные от 23:27» */
    public string UpdatedText => UpdatedAt is not { } at ? "загрузка…"
        : $"{(State == ConnectionState.Offline ? "данные от" : "обновлено в")} {TimeText(at)}";

    public string TimeText(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);

    partial void OnStateChanged(ConnectionState value)
    {
        OnPropertyChanged(nameof(IsOffline));
        OnPropertyChanged(nameof(UpdatedText));
    }

    // ---------- обновление ----------

    public async Task RefreshAsync()
    {
        if (!IsDemo && !account.IsSignedIn)
        {
            NeedsSignIn = true;
            OfflineReason = "Войдите, чтобы увидеть данные.";
            State = ConnectionState.Offline;
            Refreshed?.Invoke(this, EventArgs.Empty);
            return;
        }
        NeedsSignIn = false;
        IsRefreshing = true;
        var started = time.GetTimestamp();
        try
        {
            var servers = await Try(Data.ServersAsync());
            var alerts = await Try(Data.AlertsAsync());
            if (servers.Error is PasswordChangeRequiredException || alerts.Error is PasswordChangeRequiredException)
            {
                MustChangePassword = true;
                NeedsSignIn = true;
                OfflineReason = "Смените временный пароль.";
                State = ConnectionState.Offline;
                return;
            }
            if (servers.Error is SignInRequiredException || alerts.Error is SignInRequiredException)
            {
                ForgetSignIn();
                return;
            }
            Apply(servers.Value, alerts.Value, servers.Error ?? alerts.Error);
            ResponseMs = State == ConnectionState.Offline ? null : (int)time.GetElapsedTime(started).TotalMilliseconds;
        }
        finally
        {
            IsRefreshing = false;
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
    }

    static async Task<(T? Value, Exception? Error)> Try<T>(Task<T> task) where T : class
    {
        try { return (await task, null); }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            return (null, e);
        }
    }

    void Apply(Reply<ServersResponse>? servers, Reply<AlertsResponse>? alerts, Exception? error)
    {
        var replies = new List<(bool Live, DateTimeOffset At, string? Reason)>();
        if (servers is not null) replies.Add((servers.IsLive, servers.At, servers.OfflineReason));
        if (alerts is not null) replies.Add((alerts.IsLive, alerts.At, alerts.OfflineReason));

        var offline = replies.Count == 0 || replies.Any(r => !r.Live) || error is not null;
        if (offline)
        {
            // Нет связи: показываем сохранённое «от» самого раннего из ответов; нет ничего — время не трогаем
            if (replies.Count > 0) UpdatedAt = replies.Min(r => r.At);
            OfflineReason = replies.Select(r => r.Reason).FirstOrDefault(r => r is not null) ?? error?.Message ?? "Нет связи с API.";
        }
        else
        {
            UpdatedAt = replies.Max(r => r.At);
            OfflineReason = null;
        }

        AlertCount = alerts?.Value.Firing.Count ?? 0;
        var problems = servers?.Value.Servers.Where(s => !s.Healthy)
            .Select(s => $"{s.Title}: {s.Problems[0]}").ToList() ?? [];
        if (problems.Count == 0 && alerts is not null)
            problems = alerts.Value.Firing.Select(a => a.Summary).ToList();
        ProblemText = problems.Count == 0 ? null : string.Join(", ", problems.Take(2));

        State = offline ? ConnectionState.Offline
            : AlertCount > 0 || problems.Count > 0 ? ConnectionState.Problem : ConnectionState.Online;
        OnPropertyChanged(nameof(UpdatedText));
    }

    /* Вошли (окно: после экрана входа; Android: после родного диалога) — сразу обновиться */
    public void NotifySignedIn()
    {
        IsLocked = false;
        NeedsSignIn = false;
        MustChangePassword = false;
        SignedIn?.Invoke(this, EventArgs.Empty);
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /* Вход отозван или больше не действует: сохранённые на устройстве данные стираются — без нового входа их не прочитать,
       даже без сети (иначе каталог с адресами админок оставался бы доступен) */
    public void ForgetSignIn()
    {
        string? problem = null;
        if (!IsDemo)
        {
            Data.ClearCache();
            problem = account.ForgetToken();
        }
        IsLocked = true;
        NeedsSignIn = true;
        ChangeSource();
        OfflineReason = problem is null ? "Вход больше не действует. Войдите заново." : $"Вход больше не действует. Войдите заново. {problem}";
        State = ConnectionState.Offline;
    }

    /* «Посмотреть демо» на экране входа: показать приложение на встроенном снимке данных */
    public void EnterDemo()
    {
        if (Data is SwitchableRyndaData data) data.IsDemo = true;
        IsDemo = true;
        IsLocked = false;
        NeedsSignIn = false;
        MustChangePassword = false;
        ChangeSource();
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /* «Выйти из демо» в настройках: обратно ко входу (или к своим данным, если вход уже есть) */
    public void ExitDemo()
    {
        if (!IsDemo) return;
        if (Data is SwitchableRyndaData data) data.IsDemo = false;
        IsDemo = false;
        ChangeSource();
        DemoExited?.Invoke(this, EventArgs.Empty);
        _ = RefreshCommand.ExecuteAsync(null);
    }

    // ---------- автообновление ----------

    /* Запустить автообновление (приложение вызывает один раз после создания окна) */
    public void Start()
    {
        started = true;
        Reschedule();
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /* Окно свернули или приложение ушло в фон — опрос стоит; вернулись — сразу обновиться, если данные давно не свежие */
    public void SetActive(bool active)
    {
        if (IsActive == active) return;
        IsActive = active;
        if (!started) return;
        Reschedule();
        if (active && !NeedsSignIn && UpdatedAt is { } at && time.GetUtcNow() - at > TimeSpan.FromSeconds(RefreshSeconds))
            _ = RefreshCommand.ExecuteAsync(null);
    }

    public void SetRefreshSeconds(int seconds)
    {
        if (!Intervals.Contains(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds), "Допустимо 15, 30, 60 или 300 секунд");
        RefreshSeconds = seconds;
        Save(c => c with { RefreshSeconds = seconds });
        Reschedule();
    }

    void Reschedule()
    {
        var every = IsActive && started ? TimeSpan.FromSeconds(RefreshSeconds) : Timeout.InfiniteTimeSpan;
        timer.Change(every, every);
    }

    void post_Tick() => post(() =>
    {
        if (IsActive && !IsRefreshing && !NeedsSignIn) _ = RefreshCommand.ExecuteAsync(null);
    });

    // ---------- масштаб и прочие настройки ----------

    public void SetScale(int percent)
    {
        if (!Scales.Contains(percent)) throw new ArgumentOutOfRangeException(nameof(percent), "Допустимо 90, 100, 110 или 125 %");
        Scale = percent;
        Save(c => c with { Scale = percent });
    }

    /* Изменить и сохранить настройки устройства (переключатели уведомлений, тихие часы, адрес API) */
    /* false — на диск не записалось (причина — в SaveProblem); в памяти изменение действует до перезапуска */
    public bool Update(Func<AppSettings, AppSettings> change) => Save(change);

    // ---------- тема ----------

    public void SetTheme(ThemeMode mode)
    {
        Theme = mode;
        Save(c => c with { Theme = mode switch { ThemeMode.Light => "light", ThemeMode.Dark => "dark", _ => null } });
    }

    /* Почему настройки не записались на диск; null — записались */
    [ObservableProperty]
    public partial string? SaveProblem { get; private set; }

    /* Изменение — поверх свежего файла: настройки пишет не только сеанс (вход сохраняет идентификатор установки),
       и старый снимок затёр бы чужое. Файл не прочитался — опираемся на то, что в памяти */
    readonly List<Func<AppSettings, AppSettings>> unsaved = [];   // изменения, которые ещё не легли в файл

    bool Save(Func<AppSettings, AppSettings> change)
    {
        unsaved.Add(change);
        var fresh = settings?.Load() is { Problem: null } loaded ? loaded.Settings : current;
        // Поверх свежего файла — все ещё не записанные изменения по порядку: прошлая неудачная запись не теряется
        current = unsaved.Aggregate(fresh, (s, c) => c(s));
        try
        {
            settings?.Save(current);
            unsaved.Clear();
            SaveProblem = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SaveProblem = $"Настройки не сохранились: {e.Message}";
            return false;
        }
    }

    public void Dispose() => timer.Dispose();
}
