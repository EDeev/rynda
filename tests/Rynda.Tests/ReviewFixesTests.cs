using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Находки ревью 02.12.2026: три состояния инцидента, пропуски наблюдения, фильтр по подтверждению, «Назад» для листа,
   подписи графика по исходному ряду, сохранение настроек поверх файла, стирание данных при отозванном входе */
public sealed class ReviewFixesTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-fixes-{Guid.NewGuid():N}");

    static string DataDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Нет docs/design/karman/data");
    }

    static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    static IncidentSummary Incident(long id, string state, DateTimeOffset start, DateTimeOffset? resolved = null,
        DateTimeOffset? confirmed = null, DateTimeOffset? seen = null) =>
        new(id, $"Сбой {id}", "spb", null, start, resolved, state, null, 0, confirmed, seen);

    /* Образцы данных макета, но инциденты — свои */
    sealed class IncidentData(IRyndaData inner, IReadOnlyList<IncidentSummary> incidents, IReadOnlyList<IncidentGap>? gaps = null) : IRyndaData
    {
        public int Cleared;
        public DateTimeOffset? MonitoringSince = Now.AddDays(-30);
        IncidentCoverage Coverage => new(MonitoringSince, Now, gaps ?? []);
        public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) =>
            Task.FromResult(new Reply<IncidentsResponse>(new IncidentsResponse(Now, Now.AddDays(-30), Now, incidents, Coverage), Now));
        public Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) =>
            Task.FromResult(new Reply<IncidentDetailResponse>(new IncidentDetailResponse(Now, incidents.Single(i => i.Id == id), [], Coverage), Now));
        public bool ClearCache() { Cleared++; return true; }
        public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) => inner.ServersAsync(ct);
        public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => inner.ServicesAsync(ct);
        public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => inner.CertsAsync(ct);
        public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) => inner.SeriesAsync(server, metric, range, ct);
        public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => inner.AlertsAsync(ct);
        public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => inner.AlertHistoryAsync(days, ct);
        public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => inner.AlertRulesAsync(ct);
        public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => inner.SilencesAsync(ct);
        public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => inner.CatalogAsync(ct);
        public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => inner.DevicesAsync(ct);
        public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default) => inner.CreateSilenceAsync(request, ct);
        public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default) => inner.ExtendSilenceAsync(id, hours, reason, ct);
        public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default) => inner.RemoveSilenceAsync(id, ct);
        public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => inner.RevokeDeviceAsync(id, ct);
        public long CacheSizeBytes => inner.CacheSizeBytes;
    }

    /* Ответ серверов — только когда открыта «задвижка» */
    sealed class GatedData(IRyndaData inner) : IRyndaData
    {
        public TaskCompletionSource Gate = CompletedGate();
        static TaskCompletionSource CompletedGate() { var t = new TaskCompletionSource(); t.SetResult(); return t; }
        public async Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) { await Gate.Task.WaitAsync(ct); return await inner.ServersAsync(ct); }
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

    IncidentData Data(IReadOnlyList<IncidentSummary> incidents, IReadOnlyList<IncidentGap>? gaps = null) =>
        new(new FixtureRyndaData(DataDirectory()), incidents, gaps);

    HistoryViewModel History(IRyndaData data, out AppSession session)
    {
        session = new AppSession(data, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var incidents = new IncidentsViewModel(new ClientOptions(), new SettingsStore(directory), new HttpClient());
        return new HistoryViewModel(session, data, incidents);
    }

    // ---------- История ----------

    [Fact]
    public async Task Unknown_incident_is_not_shown_as_closed()
    {
        var vm = History(Data([Incident(1, "unknown", Now.AddHours(-3), seen: Now.AddHours(-2))]), out _);
        await vm.ReloadAsync();

        var row = vm.Days.SelectMany(d => d.Rows).Single();
        Assert.True(row.IsUnknown);
        Assert.False(row.IsClosed);
        Assert.False(row.IsOpen);
        Assert.Contains("не подтверждён", row.Time);
        Assert.Equal("неизвестно", row.Duration);   // между наблюдениями сбой мог кончиться — длительность неизвестна
        Assert.Contains("1 не подтверждён", vm.Subtitle);
        Assert.DoesNotContain("все закрыты", vm.Subtitle);

        await vm.OpenCardCommand.ExecuteAsync(row);
        Assert.Equal("не подтверждён", vm.Card!.StateText);
        Assert.False(vm.Card.IsClosed);
        Assert.Equal("Закрытие не подтверждено", vm.Card.Steps[^1].Label);

        vm.OnlyOpen = true;   // «Открытые» — всё, что не закрыто подтверждённо
        Assert.Single(vm.Days.SelectMany(d => d.Rows));
    }

    [Fact]
    public async Task Resolved_incident_confirmed_recently_stays_in_a_short_period()
    {
        var vm = History(Data([Incident(2, "resolved", Now.AddDays(-10), confirmed: Now.AddHours(-1))]), out _);
        await vm.ReloadAsync();

        vm.PeriodIndex = 0;   // 24 ч
        var row = vm.Days.SelectMany(d => d.Rows).Single();
        Assert.True(row.IsClosed);
        Assert.Contains("все закрыты", vm.Subtitle);
    }

    [Fact]
    public async Task Observation_gaps_are_reported_instead_of_an_empty_success()
    {
        var vm = History(Data([], [new IncidentGap(Now.AddHours(-6), Now.AddHours(-1), "alert_poll_interrupted")]), out _);
        await vm.ReloadAsync();

        Assert.True(vm.IsEmpty);
        Assert.True(vm.HasGapNote);
        Assert.Contains("5", vm.GapNote);
        Assert.Contains("прерывалось", vm.EmptyText);

        var started = History(Data([], [new IncidentGap(Now.AddDays(-30), Now.AddDays(-25), "before_monitoring")]), out _);
        await started.ReloadAsync();
        Assert.StartsWith("История ведётся с", started.GapNote);   // время до начала записи — не «авария»
        Assert.DoesNotContain("наблюдения не было", started.GapNote);
        Assert.Equal("За выбранный срок инцидентов не было.", started.EmptyText);

        var none = Data([], [new IncidentGap(Now.AddDays(-30), Now, "before_monitoring")]);
        none.MonitoringSince = null;   // API ещё ни разу не опросил Alertmanager
        var fresh = History(none, out _);
        await fresh.ReloadAsync();
        Assert.Equal("Наблюдение ещё не начиналось", fresh.GapNote);

        var clean = History(Data([]), out _);
        await clean.ReloadAsync();
        Assert.False(clean.HasGapNote);
        Assert.Equal("За выбранный срок инцидентов не было.", clean.EmptyText);
    }

    [Fact]
    public async Task Back_closes_the_incident_card_before_leaving_the_section()
    {
        using var services = App.App.BuildServices(new SettingsStore(directory), s =>
        {
            s.AddSingleton<IRyndaData>(Data([Incident(3, "resolved", Now.AddHours(-3), Now.AddHours(-2))]));
            s.AddSingleton<IAccount>(new FixtureAccount());
        });
        var shell = services.GetRequiredService<ShellViewModel>();
        shell.SelectSection(Section.History);
        var history = Assert.IsType<HistoryViewModel>(shell.Page);
        await history.ReloadAsync();
        await history.OpenCardCommand.ExecuteAsync(history.Days[0].Rows[0]);
        Assert.True(history.IsCardOpen);

        Assert.True(shell.GoBack(toHome: true));

        Assert.False(history.IsCardOpen);
        Assert.Same(history, shell.Page);   // остались в «Истории»
        Assert.True(shell.GoBack(toHome: true));
        Assert.IsType<ServersViewModel>(shell.Page);
    }

    [Fact]
    public async Task Entering_demo_forgets_the_open_card_of_the_previous_session()
    {
        var vm = History(Data([Incident(4, "resolved", Now.AddHours(-3), Now.AddHours(-2))]), out var session);
        await vm.ReloadAsync();
        await vm.OpenCardCommand.ExecuteAsync(vm.Days[0].Rows[0]);
        Assert.True(vm.IsCardOpen);

        session.EnterDemo();

        Assert.False(vm.IsCardOpen);   // список экран перечитает уже из нового источника, а чужая карточка не остаётся
    }

    sealed class TokenAccount : IAccount
    {
        public int Forgotten;
        public bool IsSignedIn => Forgotten == 0;
        public Task<SignInResult> SignInAsync(string password, CancellationToken ct = default) => Task.FromResult(new SignInResult(false));
        public Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default) => Task.CompletedTask;
        public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
        public string? ForgetToken() { Forgotten++; return null; }
    }

    [Fact]
    public void Rejected_token_is_forgotten_so_an_offline_restart_cannot_reuse_it()
    {
        var account = new TokenAccount();
        var session = new AppSession(Data([]), account, new SettingsStore(directory), post: a => a());

        session.ForgetSignIn();

        Assert.Equal(1, account.Forgotten);
        Assert.False(account.IsSignedIn);
    }

    [Fact]
    public async Task After_a_source_change_old_screens_are_hidden_until_they_reload()
    {
        var data = new GatedData(new FixtureRyndaData(DataDirectory()));
        using var services = App.App.BuildServices(new SettingsStore(directory), s =>
        {
            s.AddSingleton<IRyndaData>(data);
            s.AddSingleton<IAccount>(new FixtureAccount());
        });
        var shell = services.GetRequiredService<ShellViewModel>();
        var servers = Assert.IsType<ServersViewModel>(shell.Page);
        await servers.ReloadAsync();
        servers.OpenServer("dorm");
        Assert.IsType<ServerViewModel>(shell.Page);

        data.Gate = new TaskCompletionSource();   // новый источник отвечает не сразу
        shell.Session.EnterDemo();

        Assert.Same(servers, shell.Page);    // вложенный экран прежнего источника закрыт
        Assert.True(shell.PageStale);        // и пока не перечитан — не показывается
        data.Gate.SetResult();
        await servers.ReloadAsync();
        Assert.False(shell.PageStale);
    }

    [Fact]
    public void Rejected_token_is_not_picked_up_again_even_from_the_cli_and_after_restart()
    {
        var api = new Uri("https://example.org/rynda/api/");
        var cli = new FileTokenStore(directory, api, "cli-token");
        cli.Set("cli-1");
        var store = new DesktopTokenStore(directory, api);
        Assert.Equal("cli-1", store.Get());   // своего токена у окна нет — подхватывает токен командной строки

        var holder = new TokenHolder();
        holder.Use(store);
        holder.Reject("cli-1");

        Assert.Null(store.Get());
        Assert.Null(new DesktopTokenStore(directory, api).Get());   // и после перезапуска
        Assert.Equal("cli-1", cli.Get());                           // вход командной строки не тронут
        cli.Set("cli-2");                                           // командная строка вошла заново
        Assert.Equal("cli-2", store.Get());
    }

    [Fact]
    public void Second_rejection_keeps_the_first_one_and_unreadable_marks_block_the_token()
    {
        var api = new Uri("https://example.org/rynda/api/");
        var cli = new FileTokenStore(directory, api, "cli-token");
        cli.Set("A");
        var store = new DesktopTokenStore(directory, api);
        store.Reject("A");
        store.Set("B");                    // вошли окном
        Assert.Equal("B", store.Get());
        store.Reject("B");                 // и этот вход отозвали

        Assert.Null(store.Get());          // A из командной строки по-прежнему не подхватывается
        Assert.Null(new DesktopTokenStore(directory, api).Get());

        var marks = Directory.GetFiles(directory, "rejected-token-*").Single();
        File.Delete(marks);
        Directory.CreateDirectory(marks);  // отметки не читаются
        Assert.Throws<TokenStoreException>(() => store.Get());   // не «можно», а ошибка: вход спросят заново
    }

    // ---------- График ----------

    [Fact]
    public void Chart_labels_use_the_raw_series_not_the_averaged_line()
    {
        var chart = new ChartModel(ChartMetric.Cpu, "Процессор", "ChartCpu", "%", 1);
        var points = Enumerable.Range(0, 288).Select(i => new ChartPoint(Now.AddMinutes(5 * i), i == 287 ? 100 : 0)).ToList();

        chart.Set(new SeriesResponse("dorm", "cpu", "24h", 300, points), ChartRange.Day);

        Assert.True(chart.Points.Count <= 72);
        Assert.Equal("100,0", chart.Current);
        Assert.EndsWith("макс. 100,0", chart.Stats);
    }

    // ---------- Настройки ----------

    [Fact]
    public void Changing_a_setting_keeps_what_others_wrote_to_the_file()
    {
        var store = new SettingsStore(directory);
        var session = new AppSession(new FixtureRyndaData(DataDirectory()), new FixtureAccount(), store, post: a => a());
        var installation = Guid.NewGuid();
        store.Save(store.Load().Settings with { InstallationId = installation });   // так пишет первый вход

        session.SetTheme(ThemeMode.Dark);

        var saved = store.Load().Settings;
        Assert.Equal(installation, saved.InstallationId);
        Assert.Equal("dark", saved.Theme);
        Assert.Null(session.SaveProblem);
    }

    [Fact]
    public void Failed_save_is_reported_not_claimed_as_saved()
    {
        Directory.CreateDirectory(directory);
        var store = new SettingsStore(directory);
        File.WriteAllText(store.FilePath, "{ испорчено");
        Assert.NotNull(store.Load().Problem);    // испорченный файл отложен; следующий шаг — сделать запись невозможной
        Directory.CreateDirectory(store.FilePath);   // на месте файла — папка: записать нельзя
        var session = new AppSession(new FixtureRyndaData(DataDirectory()), new FixtureAccount(), store, post: a => a());
        var settings = new SettingsViewModel(session, new FixtureRyndaData(DataDirectory()), new ClientOptions())
        {
            ApiAddress = "https://example.org/rynda/api",
        };

        settings.ApplyApiAddressCommand.Execute(null);

        Assert.NotNull(session.SaveProblem);
        Assert.Equal(session.SaveProblem, settings.ApiHint);
        Assert.DoesNotContain("сохранён", settings.ApiHint);
    }

    [Fact]
    public void Change_that_failed_to_save_is_written_with_the_next_successful_save()
    {
        Directory.CreateDirectory(directory);
        var store = new SettingsStore(directory);
        var session = new AppSession(new FixtureRyndaData(DataDirectory()), new FixtureAccount(), store, post: a => a());
        Directory.CreateDirectory(store.FilePath);   // запись невозможна
        Assert.False(session.Update(s => s with { NotifyCert = false }));
        Directory.Delete(store.FilePath);            // запись снова возможна

        session.SetTheme(ThemeMode.Dark);

        var saved = store.Load().Settings;
        Assert.False(saved.NotifyCert);              // прошлое изменение не потерялось
        Assert.Equal("dark", saved.Theme);
        Assert.Null(session.SaveProblem);
    }

    // ---------- Отозванный вход ----------

    [Fact]
    public void Revoked_sign_in_wipes_saved_data_and_locks_the_content()
    {
        var data = Data([]);
        var session = new AppSession(data, new FixtureAccount(), new SettingsStore(directory), post: a => a());

        session.ForgetSignIn();

        Assert.Equal(1, data.Cleared);
        Assert.True(session.IsLocked);
        Assert.True(session.NeedsSignIn);

        session.NotifySignedIn();
        Assert.False(session.IsLocked);
    }

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
