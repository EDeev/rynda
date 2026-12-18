using System.Text.RegularExpressions;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Экраны «Серверы» и «Сервер»: модели на образцах данных макета (три состояния), без окна и сети */
public sealed class ServersScreenTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-servers-{Guid.NewGuid():N}");

    static string DataDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Нет docs/design/karman/data");
    }

    sealed class UtcTime : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    AppSession Session(IRyndaData data) =>
        new(data, new FixtureAccount(), new SettingsStore(directory), new UtcTime(), a => a());

    async Task<ServersViewModel> LoadedServers(FixtureState state = FixtureState.Ok)
    {
        var data = new FixtureRyndaData(DataDirectory(), state);
        var model = new ServersViewModel(Session(data), data);
        await model.ReloadAsync();
        Assert.Null(model.Error);
        return model;
    }

    async Task<ServerViewModel> LoadedServer(string id, FixtureState state = FixtureState.Ok)
    {
        var data = new FixtureRyndaData(DataDirectory(), state);
        var session = Session(data);
        var list = new ServersViewModel(session, data);
        await list.ReloadAsync();
        var model = new ServerViewModel(session, data, list, id);
        await model.ReloadAsync();
        Assert.Null(model.Error);
        return model;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    // ---------- «Серверы» ----------

    [Fact]
    public async Task Summary_when_everything_is_fine()
    {
        var m = await LoadedServers();
        Assert.Equal(6, m.TotalCount);
        Assert.Equal(6, m.OnlineCount);
        Assert.Equal("ok", m.HeroKind);
        Assert.Equal("Всё спокойно", m.HeroSub);
        Assert.Equal(6, m.Cards.Count);
        Assert.All(m.Cards, c => Assert.True(c.Online));
        Assert.Equal("0", m.AlertValue);
        Assert.False(m.AlertHot);
        Assert.Equal("активных алертов", m.AlertLabel);
        Assert.Equal("31", m.LinksValue);
        Assert.Equal("Все отвечают", m.ServiceChips[0].Text);
        Assert.Equal("59 из 59 отвечают · за 30 дней 98,80\u00A0%", m.ServicesSubtitle);
        Assert.Equal("1 из 6", m.CarouselCaption);
    }

    [Fact]
    public async Task Tiles_count_incidents_for_a_week_and_certificate_days()
    {
        var m = await LoadedServers();
        Assert.True(int.Parse(m.HistoryValue) > 0);
        Assert.EndsWith("за неделю", m.HistoryLabel);
        Assert.True(int.Parse(m.CertValue) > 14);
        Assert.False(m.CertWarn);
    }

    [Fact]
    public async Task Trouble_shows_attention_in_summary_and_cards()
    {
        var m = await LoadedServers(FixtureState.Bad);
        Assert.Equal(5, m.OnlineCount);
        Assert.Equal("bad", m.HeroKind);
        Assert.Equal("Нужно внимание: два замечания", m.HeroSub);
        Assert.Equal("2", m.AlertValue);
        Assert.True(m.AlertHot);
        Assert.Equal("активных алерта", m.AlertLabel);

        var sgp = m.Cards.Single(c => c.Id == "sgp");
        Assert.True(sgp.Dead);
        Assert.Equal(Level.Bad, sgp.State);
        Assert.Null(sgp.Cpu);
        Assert.Matches(new Regex(@"^Показателей нет: сервер не отвечает с \d\d:\d\d$"), sgp.NoneText);
        Assert.Equal("Не отвечает", sgp.Problem);

        var dorm = m.Cards.Single(c => c.Id == "dorm");
        Assert.Equal(Level.Warn, dorm.State);
        Assert.Equal("Диск заполнен на 91 %", dorm.Problem);
        Assert.Equal(Level.Bad, dorm.DiskLevel);

        Assert.All(m.ServiceChips, c => Assert.True(c.IsBad));
        Assert.Contains("не отвечает", m.ServicesSubtitle);
    }

    [Fact]
    public async Task Without_connection_summary_says_last_known()
    {
        var m = await LoadedServers(FixtureState.Offline);
        Assert.Equal("off", m.HeroKind);
        Assert.Equal("По последним данным", m.HeroSub);
        Assert.Matches(new Regex(@"^данные от \d\d:\d\d · за 30 дней 98,80\u00A0%$"), m.ServicesSubtitle);
        Assert.DoesNotContain(m.ServiceChips, c => c.Text == "Все отвечают");
    }

    static ServicesResponse OneService(bool? up, bool? siteUp = true) =>
        new(Now, [new ServiceStatus("node_spb/spb/1", "Node · SPB", "node_spb", "spb", up)],
            [new SiteStatus("https://mb.deev.su/", "mb", siteUp, 100, Now.AddDays(40))]);

    static readonly DateTimeOffset Now = new(2026, 12, 2, 7, 0, 0, TimeSpan.Zero);
    static AlertHistoryResponse EmptyHistory() => new(30, 60, Now.AddDays(-30), Now, []);

    [Fact]
    public async Task Service_down_by_check_without_open_alert_is_not_all_ok_on_home()
    {
        var data = new FixtureRyndaData(DataDirectory());
        var m = new ServersViewModel(Session(data), data);
        m.ApplyServices(new Reply<ServicesResponse>(OneService(false), Now), new Reply<AlertHistoryResponse>(EmptyHistory(), Now), true, []);
        Assert.DoesNotContain(m.ServiceChips, c => c.Text == "Все отвечают");
        Assert.StartsWith("не отвечает: 1", m.ServicesSubtitle);
        Assert.True(m.ServiceChips[0].IsBad);
    }

    [Fact]
    public async Task Check_without_result_is_not_all_ok_on_home()
    {
        var data = new FixtureRyndaData(DataDirectory());
        var m = new ServersViewModel(Session(data), data);
        m.ApplyServices(new Reply<ServicesResponse>(OneService(true, null), Now), new Reply<AlertHistoryResponse>(EmptyHistory(), Now), true, []);
        Assert.DoesNotContain(m.ServiceChips, c => c.Text == "Все отвечают");
        Assert.StartsWith("1 из 2 отвечают, без данных проверки: 1", m.ServicesSubtitle);
    }

    [Fact]
    public async Task Cached_services_reply_marks_card_stale_with_time()
    {
        var data = new FixtureRyndaData(DataDirectory());
        var m = new ServersViewModel(Session(data), data);
        var at = new DateTimeOffset(2026, 12, 2, 5, 30, 0, TimeSpan.Zero);
        m.ApplyServices(new Reply<ServicesResponse>(OneService(true), at, DataOrigin.Cache),
            new Reply<AlertHistoryResponse>(EmptyHistory(), Now), true, []);
        Assert.StartsWith("данные от 05:30", m.ServicesSubtitle);
        Assert.DoesNotContain(m.ServiceChips, c => c.Text == "Все отвечают");
        m.ApplyServices(new Reply<ServicesResponse>(OneService(true), Now), new Reply<AlertHistoryResponse>(EmptyHistory(), Now), true, []);
        Assert.Equal("Все отвечают", m.ServiceChips[0].Text);
    }

    [Fact]
    public async Task Cards_have_swap_and_temperature_only_when_present()
    {
        var m = await LoadedServers();
        var spb = m.Cards.Single(c => c.Id == "spb");
        Assert.True(spb.NoSwap);
        Assert.False(spb.HasTemp);
        Assert.Equal("SPB", spb.Code);
        var ams = m.Cards.Single(c => c.Id == "ams");
        Assert.True(ams.HasSwap);
        var dorm = m.Cards.Single(c => c.Id == "dorm");
        Assert.True(dorm.HasTemp);
        Assert.Equal("Всё в порядке", dorm.Problem ?? "Всё в порядке");
    }

    [Fact]
    public async Task Cards_are_updated_in_place_so_numbers_do_not_restart()
    {
        var m = await LoadedServers();
        var before = m.Cards.ToList();
        await m.ReloadAsync();
        Assert.Equal(before, m.Cards.ToList());
        Assert.All(before.Zip(m.Cards), p => Assert.Same(p.First, p.Second));
    }

    [Fact]
    public async Task Card_corners_alternate_in_threes()
    {
        var m = await LoadedServers();
        Assert.Equal(m.Cards[0].Corner, m.Cards[3].Corner);
        Assert.NotEqual(m.Cards[0].Corner, m.Cards[1].Corner);
        Assert.NotEqual(m.Cards[1].Corner, m.Cards[2].Corner);
    }

    [Fact]
    public async Task Tiles_navigate_to_sections()
    {
        var m = await LoadedServers();
        var nav = m.Session.Navigator;
        nav.SetRoot(Section.Servers, m);
        nav.SetRoot(Section.History, new object());
        nav.SetRoot(Section.Alerts, new object());
        nav.SetRoot(Section.Sites, new object());
        nav.SetRoot(Section.Services, new object());
        m.OpenHistoryCommand.Execute(null);
        Assert.Equal(Section.History, nav.Current);
        nav.Select(Section.Servers);
        m.OpenAlertsCommand.Execute(null);
        Assert.Equal(Section.Alerts, nav.Current);
        nav.Select(Section.Servers);
        m.OpenSitesCommand.Execute(null);
        Assert.Equal(Section.Sites, nav.Current);
        nav.Select(Section.Servers);
        m.OpenServicesCommand.Execute(null);   // на компьютере — раздел «Сервисы»
        Assert.Equal(Section.Services, nav.Current);
    }

    [Fact]
    public async Task Opening_a_server_pushes_an_expanding_page_and_back_collapses_it()
    {
        var m = await LoadedServers();
        var nav = m.Session.Navigator;
        nav.SetRoot(Section.Servers, m);
        var page = m.OpenServer("ams");
        Assert.Same(page, nav.Page);
        Assert.Equal(NavigationKind.Expand, nav.LastKind);
        Assert.Equal("ams", page.ServerId);
        Assert.True(nav.Pop());
        Assert.Equal(NavigationKind.Collapse, nav.LastKind);
        Assert.Same(m, nav.Page);
    }

    // ---------- «Сервер» ----------

    [Fact]
    public async Task Server_screen_lists_all_servers_and_marks_the_selected_one()
    {
        var m = await LoadedServer("dorm");
        Assert.Equal(6, m.Chips.Count);
        Assert.Equal("dorm", m.Chips.Single(c => c.IsSelected).Card.Id);
        Assert.Equal("Домашний сервер", m.Title);

        await m.SelectAsync("ams");
        Assert.Equal("ams", m.ServerId);
        Assert.Equal("ams", m.Chips.Single(c => c.IsSelected).Card.Id);
        Assert.Equal("Амстердам", m.Title);
    }

    [Fact]
    public async Task Without_swap_the_swap_tile_is_still_there_muted_with_an_empty_bar()
    {
        var m = await LoadedServer("spb");
        Assert.Equal(["ram", "disk", "swap", "load", "uptime"], m.Tiles.Select(t => t.Key).ToArray());
        Assert.Null(m.Tiles[0].Note);
        var swap = m.Tiles[2];
        Assert.Null(swap.Value);
        Assert.True(swap.IsMuted);
        Assert.True(swap.HasBar);
        Assert.Null(swap.Note);   // без подписи: «—» и пустая полоска понятны и так
        Assert.Contains(m.Tiles, t => t.Wide);   // пять плиток: последняя на всю ширину
    }

    [Fact]
    public async Task Load_tile_says_how_many_cores_the_server_has()
    {
        Assert.Equal("за 1\u00A0минуту · 1\u00A0ядро", (await LoadedServer("spb")).Tiles.Single(t => t.Key == "load").Note);
        Assert.Equal("за 1\u00A0минуту · 2\u00A0ядра", (await LoadedServer("prg")).Tiles.Single(t => t.Key == "load").Note);
        Assert.Equal("за 1\u00A0минуту · 4\u00A0ядра", (await LoadedServer("dorm")).Tiles.Single(t => t.Key == "load").Note);
    }

    [Fact]
    public async Task With_swap_and_sensor_all_tiles_and_odd_last_one_is_wide()
    {
        var dorm = await LoadedServer("dorm");
        Assert.Equal(["ram", "disk", "swap", "load", "uptime", "temp"], dorm.Tiles.Select(t => t.Key).ToArray());
        Assert.Null(dorm.Tiles[0].Note);
        Assert.DoesNotContain(dorm.Tiles, t => t.Wide);

        var ams = await LoadedServer("ams");
        Assert.Equal(["ram", "disk", "swap", "load", "uptime"], ams.Tiles.Select(t => t.Key).ToArray());
        Assert.True(ams.Tiles[^1].Wide);
        Assert.Single(ams.Tiles, t => t.Wide);
    }

    [Fact]
    public async Task Problem_metric_gets_a_tint()
    {
        var m = await LoadedServer("dorm", FixtureState.Bad);
        var disk = m.Tiles.Single(t => t.Key == "disk");
        Assert.True(disk.IsBad);
        Assert.False(m.Tiles.Single(t => t.Key == "ram").IsBad);
        Assert.Equal("Диск заполнен на 91 %", m.HeroState);
        Assert.Equal("warn", m.HeroTone);
    }

    [Fact]
    public async Task Silent_server_has_no_numbers_and_says_since_when()
    {
        var m = await LoadedServer("sgp", FixtureState.Bad);
        Assert.Equal("down", m.HeroTone);
        Assert.Equal("Нет связи", m.HeroLine);
        Assert.Matches(new Regex(@"^Сервер не отвечает с \d\d:\d\d$"), m.HeroState);
        Assert.All(m.Tiles.Where(t => t.Key != "uptime"), t => Assert.Null(t.Value));
        Assert.Equal("—", m.Tiles.Single(t => t.Key == "uptime").Text);
        Assert.NotNull(m.DeadNote);
        Assert.All(m.Charts, c => Assert.True(c.Dim));
    }

    [Fact]
    public async Task Charts_are_loaded_for_the_period_and_reload_when_it_changes()
    {
        var m = await LoadedServer("dorm");
        Assert.Equal(ChartRange.Day, m.Range);
        Assert.Equal(4, m.Charts.Count);
        Assert.All(m.Charts, c =>
        {
            Assert.True(c.HasData);
            Assert.True(c.Points.Count <= 72);
            Assert.Equal(5, c.TimeLabels.Count);
            Assert.StartsWith("сред. ", c.Stats);
        });
        m.PeriodIndex = 3;
        Assert.Equal(ChartRange.Month, m.Range);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        // Для длинных периодов подписи — даты, а не время
        Assert.DoesNotContain(":", m.Charts[0].TimeLabels[0]);
    }

    [Fact]
    public void Chart_scale_leaves_room_around_the_line()
    {
        var chart = new ChartModel(ChartMetric.Cpu, "Процессор", "ChartCpu", "%", 1);
        var start = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var points = Enumerable.Range(0, 10).Select(i => new ChartPoint(start.AddMinutes(i), 10 + i)).ToList();
        chart.Set(new SeriesResponse("dorm", "cpu", "1h", 60, points), ChartRange.Hour);
        Assert.True(chart.Low < 10);
        Assert.True(chart.High > 19);
        Assert.Equal("19,0", chart.Current);
        Assert.Equal("сред. 14,5 · макс. 19,0", chart.Stats);
        Assert.Equal("15:00", chart.TimeLabels[0]);   // Москва = UTC+3
        // Данных на пару минут: одинаковые подписи подряд не повторяются
        chart.Set(new SeriesResponse("dorm", "cpu", "1h", 60, points.Take(3).ToList()), ChartRange.Hour);
        Assert.Equal(["15:00", "", "15:01", "15:02", ""], chart.TimeLabels);

        var load = new ChartModel(ChartMetric.Load, "Нагрузка", "ChartLoad", "", 2);
        load.Set(new SeriesResponse("dorm", "load", "1h", 60, points.Select(p => p with { Value = 0.5 }).ToList()), ChartRange.Hour);
        Assert.Equal(0, load.Low);
        chart.Set(null, ChartRange.Hour);
        Assert.False(chart.HasData);
        Assert.Equal("нет данных", chart.Stats);
    }

    [Fact]
    public void Decimation_keeps_the_limit_and_the_average()
    {
        var start = DateTimeOffset.UnixEpoch;
        var points = Enumerable.Range(0, 300).Select(i => new ChartPoint(start.AddMinutes(i), i % 2)).ToList();
        var result = ChartModel.Decimate(points, 72);
        Assert.Equal(72, result.Count);
        Assert.InRange(result.Average(p => p.Value), 0.45, 0.55);
        Assert.Same(points, ChartModel.Decimate(points, 300));
    }

    // ---------- слова ----------

    [Theory]
    [InlineData(1, "инцидент")]
    [InlineData(3, "инцидента")]
    [InlineData(5, "инцидентов")]
    [InlineData(11, "инцидентов")]
    [InlineData(21, "инцидент")]
    [InlineData(112, "инцидентов")]
    public void Plurals(int n, string expected) => Assert.Equal(expected, ServerText.Plural(n, "инцидент", "инцидента", "инцидентов"));

    [Fact]
    public void Uptime_is_hours_for_two_days_and_days_after()
    {
        Assert.Equal("1 ч", ServerText.Uptime(TimeSpan.FromMinutes(10)));
        Assert.Equal("47 ч", ServerText.Uptime(TimeSpan.FromHours(47.5)));
        Assert.Equal("2 д", ServerText.Uptime(TimeSpan.FromHours(48)));
        Assert.Equal("54 д", ServerText.Uptime(TimeSpan.FromDays(54.7)));
    }

    [Fact]
    public void Remarks_in_words()
    {
        Assert.Equal("одно замечание", ServerText.Remarks(1));
        Assert.Equal("два замечания", ServerText.Remarks(2));
        Assert.Equal("5 замечаний", ServerText.Remarks(5));
    }

    [Fact]
    public void Numbers_use_the_russian_decimal_comma()
    {
        Assert.Equal("0,05", ServerText.Number(0.05, 2));
        Assert.Equal("62", ServerText.Number(62.4));
        Assert.Equal("—", ServerText.Number(null));
    }

    [Fact]
    public void Problems_follow_the_core_thresholds_in_words()
    {
        var healthy = new ServerStatus("x", "X", true, 5, 50, 50, null, 0.1, null, DateTimeOffset.UtcNow.AddDays(-3));
        Assert.Empty(ServerText.Problems(healthy));
        Assert.Equal(healthy.Healthy, ServerText.Problems(healthy).Count == 0);
        var full = healthy with { Disk = 90, Ram = 95 };
        Assert.Equal(["Диск заполнен на 90 %", "Память занята на 95 %"], ServerText.Problems(full));
        Assert.Equal(full.Problems.Count, ServerText.Problems(full).Count);
        Assert.Equal(["Не отвечает"], ServerText.Problems(healthy with { Online = false }));
        Assert.Equal("есть замечание", ServerText.StateWord(full));
        Assert.Equal("не отвечает", ServerText.StateWord(healthy with { Online = false }));
    }
}
