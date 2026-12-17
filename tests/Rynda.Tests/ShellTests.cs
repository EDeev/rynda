using Microsoft.Extensions.DependencyInjection;
using Rynda.App;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Основа интерфейса: образцы данных, состояние приложения (AppSession), навигация и оболочка — без окна и сети */
public sealed class ShellTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-shell-{Guid.NewGuid():N}");

    static string DataDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Нет docs/design/karman/data");
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static FixtureRyndaData Fixture(FixtureState state = FixtureState.Ok) => new(DataDirectory(), state);

    AppSession Session(IRyndaData data, IAccount? account = null, TimeProvider? time = null) =>
        new(data, account ?? new FixtureAccount(), new SettingsStore(directory), time ?? new UtcTime(), a => a());

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    /* Время в UTC — чтобы «обновлено в ЧЧ:ММ» не зависело от пояса машины */
    sealed class UtcTime : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /* Таймер, которым управляет тест: помнит последний период и умеет «тикнуть» */
    sealed class ManualTime : TimeProvider
    {
        public readonly List<TimeSpan> Periods = [];
        TimerCallback? callback;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = callback;
            Periods.Add(period);
            return new Fake(this);
        }
        public void Tick() => callback!(null);
        sealed class Fake(ManualTime owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) { owner.Periods.Add(period); return true; }
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class CountingData(IRyndaData inner) : IRyndaData
    {
        public int ServersCalls;
        public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) { ServersCalls++; return inner.ServersAsync(ct); }
        public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => inner.ServicesAsync(ct);
        public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => inner.CertsAsync(ct);
        public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) => inner.SeriesAsync(server, metric, range, ct);
        public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => inner.AlertsAsync(ct);
        public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => inner.AlertHistoryAsync(days, ct);
        public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => inner.AlertRulesAsync(ct);
        public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => inner.SilencesAsync(ct);
        public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => inner.CatalogAsync(ct);
        public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) => inner.IncidentsAsync(filter, ct);
        public Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) => inner.IncidentAsync(id, ct);
        public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => inner.DevicesAsync(ct);
        public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default) => inner.CreateSilenceAsync(request, ct);
        public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default) => inner.ExtendSilenceAsync(id, hours, reason, ct);
        public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default) => inner.RemoveSilenceAsync(id, ct);
        public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => inner.RevokeDeviceAsync(id, ct);
        public long CacheSizeBytes => inner.CacheSizeBytes;
        public bool ClearCache() => inner.ClearCache();
    }

    sealed class FailingData(Exception error) : IRyndaData
    {
        Task<T> Fail<T>() => Task.FromException<T>(error);
        public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) => Fail<Reply<ServersResponse>>();
        public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => Fail<Reply<ServicesResponse>>();
        public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => Fail<Reply<IReadOnlyList<CertInfo>>>();
        public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) => Fail<Reply<SeriesResponse>>();
        public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => Fail<Reply<AlertsResponse>>();
        public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => Fail<Reply<AlertHistoryResponse>>();
        public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => Fail<Reply<AlertRulesResponse>>();
        public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => Fail<Reply<IReadOnlyList<AlertSilence>>>();
        public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => Fail<Reply<CatalogResponse>>();
        public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) => Fail<Reply<IncidentsResponse>>();
        public Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) => Fail<Reply<IncidentDetailResponse>>();
        public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => Fail<Reply<IReadOnlyList<DeviceInfo>>>();
        public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default) => Fail<int>();
        public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default) => Fail<int>();
        public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default) => Fail<int>();
        public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => Fail<int>();
        public long CacheSizeBytes => 0;
        public bool ClearCache() => false;
    }

    // ---------- FixtureRyndaData ----------

    [Fact]
    public async Task Fixture_ok_gives_live_data_with_time_from_the_file()
    {
        var servers = await Fixture().ServersAsync(ct: Ct);

        Assert.True(servers.IsLive);
        Assert.Null(servers.OfflineReason);
        Assert.Equal(6, servers.Value.Servers.Count);
        Assert.All(servers.Value.Servers, s => Assert.True(s.Online));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 20, 27, 44, TimeSpan.Zero).Date, servers.At.UtcDateTime.Date);
    }

    [Fact]
    public async Task Fixture_bad_has_silent_sgp_full_disk_and_two_alerts()
    {
        var data = Fixture(FixtureState.Bad);

        var servers = (await data.ServersAsync(ct: Ct)).Value.Servers;
        var alerts = (await data.AlertsAsync(ct: Ct)).Value;

        Assert.False(servers.Single(s => s.Id == "sgp").Online);
        Assert.Equal(91, servers.Single(s => s.Id == "dorm").Disk);
        Assert.Equal(2, alerts.Firing.Count);
    }

    [Fact]
    public async Task Fixture_offline_gives_cached_answers_with_reason()
    {
        var data = Fixture(FixtureState.Offline);

        var servers = await data.ServersAsync(ct: Ct);
        var certs = await data.CertsAsync(ct: Ct);

        Assert.Equal(DataOrigin.Cache, servers.Origin);
        Assert.False(string.IsNullOrEmpty(servers.OfflineReason));
        Assert.Equal(DataOrigin.Cache, certs.Origin);
        Assert.NotEmpty(certs.Value);
    }

    [Fact]
    public async Task Fixture_reads_every_kind_of_data()
    {
        var data = Fixture();

        Assert.NotEmpty((await data.ServicesAsync(ct: Ct)).Value.Services);
        Assert.NotEmpty((await data.CatalogAsync(ct: Ct)).Value.Items);
        Assert.NotEmpty((await data.AlertHistoryAsync(30, ct: Ct)).Value.Events);
        Assert.NotEmpty((await data.AlertRulesAsync(ct: Ct)).Value.Rules);
        Assert.NotEmpty((await data.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Day, ct: Ct)).Value.Points);
        var incidents = (await data.IncidentsAsync(ct: Ct)).Value.Incidents;
        Assert.NotEmpty(incidents);
        Assert.Equal(incidents[0].Id, (await data.IncidentAsync(incidents[0].Id, ct: Ct)).Value.Incident.Id);
        Assert.NotEmpty((await data.DevicesAsync(ct: Ct)).Value);
    }

    [Fact]
    public async Task Fixture_filters_incidents_and_rejects_bad_server_code()
    {
        var data = Fixture();

        var dorm = (await data.IncidentsAsync(new IncidentFilter(Server: "dorm"), ct: Ct)).Value.Incidents;

        Assert.NotEmpty(dorm);
        Assert.All(dorm, i => Assert.Equal("dorm", i.Server));
        await Assert.ThrowsAsync<ArgumentException>(() => data.SeriesAsync("../x", ChartMetric.Cpu, ChartRange.Day, ct: Ct));
    }

    // ---------- AppSession ----------

    [Fact]
    public async Task Refresh_with_fresh_data_is_online_and_tells_when()
    {
        using var session = Session(Fixture());
        var refreshed = 0;
        session.Refreshed += (_, _) => refreshed++;

        await session.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(ConnectionState.Online, session.State);
        Assert.Equal("обновлено в 20:27", session.UpdatedText);
        Assert.Equal(0, session.AlertCount);
        Assert.Null(session.ProblemText);
        Assert.Equal(1, refreshed);
    }

    [Fact]
    public async Task Refresh_with_failure_shows_problem_and_alert_count()
    {
        using var session = Session(Fixture(FixtureState.Bad));

        await session.RefreshAsync();

        Assert.Equal(ConnectionState.Problem, session.State);
        Assert.Equal(2, session.AlertCount);
        Assert.Contains("не отвечает", session.ProblemText);
    }

    [Fact]
    public async Task Refresh_without_connection_shows_saved_data_from_its_time()
    {
        using var session = Session(Fixture(FixtureState.Offline));

        await session.RefreshAsync();

        Assert.Equal(ConnectionState.Offline, session.State);
        Assert.True(session.IsOffline);
        Assert.Equal("данные от 20:27", session.UpdatedText);
        Assert.False(string.IsNullOrEmpty(session.OfflineReason));
    }

    [Fact]
    public async Task Refresh_when_api_is_down_and_nothing_saved_is_offline_with_reason()
    {
        using var session = Session(new FailingData(new ApiUnavailableException("Сервер не отвечает")));

        await session.RefreshAsync();

        Assert.Equal(ConnectionState.Offline, session.State);
        Assert.Equal("Сервер не отвечает", session.OfflineReason);
        Assert.Equal("загрузка…", session.UpdatedText);
    }

    [Fact]
    public async Task Refresh_asks_to_sign_in_when_token_is_rejected_or_missing()
    {
        using var rejected = Session(new FailingData(new SignInRequiredException("token_invalid", "Вход больше не действует")));
        await rejected.RefreshAsync();
        Assert.True(rejected.NeedsSignIn);

        var counting = new CountingData(Fixture());
        using var unsigned = Session(counting, new FixtureAccount(signedIn: false));
        Assert.True(unsigned.NeedsSignIn);
        await unsigned.RefreshAsync();
        Assert.Equal(0, counting.ServersCalls);
    }

    [Fact]
    public async Task Temporary_password_is_reported_for_the_second_login_step()
    {
        using var session = Session(new FailingData(new PasswordChangeRequiredException("Смените пароль")));

        await session.RefreshAsync();

        Assert.True(session.MustChangePassword);
        Assert.True(session.NeedsSignIn);
    }

    [Fact]
    public void Refresh_interval_defaults_to_30_seconds_and_is_remembered()
    {
        using (var first = Session(Fixture()))
        {
            Assert.Equal(30, first.RefreshSeconds);
            first.SetRefreshSeconds(300);
            Assert.Throws<ArgumentOutOfRangeException>(() => first.SetRefreshSeconds(7));
            first.SetTheme(ThemeMode.Dark);
        }
        using var second = Session(Fixture());
        Assert.Equal(300, second.RefreshSeconds);
        Assert.Equal(ThemeMode.Dark, second.Theme);
    }

    [Fact]
    public async Task Auto_refresh_ticks_only_while_the_app_is_active()
    {
        var time = new ManualTime();
        var counting = new CountingData(Fixture());
        using var session = Session(counting, time: time);

        session.Start();
        await Task.Delay(100, Ct);   // стартовое обновление
        var afterStart = counting.ServersCalls;
        Assert.Equal(TimeSpan.FromSeconds(30), time.Periods[^1]);

        session.SetActive(false);   // окно свернули — опрос стоит
        Assert.Equal(Timeout.InfiniteTimeSpan, time.Periods[^1]);
        time.Tick();
        await Task.Delay(100, Ct);
        Assert.Equal(afterStart, counting.ServersCalls);

        session.SetRefreshSeconds(60);
        Assert.Equal(Timeout.InfiniteTimeSpan, time.Periods[^1]);   // в фоне интервал не включается
        session.SetActive(true);
        Assert.Equal(TimeSpan.FromSeconds(60), time.Periods[^1]);
        time.Tick();
        await Task.Delay(100, Ct);
        Assert.True(counting.ServersCalls > afterStart);
    }

    // ---------- Navigator ----------

    [Fact]
    public void Navigator_keeps_a_stack_per_section_and_goes_back()
    {
        var nav = new Navigator();
        object servers = new(), services = new(), detail = new();
        nav.SetRoot(Section.Servers, servers);
        nav.SetRoot(Section.Services, services);

        nav.Push(detail);
        Assert.Same(detail, nav.Page);
        Assert.True(nav.CanGoBack);
        Assert.Equal(NavigationKind.Forward, nav.LastKind);

        nav.Select(Section.Services);
        Assert.Same(services, nav.Page);
        Assert.Equal(NavigationKind.Switch, nav.LastKind);

        nav.Select(Section.Servers);
        Assert.Same(detail, nav.Page);   // стек раздела сохранился
        Assert.True(nav.Pop());
        Assert.Same(servers, nav.Page);
        Assert.Equal(NavigationKind.Back, nav.LastKind);
        Assert.False(nav.Pop());
    }

    [Fact]
    public void Selecting_the_current_section_returns_to_its_root()
    {
        var nav = new Navigator();
        object root = new();
        nav.SetRoot(Section.Servers, root);
        nav.Push(new object());
        nav.Push(new object());

        nav.Select(Section.Servers);

        Assert.Same(root, nav.Page);
        Assert.False(nav.CanGoBack);
    }

    // ---------- Оболочка ----------

    ServiceProvider Services(FixtureState state = FixtureState.Ok, bool signedIn = true) =>
        App.App.BuildServices(new SettingsStore(directory), s =>
        {
            s.AddSingleton<IRyndaData>(Fixture(state));
            s.AddSingleton<IAccount>(new FixtureAccount(signedIn));
        });

    [Fact]
    public void Shell_has_seven_sections_five_on_phone_and_starts_on_servers()
    {
        using var services = Services();

        var shell = services.GetRequiredService<ShellViewModel>();

        Assert.Equal(["Серверы", "Сервисы", "Сайты", "Базы", "Алерты", "История", "Настройки"], shell.Items.Select(i => i.Title));
        Assert.DoesNotContain(shell.PhoneItems, i => i.Section == Section.Services);
        Assert.Equal(Section.Settings, shell.RailBottom.Section);
        Assert.IsType<ServersViewModel>(shell.Page);
        Assert.True(shell.Items.Single(i => i.Section == Section.Servers).IsSelected);
    }

    [Fact]
    public void Shell_switches_layout_by_width_and_sections_by_command()
    {
        using var services = Services();
        var shell = services.GetRequiredService<ShellViewModel>();

        shell.SetWidth(600);
        Assert.True(shell.IsPhone);
        Assert.True(shell.Session.IsCompact);
        shell.SetWidth(ShellViewModel.PhoneWidth);
        Assert.False(shell.IsPhone);

        shell.SelectSection(Section.Alerts);
        Assert.IsType<AlertsViewModel>(shell.Page);
        Assert.Equal(NavigationKind.Switch, shell.PageKind);
        Assert.True(shell.Items.Single(i => i.Section == Section.Alerts).IsSelected);
        Assert.False(shell.Items.Single(i => i.Section == Section.Servers).IsSelected);
    }

    [Fact]
    public void Shell_back_closes_help_then_pops_a_pushed_page()
    {
        using var services = Services();
        var shell = services.GetRequiredService<ShellViewModel>();
        var detail = services.GetRequiredService<SitesViewModel>();

        shell.Session.Navigator.Push(detail);
        shell.IsHelpOpen = true;

        shell.Back();
        Assert.False(shell.IsHelpOpen);
        Assert.Same(detail, shell.Page);
        Assert.True(shell.CanGoBack);

        shell.Back();
        Assert.IsType<ServersViewModel>(shell.Page);
        Assert.False(shell.CanGoBack);
        Assert.Equal(NavigationKind.Back, shell.PageKind);
    }

    [Fact]
    public async Task Alerts_badge_follows_the_session()
    {
        using var services = Services(FixtureState.Bad);
        var shell = services.GetRequiredService<ShellViewModel>();

        await shell.Session.RefreshAsync();

        var alerts = shell.Items.Single(i => i.Section == Section.Alerts);
        Assert.Equal(2, alerts.Badge);
        Assert.True(alerts.HasBadge);
    }

    [Fact]
    public void Login_screen_shows_only_when_signed_out()
    {
        using var signedIn = Services();
        Assert.False(signedIn.GetRequiredService<ShellViewModel>().ShowLogin);

        using var signedOut = Services(signedIn: false);
        Assert.True(signedOut.GetRequiredService<ShellViewModel>().ShowLogin);
    }

    [Fact]
    public async Task Login_goes_to_the_second_step_for_a_temporary_password()
    {
        var account = new ScriptedAccount();
        using var session = Session(Fixture(), account);
        var login = new LoginViewModel(account, session);
        login.Password = "temp";

        await login.SubmitCommand.ExecuteAsync(null);
        Assert.True(login.MustChange);
        Assert.False(login.SubmitCommand.CanExecute(null));   // нового пароля ещё нет

        login.NewPassword = "постоянный";
        await login.SubmitCommand.ExecuteAsync(null);

        Assert.False(login.MustChange);
        Assert.Equal(("temp", "постоянный"), account.Changed);
        Assert.False(session.NeedsSignIn);
    }

    [Fact]
    public async Task First_start_asks_for_the_server_then_restarts_with_it()
    {
        using var session = new AppSession(Fixture(), new ScriptedAccount(), new SettingsStore(directory), post: a => a());
        var changed = 0;
        session.ServerChanged += (_, _) => changed++;
        var login = new LoginViewModel(new ScriptedAccount(), session, new ClientOptions(), text =>
            text == "rynda.test" ? Task.FromResult(new FoundServer(new Uri("https://rynda.test/rynda/api/"))) : Task.FromException<FoundServer>(new ApiUnavailableException("не отвечает")));

        Assert.True(login.AskAddress);
        Assert.False(login.SubmitCommand.CanExecute(null));
        login.Address = "other.test";
        await login.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("не отвечает", login.Error);
        Assert.Equal(0, changed);

        login.Address = "rynda.test";
        await login.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(1, changed);
        var saved = new SettingsStore(directory).Load().Settings;
        Assert.Equal("https://rynda.test/rynda/api/", saved.ApiBase);

        var next = new LoginViewModel(new ScriptedAccount(), session, saved.ToClientOptions(), _ => Task.FromResult(new FoundServer(new Uri(saved.ApiBase!))));
        Assert.False(next.AskAddress);
        Assert.Equal("rynda.test", next.Server);
        next.ChangeAddressCommand.Execute(null);
        Assert.True(next.AskAddress);
        await next.SubmitCommand.ExecuteAsync(null);   // тот же адрес - просто назад к паролю
        Assert.False(next.AskAddress);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Login_shows_api_error_in_words()
    {
        var account = new ScriptedAccount { Fail = new ApiException(401, "bad_password", "Неверный пароль") };
        using var session = Session(Fixture(), account);
        var login = new LoginViewModel(account, session) { Password = "x" };

        await login.SubmitCommand.ExecuteAsync(null);

        Assert.Equal("Неверный пароль", login.Error);
        Assert.True(login.HasError);
        Assert.False(login.IsBusy);
    }

    sealed class ScriptedAccount : IAccount
    {
        public Exception? Fail;
        public (string, string)? Changed;
        public bool IsSignedIn { get; private set; } = true;
        public Task<SignInResult> SignInAsync(string password, CancellationToken ct = default) =>
            Fail is { } e ? Task.FromException<SignInResult>(e) : Task.FromResult(new SignInResult(MustChangePassword: password == "temp"));
        public Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default)
        {
            Changed = (current, @new);
            return Task.CompletedTask;
        }
        public Task SignOutAsync(CancellationToken ct = default) { IsSignedIn = false; return Task.CompletedTask; }
    }

    // ---------- Уровни и память значений ----------

    [Fact]
    public void Levels_follow_core_thresholds()
    {
        Assert.Equal(Level.Bad, Levels.Disk(Thresholds.Disk));
        Assert.Equal(Level.Bad, Levels.Disk(91));
        Assert.Equal(Level.Warn, Levels.Disk(80));
        Assert.Equal(Level.Ok, Levels.Disk(50));
        Assert.Equal(Level.None, Levels.Disk(null));
        Assert.Equal(Level.Bad, Levels.Ram(Thresholds.Ram));
        Assert.Equal(Level.Warn, Levels.Cpu(80));
        Assert.Equal(Level.Bad, Levels.Swap(Thresholds.Swap));
    }

    [Fact]
    public void Value_memory_keeps_the_last_value_per_key()
    {
        ValueMemory.Clear();
        Assert.Null(ValueMemory.Get("dorm:cpu"));

        ValueMemory.Set("dorm:cpu", 42);
        ValueMemory.Set(null, 5);   // без ключа память не ведётся

        Assert.Equal(42, ValueMemory.Get("dorm:cpu"));
        Assert.Null(ValueMemory.Get(null));
        ValueMemory.Clear();
    }
}
