using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Экраны «Алерты», «История», «Сертификаты» и «Настройки»: модели на образцах данных, без окна и сети */
public sealed class ScreensTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-screens-{Guid.NewGuid():N}");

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

    FixtureRyndaData Fixture(FixtureState state = FixtureState.Ok) => new(DataDirectory(), state);

    AppSession Session(IRyndaData data) => new(data, new FixtureAccount(), new SettingsStore(directory), post: a => a());

    HistoryViewModel History(FixtureRyndaData data, out AppSession session)
    {
        session = Session(data);
        var incidents = new IncidentsViewModel(new ClientOptions(), new SettingsStore(directory), new HttpClient());
        return new HistoryViewModel(session, data, incidents);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    // ---------- История (инциденты) ----------

    [Fact]
    public async Task History_server_menu_lists_only_servers_with_incidents_in_the_period()
    {
        var vm = History(Fixture(), out _);
        await vm.ReloadAsync();
        Assert.Equal("all", vm.ServerOptions[0].Code);
        Assert.Equal("Все серверы", vm.ServerOptions[0].Title);
        var incidentServers = vm.ServerOptions.Skip(1).Select(o => o.Code).ToList();
        Assert.NotEmpty(incidentServers);
        Assert.True(incidentServers.Count < 6);   // не все серверы парка, а только те, по которым были инциденты
        Assert.Single(vm.ServerOptions, o => o.IsSelected);
        vm.PeriodIndex = 0;   // 24 ч: серверов не больше, чем за месяц
        Assert.True(vm.ServerOptions.Count <= incidentServers.Count + 1);
    }

    [Fact]
    public async Task History_selected_server_that_has_no_incidents_in_the_new_period_is_reset()
    {
        var vm = History(Fixture(), out _);
        await vm.ReloadAsync();
        var code = vm.ServerOptions[1].Code;
        vm.PickServerCommand.Execute(code);
        Assert.Equal(code, vm.ServerFilter);
        vm.PeriodIndex = 0;
        // Либо сервер остался в списке за сутки, либо фильтр сброшен — выбранного «пустого» сервера не бывает
        Assert.True(vm.ServerFilter == "all" || vm.ServerOptions.Any(o => o.Code == vm.ServerFilter));
    }

    // ---------- Сертификаты ----------

    [Fact]
    public void Certificates_show_one_row_per_host_with_the_earliest_expiry()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = CertsViewModel.Unique(
        [
            new CertInfo("https://lightearth.ru/", now.AddDays(60), 60, false),
            new CertInfo("https://lightearth.ru/admin", now.AddDays(40), 40, false),
            new CertInfo("https://deev.su/", now.AddDays(50), 50, false),
        ]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["https://lightearth.ru/admin", "https://deev.su/"], rows.Select(r => r.Url).ToArray());
    }

    [Fact]
    public async Task History_period_narrows_the_list_and_groups_it_by_day()
    {
        var vm = History(Fixture(), out _);
        await vm.ReloadAsync();

        int Total() => vm.Days.Sum(d => d.Rows.Count);
        var month = Total();
        Assert.Equal(17, month);
        Assert.Equal("17 инцидентов за 30 дней · все закрыты", vm.Subtitle);
        Assert.All(vm.Days, d => Assert.Equal(d.Count, d.Rows.Count));

        vm.PeriodIndex = 1;   // 7 д
        var week = Total();
        vm.PeriodIndex = 0;   // 24 ч
        var day = Total();
        Assert.InRange(day, 1, week);
        Assert.InRange(week, day, month);
        Assert.True(day < month);
    }

    [Fact]
    public async Task History_server_filter_and_open_toggle_work_together()
    {
        var vm = History(Fixture(FixtureState.Bad), out _);
        await vm.ReloadAsync();
        Assert.Equal("19 инцидентов за 30 дней · 2 открыто", vm.Subtitle);

        vm.OnlyOpen = true;
        Assert.Equal(2, vm.Days.Sum(d => d.Rows.Count));
        Assert.All(vm.Days.SelectMany(d => d.Rows), r => Assert.True(r.IsOpen));

        vm.ServerFilter = "sgp";
        var row = Assert.Single(vm.Days.SelectMany(d => d.Rows));
        Assert.Equal("SGP", row.Code);
        Assert.Equal("Server: SGP".Replace("Server", "Сервер"), vm.ServerLabel);

        vm.ServerFilter = "spb";
        Assert.True(vm.IsEmpty);
        Assert.Equal("Открытых нет", vm.EmptyTitle);
    }

    [Fact]
    public async Task History_card_shows_duration_service_and_timeline()
    {
        var vm = History(Fixture(), out _);
        await vm.ReloadAsync();
        var row = vm.Days.SelectMany(d => d.Rows).First(r => r.Id == 17);

        await vm.OpenCardCommand.ExecuteAsync(row);

        var card = Assert.IsType<IncidentSheet>(vm.Card);
        Assert.Equal("№ 17", card.Number);
        Assert.Equal("закрыт", card.StateText);
        Assert.Equal("Агент мониторинга", card.Service);
        Assert.Equal("не было", card.Repeats);
        Assert.Equal(["Проблема", "В норме", "Закрытие подтверждено"], card.Steps.Where(s => s.Label != "Последний раз замечена").Select(s => s.Label));
        Assert.True(card.Steps[^1].IsLast);
        vm.CloseCardCommand.Execute(null);
        Assert.Null(vm.Card);
    }

    [Fact]
    public void Titles_are_translated_and_numbers_keep_their_units()
    {
        Assert.Equal("Сайт не открывается при проверке: mb.deev.su", HistoryViewModel.Humanize("Probe failed: https://mb.deev.su/ (blackbox_http)"));
        Assert.Equal("Зеркалирование репозиториев на dorm: нет успешного запуска уже 1 ч 10 мин 17 с",
            HistoryViewModel.Humanize("forgejo-sync on dorm: no successful run for 1h 10m 17s"));
        Assert.Equal("10 ч 39 мин", Labels.Duration(639));
        Assert.Equal("< 1 мин", Labels.Duration(0.2));
        Assert.Equal("2 д 3 ч", Labels.Duration(2 * 1440 + 180));
    }

    // ---------- Алерты ----------

    [Fact]
    public async Task Alerts_now_lists_critical_first_with_server_chip_and_count_in_the_tab()
    {
        var vm = new AlertsViewModel(Session(Fixture(FixtureState.Bad)), Fixture(FixtureState.Bad));
        await vm.ReloadAsync();

        Assert.Equal(2, vm.Active.Count);
        Assert.True(vm.Active[0].IsCritical);
        Assert.Equal("SGP", vm.Active[0].ServerCode);
        Assert.Equal("DORM", vm.Active[1].ServerCode);
        Assert.Equal("Сейчас · 2", vm.Tabs[0].Label);
        Assert.False(vm.IsCalm);

        var quiet = new AlertsViewModel(Session(Fixture()), Fixture());
        await quiet.ReloadAsync();
        Assert.True(quiet.IsCalm);
        Assert.Equal("Сейчас", quiet.Tabs[0].Label);
        Assert.NotNull(quiet.LastEnded);
    }

    [Fact]
    public async Task Alert_history_folds_repeats_of_a_day_and_can_show_only_critical()
    {
        var data = Fixture();
        var vm = new AlertsViewModel(Session(data), data);
        await vm.ReloadAsync();

        vm.HistoryRange = 2;   // 30 д
        Assert.Contains(vm.HistoryDays.SelectMany(d => d.Rows), r => r.IsGrouped && r.Count > 1);
        Assert.All(vm.HistoryDays, d => Assert.True(d.Count >= d.Rows.Count));   // число в заголовке — всего за день, строк может быть меньше («Показать ещё»)

        var all = vm.HistoryDays.Sum(d => d.Rows.Count);
        vm.OnlyCritical = true;
        Assert.All(vm.HistoryDays.SelectMany(d => d.Rows), r => Assert.True(r.IsCritical));
        Assert.True(vm.HistoryDays.Sum(d => d.Rows.Count) <= all);

        vm.HistoryRange = 0;   // 1 д
        vm.OnlyCritical = false;
        Assert.True(vm.HistoryDays.Sum(d => d.Rows.Count) <= all);
    }

    [Fact]
    public async Task Rules_are_sorted_by_hits_filtered_by_search_and_expanded_on_request()
    {
        var data = Fixture();
        var vm = new AlertsViewModel(Session(data), data);
        await vm.ReloadAsync();

        Assert.Equal(12, vm.Rules.Count);
        Assert.True(vm.RulesHasMore);
        Assert.Equal(vm.Rules.Select(r => r.Hits).OrderByDescending(h => h), vm.Rules.Select(r => r.Hits));
        Assert.Equal("BlackboxProbeFailed", vm.Rules[0].Name);

        vm.AllRulesCommand.Execute(null);
        Assert.Equal(59, vm.Rules.Count);

        vm.RuleQuery = "blackboxslow";
        var found = Assert.Single(vm.Rules);
        Assert.Equal("BlackboxSlowProbe", found.Name);
        vm.RuleQuery = "такого правила нет";
        Assert.True(vm.RulesIsEmpty);
    }

    [Fact]
    public async Task Silences_can_be_created_from_a_card_and_form_then_extended_and_removed()
    {
        var data = Fixture(FixtureState.Bad);
        var vm = new AlertsViewModel(Session(data), data);
        await vm.ReloadAsync();
        Assert.True(vm.NoSilences);

        await vm.MuteAsync(vm.Active[0], "4");
        Assert.Single(vm.Silences);
        Assert.Contains("TargetDown", vm.Silences[0].Title);

        vm.NewSilenceCommand.Execute(vm.Active[1]);
        var form = Assert.IsType<SilenceForm>(vm.Form);
        Assert.Equal("DORM", form.Servers[form.ServerIndex].Label);   // сервер подставлен из карточки

        form.ServerIndex = 0;                                         // «Все» и «Любое правило»
        await vm.CreateSilenceAsync();
        Assert.NotNull(form.Error);
        form.ServerIndex = 1;
        form.RuleIndex = 1;                                           // и сервер, и правило сразу
        await vm.CreateSilenceAsync();
        Assert.NotNull(form.Error);
        form.RuleIndex = 0;                                           // нет причины
        await vm.CreateSilenceAsync();
        Assert.NotNull(form.Error);
        form.Reason = "обновление dorm";
        await vm.CreateSilenceAsync();
        Assert.Null(vm.Form);
        Assert.Equal(2, vm.Silences.Count);

        await vm.ExtendAsync(vm.Silences[0], 4);
        await vm.RemoveAsync(vm.Silences[0]);
        Assert.Single(vm.Silences);
    }

    // ---------- Сертификаты ----------

    [Fact]
    public async Task Certs_are_sorted_by_remaining_days_with_a_bar_and_a_warning_below_14_days()
    {
        var data = Fixture();
        var vm = new CertsViewModel(Session(data), data);
        await vm.ReloadAsync();

        Assert.Equal(25, vm.Rows.Count);   // 29 проверяемых адресов, но хостов 25: один хост — одна строка
        Assert.Equal(vm.Rows.Select(r => r.Days).Order(), vm.Rows.Select(r => r.Days));
        Assert.Equal("cdn.newdevs.ru", vm.NearestHost);
        Assert.All(vm.Rows, r => Assert.InRange(r.Percent, 2, 100));
        Assert.False(vm.HasWarnings);
        Assert.Equal("предупреждений нет", vm.WarningLabel);

        var soon = new CertRow("x.test", "до 1 янв 2027", 5, 5, Level.Bad);
        Assert.True(soon.IsWarning);
    }

    // ---------- Настройки ----------

    [Fact]
    public void Scale_theme_and_interval_are_applied_and_survive_a_restart()
    {
        var data = Fixture();
        var session = Session(data);
        var vm = new SettingsViewModel(session, data, new ClientOptions());
        Assert.Equal(100, session.Scale);
        Assert.Equal(1, vm.ScaleIndex);

        vm.ScaleIndex = 3;   // 125 %
        vm.ThemeIndex = 2;   // тёмная
        vm.IntervalIndex = 3;   // 5 мин

        Assert.Equal(125, session.Scale);
        Assert.Equal(ThemeMode.Dark, session.Theme);
        Assert.Equal(300, session.RefreshSeconds);

        var again = Session(data);
        Assert.Equal(125, again.Scale);
        Assert.Equal(ThemeMode.Dark, again.Theme);
        Assert.Equal(300, again.RefreshSeconds);
        Assert.Throws<ArgumentOutOfRangeException>(() => again.SetScale(150));
    }

    [Fact]
    public void Notification_switches_and_quiet_hours_are_kept_on_the_device()
    {
        var data = Fixture();
        var session = Session(data);
        var vm = new SettingsViewModel(session, data, new ClientOptions());
        Assert.True(vm.NotifyDown);
        Assert.False(vm.NotifySlow);
        Assert.False(vm.QuietEnabled);

        vm.NotifyDisk = false;
        vm.QuietEnabled = true;
        vm.QuietFrom = "22:30";
        vm.QuietTo = "25:99";      // не время — не сохраняется

        var saved = new SettingsStore(directory).Load().Settings;
        Assert.False(saved.NotifyDisk);
        Assert.True(saved.QuietEnabled);
        Assert.Equal("22:30", saved.QuietFrom);
        Assert.Null(saved.QuietTo);

        var again = new SettingsViewModel(Session(data), data, new ClientOptions());
        Assert.False(again.NotifyDisk);
        Assert.Equal("22:30", again.QuietFrom);
        Assert.Equal("07:00", again.QuietTo);
        Assert.True(SettingsViewModel.ValidTime("07:00"));
        Assert.False(SettingsViewModel.ValidTime("7:0"));
    }

    [Fact]
    public async Task Devices_are_listed_with_this_one_marked_and_revoking_asks_first()
    {
        var data = Fixture();
        var vm = new SettingsViewModel(Session(data), data, new ClientOptions());
        await vm.ReloadAsync();

        Assert.Equal(3, vm.Devices.Count);
        var me = Assert.Single(vm.Devices, d => d.IsCurrent);
        Assert.False(me.CanRevoke);
        Assert.EndsWith("· это устройство", me.Title);
        Assert.Contains("Следит за", vm.Watching);

        var other = vm.Devices.First(d => d.CanRevoke);
        vm.AskRevokeCommand.Execute(other);
        Assert.True(vm.IsRevokeOpen);
        vm.CancelRevokeCommand.Execute(null);
        Assert.Equal(3, vm.Devices.Count);

        vm.AskRevokeCommand.Execute(other);
        await vm.RevokeCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Devices.Count);
        Assert.DoesNotContain(vm.Devices, d => d.Id == other.Id);
    }

    [Fact]
    public async Task Cache_size_is_shown_and_clearing_resets_it()
    {
        var data = Fixture();
        var vm = new SettingsViewModel(Session(data), data, new ClientOptions());
        await vm.ReloadAsync();
        Assert.Equal("2,3 МБ", vm.CacheSize);

        vm.ClearCacheCommand.Execute(null);
        Assert.Equal("0 Б", vm.CacheSize);
    }

    [Fact]
    public void Api_address_is_validated_and_saved_for_the_next_start()
    {
        var data = Fixture();
        var vm = new SettingsViewModel(Session(data), data, new ClientOptions());

        vm.ApiAddress = "http://example.com/api";   // http допустим только для своего компьютера
        vm.ApplyApiAddressCommand.Execute(null);
        Assert.NotNull(vm.ApiHint);
        Assert.Null(new SettingsStore(directory).Load().Settings.ApiBase);

        vm.ApiAddress = "https://monitor.test/rynda/api";
        vm.ApplyApiAddressCommand.Execute(null);
        Assert.Equal("https://monitor.test/rynda/api/", new SettingsStore(directory).Load().Settings.ApiBase);
    }
}
