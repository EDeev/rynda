using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Расчёт доступности по истории алертов и фильтры экрана «Сервисы и сайты» — без интерфейса и сети */
public sealed class UptimeTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 2, 7, 0, 0, TimeSpan.Zero);   // 10:00 по Москве

    static ServiceStatus Svc(string job, string? server, string title = "Сервис · Сервер") => new($"{job}/{server}", title, job, server, true);
    static SiteStatus Site(string url, double ms = 100) => new(url, url, true, ms, Now.AddDays(40));
    static ServicesResponse Services(IEnumerable<ServiceStatus> s, IEnumerable<SiteStatus>? sites = null) =>
        new(Now, s.ToList(), (sites ?? []).ToList());
    static AlertHistoryEvent Ev(string rule, string target, double fromHoursAgo, double? toHoursAgo, string severity = "critical") =>
        new(rule, target, severity, Now.AddHours(-fromHoursAgo), toHoursAgo is { } t ? Now.AddHours(-t) : Now, toHoursAgo is null);
    /* Полная история: пропусков нет (MissingMinutes = 0); null — полнота неизвестна, это отдельный случай */
    static AlertHistoryResponse History(params AlertHistoryEvent[] events) => new(30, 60, Now.AddDays(-30), Now, events, 0);

    static ServicesResponse Basic() => Services(
        [Svc("node_spb", "spb"), Svc("blackbox_ssh", "spb"), Svc("caddy_spb", "spb"), Svc("postgresql_dorm", "dorm"), Svc("blackbox_ssh", null, "SSH · git.deev.su")],
        [Site("https://mb.deev.su/"), Site("https://compilehub.ru/api/health")]);

    /* Чьё событие, говорит сервер (Item); старый сервер молчит - тогда по адресу, но только если подходит одно */
    [Theory]
    [InlineData("BackupStale", "spb:9100", "caddy_spb/spb", "caddy_spb/spb")]
    [InlineData("BackupStale", "spb:9100", "https://mb.deev.su/", "mb.deev.su")]
    [InlineData("BackupStale", "spb:9100", "other:Ночная копия", "other:Ночная копия")]
    [InlineData("DiskSpaceCritical", "spb:9100", null, "node_spb/spb")]
    [InlineData("TargetDown", "spb:9180", null, "caddy_spb/spb")]
    [InlineData("TargetDown", "dorm:9100", null, "other:dorm:9100")]
    [InlineData("BackupStale", "", null, "other:BackupStale")]
    [InlineData("TargetDown", "spb:9100", "gone/spb/1", "node_spb/spb")]
    [InlineData("TargetDown", "spb:9100", null, "node_spb/spb")]
    [InlineData("BlackboxProbeFailed", "spb:22 (SSH)", null, "ssh/spb/1")]
    [InlineData("HttpBadStatus", "compilehub.ru/api/health", null, "compilehub.ru/api/health")]
    [InlineData("HttpBadStatus", "неизвестный.узел", null, "other:неизвестный.узел")]
    public void Event_finds_its_service_or_site(string rule, string target, string? item, string key)
    {
        var s = Services([Svc("node_spb", "spb"), Svc("caddy_spb", "spb"), new("ssh/spb/1", "SSH · Сервер", "tcp", "spb", true)],
            [Site("https://mb.deev.su/"), Site("https://compilehub.ru/api/health")]);
        var report = Uptime.Compute(s, History(Ev(rule, target, 2, 1) with { Item = item }));
        Assert.Equal(key, Assert.Single(report.Items, i => i.Intervals.Count > 0).Key);
    }

    /* Новый сервер сказал, что событие ничьё: угадывать по адресу не нужно */
    [Fact]
    public void Server_answer_is_not_second_guessed()
    {
        var history = History(Ev("UnitFailed", "spb:9100", 2, 1)) with { ItemsKnown = true };
        Assert.Equal("other:spb:9100", Assert.Single(Uptime.Compute(Basic(), history).Items, i => i.Intervals.Count > 0).Key);
    }

    [Fact]
    public void Site_key_is_host_with_path()
    {
        Assert.Equal("mb.deev.su", Uptime.HostOf("https://mb.deev.su/"));
        Assert.Equal("compilehub.ru/api/health", Uptime.HostOf("https://compilehub.ru/api/health"));
    }

    [Fact]
    public void Down_rules_are_critical_or_named_down()
    {
        Assert.True(Uptime.IsDown("TargetDown", "warning"));
        Assert.True(Uptime.IsDown("VpnEntryDown", "warning"));
        Assert.True(Uptime.IsDown("DiskFull", "critical"));
        Assert.False(Uptime.IsDown("BlackboxSlowProbe", "warning"));
    }

    [Fact]
    public void Overlapping_intervals_are_merged_and_rules_collected()
    {
        var report = Uptime.Compute(Basic(), History(
            Ev("TargetDown", "spb:9100", 5, 3), Ev("TargetDown", "spb:9100", 4, 2), Ev("TargetDown", "spb:9100", 1, 0.5)));
        var item = report.Find("node_spb/spb")!;
        Assert.Equal(2, item.Failures);
        Assert.Equal(3 * 60 + 30, item.DownMinutes, 1);   // 5…2 ч и 1…0,5 ч
        Assert.Equal(2, item.Down.Count);
    }

    [Fact]
    public void Down_and_degraded_are_counted_separately()
    {
        var report = Uptime.Compute(Basic(), History(
            Ev("BlackboxProbeFailed", "mb.deev.su", 2, 1), Ev("BlackboxSlowProbe", "mb.deev.su", 6, 5, "warning")));
        var site = report.Find("mb.deev.su")!;
        Assert.Equal(1, site.Failures);
        Assert.Equal(60, site.DownMinutes, 1);
        Assert.Equal(2, site.Intervals.Count);
        Assert.Contains(site.Intervals, i => !i.IsDown);
    }

    [Fact]
    public void Open_event_means_down_now_and_ends_at_now()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 2, null)));
        var item = report.Find("node_spb/spb")!;
        Assert.True(item.NowDown);
        Assert.Equal(120, item.DownMinutes, 1);
        Assert.Null(item.MeanRecoveryMinutes);
        Assert.Equal(1, report.Summary.NowDown);
        Assert.Contains(report.NowDownItems, i => i.Key == "node_spb/spb");
    }

    [Fact]
    public void Days_are_local_days_with_thresholds()
    {
        // 10:00 МСК: сегодня прошло 10 ч. Простой 30 мин вчера — красный, 10 мин позавчера — жёлтый
        var report = Uptime.Compute(Basic(), History(
            Ev("TargetDown", "spb:9100", 20, 19.5), Ev("TargetDown", "spb:9100", 44, 44 - 10.0 / 60)));
        var days = report.Find("node_spb/spb")!.Days;
        Assert.Equal(30, days.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.FromHours(3)), days[^1].Start);
        Assert.Equal(DayState.Bad, days[^2].State);
        Assert.Equal(DayState.Warn, days[^3].State);
        Assert.Equal(DayState.Ok, days[^4].State);
        Assert.Equal(30, days[^2].DownMinutes, 1);
    }

    /* Перевод часов: сутки в 23 и 25 часов, а лента всё равно из тридцати разных дат */
    [Fact]
    public void Day_start_survives_clock_change()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var t = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromHours(25), LocalClock.DayStart(t, 0, zone) - LocalClock.DayStart(t, -1, zone));
        Assert.Equal(TimeSpan.FromHours(24), LocalClock.DayStart(t, 1, zone) - LocalClock.DayStart(t, 0, zone));
    }

    [Fact]
    public void Unknown_events_go_to_other_and_stay_out_of_summary()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "неизвестный.узел", 10, 1)));
        var other = report.Items.Single(i => i.Kind == UptimeKind.Other);
        Assert.Equal("other", other.Group);
        Assert.Equal("неизвестный.узел", other.Name);
        Assert.Equal(7, report.Summary.Count);   // 5 сервисов + 2 сайта
        Assert.Equal(0, report.Summary.Failures);
        Assert.Equal(100, report.Summary.Availability, 6);
        Assert.Equal(0, report.Summary.DownMinutes);
    }

    [Fact]
    public void Summary_downtime_is_union_not_sum()
    {
        // Два сервиса молчат одновременно с 5 до 3 ч назад: что-то не работало 120 минут, а не 240
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 5, 3), Ev("TargetDown", "spb:9180", 5, 3)));
        Assert.Equal(120, report.Summary.DownMinutes, 1);
        Assert.Equal(2, report.Summary.Failures);
        Assert.Equal(100, report.Summary.AverageResponseMs);
    }

    [Fact]
    public void Silent_server_turns_last_day_gray_unless_it_has_its_own_alert()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 2, null)), ["spb"]);
        Assert.Equal(DayState.None, report.Find("caddy_spb/spb")!.Days[^1].State);
        Assert.True(report.Find("caddy_spb/spb")!.Stale);
        Assert.False(report.Find("node_spb/spb")!.Stale);
        Assert.Equal(DayState.Bad, report.Find("node_spb/spb")!.Days[^1].State);   // свой алерт: 2 ч простоя, день красный
    }

    [Fact]
    public void Events_before_window_are_clipped()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 24 * 40, 24 * 29.5)));
        var item = report.Find("node_spb/spb")!;
        Assert.True(item.DownMinutes < 24 * 60);   // кусок до начала окна не считается
    }

    [Fact]
    public async Task Design_sample_matches_the_mockup()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "docs", "design", "karman", "data"))) dir = dir.Parent;
        var data = new FixtureRyndaData(Path.Combine(dir!.FullName, "docs", "design", "karman", "data"));
        var snap = await UptimeSnapshot.LoadAsync(data, TestContext.Current.CancellationToken);
        var sum = snap.Report.Summary;
        Assert.Equal(59, sum.Count);
        Assert.Equal(101, sum.Failures);
        Assert.Equal("98,80 %", UptimeText.Percent(sum.Availability));
        Assert.Equal("2 д 20 ч", UptimeText.Duration(sum.DownMinutes));
        Assert.Equal(140, Math.Round(sum.AverageResponseMs!.Value));
        Assert.Equal(0, sum.NowDown);
        Assert.Equal(68, snap.Report.Items.Count);
    }

    [Fact]
    public void Formatting_keeps_numbers_with_units_together()
    {
        Assert.Equal("100 %", UptimeText.Percent(99.999));
        Assert.Equal("99,08 %", UptimeText.Percent(99.08));
        Assert.Equal("< 1 мин", UptimeText.Duration(0.2));
        Assert.Equal("45 мин", UptimeText.Duration(45));
        Assert.Equal("3 ч 5 мин", UptimeText.Duration(185));
        Assert.Equal("сбоя", UptimeText.Plural(3, "сбой", "сбоя", "сбоев"));
        Assert.Equal("сбоев", UptimeText.Plural(11, "сбой", "сбоя", "сбоев"));
    }

    [Fact]
    public void Rule_description_drops_placeholders()
    {
        var d = new Dictionary<string, string> { ["R"] = "Цель «{{ $labels.job }}» не отвечает, цель {{ $labels.instance }} ,упала" };
        Assert.Equal("Цель не отвечает, цель …,упала", UptimeText.Describe("R", d));
        Assert.Equal("Unknown", UptimeText.Describe("Unknown", d));
    }

    // ---------- текущее состояние по проверке, экземпляры, неполная история ----------

    [Fact]
    public void Check_down_without_open_alert_is_down_now()
    {
        var s = Services([new ServiceStatus("node_spb/spb", "Node · SPB", "node_spb", "spb", false)], [new SiteStatus("https://mb.deev.su/", "mb", false, 100, null)]);
        var report = Uptime.Compute(s, History());
        Assert.True(report.Find("node_spb/spb")!.NowDown);
        Assert.True(report.Find("mb.deev.su")!.NowDown);
        Assert.Equal(2, report.Summary.NowDown);
        Assert.Equal(2, report.NowDownItems.Count());
    }

    [Fact]
    public void Check_without_result_is_no_data_not_ok_and_not_down()
    {
        var s = Services([new ServiceStatus("node_spb/spb", "Node · SPB", "node_spb", "spb", null), Svc("caddy_spb", "spb")]);
        var report = Uptime.Compute(s, History());
        var item = report.Find("node_spb/spb")!;
        Assert.True(item.NowNoData);
        Assert.False(item.NowDown);
        Assert.False(report.Find("caddy_spb/spb")!.NowNoData);
        Assert.Equal(1, report.Summary.NoData);
        Assert.Equal(0, report.Summary.NowDown);
        Assert.True(new ServiceRow(item).DotOff);
    }

    [Fact]
    public void Instances_of_one_job_stay_separate()
    {
        var s = Services([
            new ServiceStatus("compile/dorm/a", "Worker · Дом", "compile", "dorm", true),
            new ServiceStatus("compile/dorm/b", "Worker 2 · Дом", "compile", "dorm", false),
            new ServiceStatus("compile/spb/c", "Worker · SPB", "compile", "spb", true)]);
        var report = Uptime.Compute(s, History());
        Assert.Equal(3, report.Current.Count());
        Assert.Equal(3, report.Summary.Count);
        Assert.Equal(["compile/dorm/a", "compile/dorm/b", "compile/spb/c"], report.Current.Select(i => i.Key).Order());
        Assert.Equal(1, report.Summary.NowDown);
        Assert.True(report.Find("compile/dorm/b")!.NowDown);
        Assert.False(report.Find("compile/dorm/a")!.NowDown);
    }

    [Fact]
    public void Event_goes_to_the_named_instance_when_job_has_many()
    {
        var s = Services([
            new ServiceStatus("worker/dorm/a", "N · Дом", "worker", "dorm", true),
            new ServiceStatus("worker/dorm/b", "N · Дом", "worker", "dorm", true)]);
        var report = Uptime.Compute(s, History(Ev("TargetDown", "dorm:8001", 3, 2) with { Item = "worker/dorm/b" }));
        Assert.Equal(1, report.Find("worker/dorm/b")!.Failures);
        Assert.Equal(0, report.Find("worker/dorm/a")!.Failures);
    }

    [Fact]
    public void Missing_history_marks_report_incomplete()
    {
        var full = Uptime.Compute(Basic(), History());
        Assert.False(full.Incomplete);
        var gaps = Uptime.Compute(Basic(), new AlertHistoryResponse(30, 60, Now.AddDays(-30), Now, [], 90));
        Assert.True(gaps.Incomplete);
        Assert.Equal(90, gaps.MissingMinutes);
        var byEvent = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 3, 2) with { HasGaps = true }));
        Assert.True(byEvent.Incomplete);
        var unknown = Uptime.Compute(Basic(), new AlertHistoryResponse(30, 60, Now.AddDays(-30), Now, []));
        Assert.True(unknown.Incomplete);   // API не подтвердил полноту — это не «пропусков нет»
    }

    [Fact]
    public void Event_that_fits_several_instances_is_not_counted_for_each()
    {
        var s = Services([
            new ServiceStatus("node_spb/spb/a", "N · SPB", "node_spb", "spb", true),
            new ServiceStatus("node_spb/spb/b", "N · SPB 2", "node_spb", "spb", true)]);
        var report = Uptime.Compute(s, History(Ev("TargetDown", "spb:9100", 3, 2)));
        Assert.Equal(0, report.Find("node_spb/spb/a")!.Failures);
        Assert.Equal(0, report.Find("node_spb/spb/b")!.Failures);
        var unclear = Assert.Single(report.Items, i => i.Kind == UptimeKind.Other);
        Assert.Equal(1, unclear.Failures);
    }

    [Fact]
    public void Gap_interval_is_approximate_and_excluded_from_mean_recovery()
    {
        var report = Uptime.Compute(Basic(), History(
            Ev("TargetDown", "spb:9100", 10, 9),                            // 60 мин, точно
            Ev("TargetDown", "spb:9100", 8, 4) with { HasGaps = true }));   // 240 мин, с пропусками
        var item = report.Find("node_spb/spb")!;
        Assert.Equal(2, item.Down.Count);
        Assert.Single(item.Down, i => i.Approx);
        Assert.Equal(60, item.MeanRecoveryMinutes!.Value, 1);
    }

    [Fact]
    public void Ui_texts_note_incomplete_history()
    {
        var report = Uptime.Compute(Basic(), new AlertHistoryResponse(30, 60, Now.AddDays(-30), Now, [Ev("TargetDown", "spb:9100", 3, 2) with { HasGaps = true }], 45));
        var snap = new UptimeSnapshot(report, [], new Dictionary<string, string>(), new Dictionary<string, string>(), true, Now);
        var detail = new ServiceDetailViewModel(Session(), new FixtureRyndaData(DataDir()), "node_spb/spb", snap);
        Assert.Contains("история неполная", detail.Tiles.First(t => t.Label == "Доступность").Hint);
        Assert.StartsWith("≈", detail.Intervals[0].Duration);
    }

    static AppSession Session() => new(new FixtureRyndaData(DataDir()), new FixtureAccount(), new SettingsStore(Path.Combine(Path.GetTempPath(), "rynda-up-" + Guid.NewGuid().ToString("N"))), post: a => a());

    static string DataDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var c = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
            if (Directory.Exists(c)) return c;
        }
        throw new DirectoryNotFoundException();
    }

    // ---------- фильтры и группы списка ----------

    static ServerStatus Server(string id, string title) => new(id, title, true, 1, 1, 1, null, null, null, null);

    [Fact]
    public void Filters_by_kind_and_server()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9100", 2, 1)));
        var items = report.Items;
        Assert.Equal(5, ServiceList.Count(items, ServiceFilter.Services));
        Assert.Equal(2, ServiceList.Count(items, ServiceFilter.Sites));
        Assert.Equal(1, ServiceList.Count(items, ServiceFilter.Problems));
        Assert.Equal(7, ServiceList.Count(items, ServiceFilter.All));
        Assert.Equal(3, items.Count(i => ServiceList.Matches(i, ServiceFilter.All, "spb")));
        Assert.Single(items, i => ServiceList.Matches(i, ServiceFilter.Problems, "spb"));
        Assert.DoesNotContain(items, i => ServiceList.Matches(i, ServiceFilter.Sites, "spb"));
    }

    [Fact]
    public void Groups_follow_server_order_then_sites_then_other_with_failed_first()
    {
        var report = Uptime.Compute(Basic(), History(Ev("TargetDown", "spb:9180", 2, null), Ev("TargetDown", "неизвестный.узел", 3, 2)));
        var groups = ServiceList.Group(report.Items, [Server("dorm", "Домашний сервер"), Server("spb", "Санкт-Петербург")], i => new ServiceRow(i));
        Assert.Equal(["DORM · Домашний сервер", "SPB · Санкт-Петербург", "Без сервера", "Сайты", "Прочее"], groups.Select(g => g.Title));
        var spb = groups[1].Rows.Select(r => r.Key).ToList();
        Assert.Equal("caddy_spb/spb", spb[0]);   // упавший — сверху
        Assert.Equal(3, spb.Count);
        Assert.Equal(["postgresql_dorm/dorm"], groups[0].Rows.Select(r => r.Key));
        Assert.Equal(["blackbox_ssh/"], groups[2].Rows.Select(r => r.Key));
    }
}
