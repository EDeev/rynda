using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class NotificationPolicyTests
{
    static readonly DateTime Noon = new(2026, 12, 2, 12, 0, 0);
    static readonly DateTime Night = new(2026, 12, 2, 23, 30, 0);
    static readonly DateTime EarlyMorning = new(2026, 12, 3, 3, 0, 0);

    static NotificationDecision Decide(string? rule, AppSettings settings, DateTime at, string? severity = "warning", bool serverSilent = false) =>
        NotificationPolicy.Decide(rule, severity, serverSilent, settings, at);

    [Theory]
    [InlineData("TargetDown", NotificationCategory.ServerDown)]
    [InlineData("HostDown", NotificationCategory.ServerDown)]
    [InlineData("BlackboxProbeFailed", NotificationCategory.SiteDown)]
    [InlineData("HttpBadStatus", NotificationCategory.SiteDown)]
    [InlineData("ServiceDown", NotificationCategory.SiteDown)]
    [InlineData("RemnawaveDown", NotificationCategory.SiteDown)]
    [InlineData("VpnEntryDownExtra", NotificationCategory.SiteDown)]
    [InlineData("SSLCertExpiringSoon", NotificationCategory.Certificate)]
    [InlineData("SSLCertExpired", NotificationCategory.Certificate)]
    [InlineData("DiskSpaceLow", NotificationCategory.DiskMemory)]
    [InlineData("DiskWillFillIn24h", NotificationCategory.DiskMemory)]
    [InlineData("MemoryPressure", NotificationCategory.DiskMemory)]
    [InlineData("SwapNearlyFull", NotificationCategory.DiskMemory)]
    [InlineData("BlackboxSlowProbe", NotificationCategory.Slow)]
    [InlineData("DaviSlowLLM", NotificationCategory.Slow)]
    [InlineData("VpnProbeStale", NotificationCategory.Unknown)]
    [InlineData("", NotificationCategory.Unknown)]
    [InlineData(null, NotificationCategory.Unknown)]
    public void Rule_names_map_to_categories(string? rule, NotificationCategory expected) =>
        Assert.Equal(expected, NotificationPolicy.CategoryOf(rule));

    [Fact]
    public void Defaults_show_everything_except_slow()
    {
        var s = new AppSettings();
        foreach (var rule in new[] { "TargetDown", "BlackboxProbeFailed", "SSLCertExpired", "DiskFull", "Unheard" })
            Assert.Equal(NotificationDecision.Show, Decide(rule, s, Noon));
        Assert.Equal(NotificationDecision.Drop, Decide("BlackboxSlowProbe", s, Noon));
    }

    [Theory]
    [InlineData("TargetDown")]
    [InlineData("BlackboxProbeFailed")]
    [InlineData("SSLCertExpiringSoon")]
    [InlineData("DiskSpaceLow")]
    [InlineData("BlackboxSlowProbe")]
    public void Each_category_can_be_switched_off_and_on(string rule)
    {
        var off = new AppSettings { NotifyDown = false, NotifySite = false, NotifyCert = false, NotifyDisk = false, NotifySlow = false };
        var on = new AppSettings { NotifyDown = true, NotifySite = true, NotifyCert = true, NotifyDisk = true, NotifySlow = true };
        Assert.Equal(NotificationDecision.Drop, Decide(rule, off, Noon));
        Assert.Equal(NotificationDecision.Show, Decide(rule, on, Noon));
    }

    [Fact]
    public void Switching_one_category_off_leaves_the_others()
    {
        var s = new AppSettings { NotifyCert = false };
        Assert.Equal(NotificationDecision.Drop, Decide("SSLCertExpired", s, Noon));
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, Noon));
    }

    [Fact]
    public void Unknown_category_is_shown_even_if_everything_is_off()
    {
        var s = new AppSettings { NotifyDown = false, NotifySite = false, NotifyCert = false, NotifyDisk = false };
        Assert.Equal(NotificationDecision.Show, Decide("SomethingNew", s, Noon));
        Assert.Equal(NotificationDecision.Show, Decide(null, s, Noon));
    }

    [Fact]
    public void Resolved_message_follows_the_category_of_its_problem()
    {
        var message = new NotificationEvent(1, "f", "SSLCertExpired", "resolved", null, null, "warning", "В норме", "ok", false,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        Assert.Equal(NotificationDecision.Drop, NotificationPolicy.Decide(message, new AppSettings { NotifyCert = false }, Noon));
        Assert.Equal(NotificationDecision.Show, NotificationPolicy.Decide(message, new AppSettings(), Noon));
    }

    [Fact]
    public void Server_silent_flag_is_kept()
    {
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", new AppSettings(), Noon, serverSilent: true));
    }

    static AppSettings Quiet(bool silent = false, string from = "23:00", string to = "07:00") =>
        new() { QuietEnabled = true, QuietFrom = from, QuietTo = to, QuietSilent = silent };

    [Fact]
    public void Quiet_hours_without_saved_time_use_the_times_shown_on_screen()
    {
        var s = new AppSettings { QuietEnabled = true };   // включили, время не трогали: экран показывает 23:00–07:00
        Assert.True(NotificationPolicy.InQuietHours(s.QuietFrom ?? NotificationPolicy.DefaultQuietFrom, s.QuietTo ?? NotificationPolicy.DefaultQuietTo,
            new DateTime(2026, 12, 2, 23, 30, 0)));
        Assert.NotEqual(NotificationDecision.Show,
            NotificationPolicy.Decide("TargetDown", "critical", false, s, new DateTime(2026, 12, 2, 23, 30, 0)));
        Assert.Equal(NotificationDecision.Show,
            NotificationPolicy.Decide("TargetDown", "critical", false, s, new DateTime(2026, 12, 2, 12, 0, 0)));
    }

    [Fact]
    public void Quiet_hours_crossing_midnight()
    {
        var s = Quiet(silent: true);
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", s, Night));
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", s, EarlyMorning));
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, Noon));
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", s, new DateTime(2026, 12, 2, 23, 0, 0)));
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, new DateTime(2026, 12, 2, 7, 0, 0)));
    }

    [Fact]
    public void Quiet_hours_inside_one_day()
    {
        var s = Quiet(silent: true, from: "13:00", to: "15:00");
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", s, new DateTime(2026, 12, 2, 14, 0, 0)));
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, Noon));
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, Night));
    }

    [Fact]
    public void Quiet_hours_off_do_nothing()
    {
        var s = Quiet(silent: true) with { QuietEnabled = false };
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", s, Night));
    }

    [Fact]
    public void Quiet_without_silent_channel_drops_noncritical_but_delivers_critical_silently()
    {
        var s = Quiet(silent: false);
        Assert.Equal(NotificationDecision.Drop, Decide("DiskSpaceLow", s, Night, severity: "warning"));
        Assert.Equal(NotificationDecision.ShowSilently, Decide("TargetDown", s, Night, severity: "critical"));
    }

    [Fact]
    public void Quiet_hours_apply_to_unknown_category_but_never_drop_critical()
    {
        Assert.Equal(NotificationDecision.ShowSilently, Decide("Mystery", Quiet(silent: true), Night));
        Assert.Equal(NotificationDecision.ShowSilently, Decide("Mystery", Quiet(), Night, severity: "critical"));
    }

    [Fact]
    public void Disabled_category_is_dropped_even_in_quiet_hours()
    {
        Assert.Equal(NotificationDecision.Drop, Decide("BlackboxSlowProbe", Quiet(silent: true), Night));
    }

    /* Неверное время — тихих часов нет; не заданное время — то, что показывает экран (отдельный тест выше) */
    [Theory]
    [InlineData("25:00", "07:00")]
    [InlineData("23:00", "soon")]
    [InlineData("08:00", "08:00")]
    public void Broken_quiet_times_mean_no_quiet_hours(string? from, string? to) =>
        Assert.Equal(NotificationDecision.Show, Decide("TargetDown", Quiet(true, from!, to!), Night));
}

public sealed class SessionConnectorTests
{
    [Fact]
    public async Task Restart_cancels_previous_run_and_never_overlaps()
    {
        var running = 0;
        var maxRunning = 0;
        var started = new List<int>();
        var connector = new SessionConnector(async ct =>
        {
            var n = Interlocked.Increment(ref running);
            lock (started) { started.Add(n); maxRunning = Math.Max(maxRunning, n); }
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Interlocked.Decrement(ref running); }
        });

        connector.Restart();
        connector.Restart();
        connector.Restart();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(1, Volatile.Read(ref running));
        Assert.Equal(1, maxRunning);

        connector.Stop();
        await connector.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, running);
    }

    [Fact]
    public async Task Restart_after_the_stream_ended_starts_a_new_one()
    {
        var starts = 0;
        var connector = new SessionConnector(_ =>
        {
            Interlocked.Increment(ref starts);
            return Task.CompletedTask;   // как поток после 401: завершился сам
        });
        connector.Restart();
        await connector.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        connector.Restart();
        await connector.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task Run_after_dispose_is_not_started()
    {
        var starts = 0;
        var connector = new SessionConnector(_ => { Interlocked.Increment(ref starts); return Task.CompletedTask; });
        connector.Dispose();
        connector.Restart();
        await connector.Completion;
        Assert.Equal(0, starts);
    }
}
