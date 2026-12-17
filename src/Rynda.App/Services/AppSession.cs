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
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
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

    /* Открыт снимок .rynda: данные — из файла, без входа и без API */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdatedText))]
    public partial bool IsSnapshot { get; private set; }

    /* «Снимок от 2 дек, 23:27»; null — снимок не открыт */
    [ObservableProperty]
    public partial string? SnapshotTitle { get; private set; }

    /* Что было открыто при сохранении снимка (раздел, сервер, период): оболочка по нему открывает тот же экран */
    public event EventHandler<SnapshotManifest>? SnapshotOpened;

    /* Закрыли снимок — платформе вернуть вход и связь с API (Android — родной диалог, если входа нет) */
    public event EventHandler? SnapshotClosed;

    /* Вышли из демо — платформе снова показать вход (Android — родной диалог) */
    public event EventHandler? DemoExited;

    /* Источник данных сменился (демо ↔ свои данные, вход отозван): экраны закрывают листы и забывают показанное */
    public event EventHandler? SourceChanged;

    /* Нажали «Войти» на экране «Нужен вход» (Android): платформе показать родной диалог */
    public event EventHandler? SignInRequested;

    /* Сменился адрес сервера: он записан в настройки, приложение собирает службы и экраны заново уже с ним */
    public event EventHandler? ServerChanged;

    /* Сменился язык: экраны собираются заново, а смотреть человек продолжает то же - демо или открытый снимок */
    public event EventHandler? LanguageChanged;

    SnapshotContents? opened;

    public void Continue(AppSession previous)
    {
        if (previous.IsDemo) EnterDemo();
        if (previous.opened is { } snapshot) OpenSnapshot(snapshot);
    }

    public bool UseServer(Uri api, string? pin = null)
    {
        if (!Update(s => s with { ApiBase = api.AbsoluteUri, ApiPin = pin })) return false;
        ServerChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /* Язык: тексты экраны берут при создании, поэтому приложение собирается заново */
    public bool UseLanguage(string language)
    {
        if (!Update(s => s with { Language = language })) return false;
        LanguageChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void RequestSignIn() => SignInRequested?.Invoke(this, EventArgs.Empty);

    /* Номер источника данных: растёт при каждой смене (демо, снимок, вход отозван). Ответ, начатый при прежнем номере,
       к новому источнику не относится и отбрасывается — иначе поздний 401 от API запер бы вход поверх снимка */
    int sourceGeneration;

    public int SourceGeneration => Volatile.Read(ref sourceGeneration);

    /* Экраны помечают себя устаревшими и забывают показанное, навигация — к корню разделов */
    void ChangeSource()
    {
        Interlocked.Increment(ref sourceGeneration);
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
    public string UpdatedText => UpdatedAt is not { } at ? Tr("загрузка…")
        : IsSnapshot ? Tr($"снимок от {TimeText(at)}")
        : $"{(State == ConnectionState.Offline ? Tr("данные от") : Tr("обновлено в"))} {TimeText(at)}";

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
        if (!IsDemo && !IsSnapshot && !account.IsSignedIn)
        {
            NeedsSignIn = true;
            OfflineReason = Tr("Войдите, чтобы увидеть данные.");
            State = ConnectionState.Offline;
            Refreshed?.Invoke(this, EventArgs.Empty);
            return;
        }
        NeedsSignIn = false;
        var generation = SourceGeneration;
        var sequence = Interlocked.Increment(ref refreshSequence);
        Interlocked.Increment(ref refreshing);
        IsRefreshing = true;
        var started = time.GetTimestamp();
        try
        {
            var servers = await Try(Data.ServersAsync());
            var alerts = await Try(Data.AlertsAsync());
            /* Пока шёл запрос, источник сменился (открыли снимок, демо): результат чужой — ни ошибка, ни данные не применяются */
            if (generation != SourceGeneration) return;
            /* Обновления идут вперекрышку: более старое, закончившись позже, не затирает результат более нового */
            if (!Claim(sequence)) return;
            if (servers.Error is PasswordChangeRequiredException || alerts.Error is PasswordChangeRequiredException)
            {
                RequirePasswordChange();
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
            IsRefreshing = Interlocked.Decrement(ref refreshing) > 0;
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
    }

    int refreshing;
    int refreshSequence;
    int appliedSequence;
    readonly object claimLock = new();

    /* Результат обновления с номером sequence применяется, только если новее уже применённого */
    bool Claim(int sequence)
    {
        lock (claimLock)
        {
            if (sequence < appliedSequence) return false;
            appliedSequence = sequence;
            return true;
        }
    }

    /* Вход есть, но пароль временный: API требует сменить его (из обновления или из любого другого запроса) */
    public void RequirePasswordChange()
    {
        MustChangePassword = true;
        NeedsSignIn = true;
        OfflineReason = Tr("Смените временный пароль.");
        State = ConnectionState.Offline;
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
            OfflineReason = replies.Select(r => r.Reason).FirstOrDefault(r => r is not null) ?? error?.Message ?? Tr("Нет связи с API.");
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
        OfflineReason = null;                // «Войдите, чтобы увидеть данные» больше не так: данные уже загружаются
        State = ConnectionState.Online;
        SignedIn?.Invoke(this, EventArgs.Empty);
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /* Вход отозван или больше не действует: сохранённые на устройстве данные стираются — без нового входа их не прочитать,
       даже без сети (иначе каталог с адресами админок оставался бы доступен) */
    public void ForgetSignIn()
    {
        string? problem = null;
        if (!IsDemo && !IsSnapshot)
        {
            Data.ClearCache();
            problem = account.ForgetToken();
        }
        IsLocked = true;
        NeedsSignIn = true;
        ChangeSource();
        OfflineReason = problem is null ? Tr("Вход больше не действует. Войдите заново.") : Tr($"Вход больше не действует. Войдите заново. {problem}");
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

    /* Открыть снимок .rynda: источник данных — файл (в демо тоже, поверх), вход не нужен. Раздел, сервер и период из
       манифеста восстанавливает оболочка по событию SnapshotOpened */
    public void OpenSnapshot(SnapshotContents snapshot)
    {
        if (Data is not SwitchableRyndaData data) throw new InvalidOperationException(Tr("Снимок открывается только через переключатель данных"));
        data.Snapshot = SnapshotFiles.Open(snapshot);
        opened = snapshot;
        IsSnapshot = true;
        SnapshotTitle = Tr("Снимок от ") + SnapshotTime(snapshot.Manifest.CreatedAt);
        IsLocked = false;
        NeedsSignIn = false;
        MustChangePassword = false;
        ChangeSource();
        SnapshotOpened?.Invoke(this, snapshot.Manifest);
        _ = RefreshCommand.ExecuteAsync(null);
    }

    /* «Закрыть снимок»: обратно к своим данным (демо — к демо, нет входа — ко входу) */
    public void CloseSnapshot()
    {
        if (!IsSnapshot) return;
        if (Data is SwitchableRyndaData data) data.Snapshot = null;
        opened = null;
        IsSnapshot = false;
        SnapshotTitle = null;
        NeedsSignIn = !IsDemo && !account.IsSignedIn;
        ChangeSource();
        SnapshotClosed?.Invoke(this, EventArgs.Empty);
        _ = RefreshCommand.ExecuteAsync(null);
    }

    static string[] Months => [Tr("янв"), Tr("фев"), Tr("мар"), Tr("апр"), Tr("мая"), Tr("июн"), Tr("июл"), Tr("авг"), Tr("сен"), Tr("окт"), Tr("ноя"), Tr("дек")];

    /* «2 дек, 23:27» — по часам устройства */
    string SnapshotTime(DateTimeOffset at)
    {
        var local = TimeZoneInfo.ConvertTime(at, time.LocalTimeZone);
        return $"{local.Day} {Months[local.Month - 1]}, {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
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
        if (!Intervals.Contains(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds), Tr("Допустимо 15, 30, 60 или 300 секунд"));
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
        if (IsActive && !IsRefreshing && !NeedsSignIn && !IsSnapshot) _ = RefreshCommand.ExecuteAsync(null);
    });

    // ---------- масштаб и прочие настройки ----------

    public void SetScale(int percent)
    {
        if (!Scales.Contains(percent)) throw new ArgumentOutOfRangeException(nameof(percent), Tr("Допустимо 90, 100, 110 или 125 %"));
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
            SaveProblem = Tr($"Настройки не сохранились: {e.Message}");
            return false;
        }
    }

    public void Dispose() => timer.Dispose();
}
