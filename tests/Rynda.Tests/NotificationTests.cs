using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Api.Notifications;
using Rynda.Core;
using Rynda.Push;

namespace Rynda.Tests;

public sealed class NotificationTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Uptime = Now.AddHours(-2);

    [Fact]
    public async Task RepeatedSnapshotsProduceOneFiringAndOneConfirmedResolution()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();

        await Apply(api, 0, []);
        await Apply(api, 45, [alert]);
        await Apply(api, 90, [alert]);
        await Apply(api, 135, []);
        Assert.Equal(new[] { "firing" }, await Statuses(api));
        await Apply(api, 180, []);
        await Apply(api, 225, []);

        Assert.Equal(new[] { "firing", "resolved" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var resolved = await db.AlertEvents.SingleAsync(x => x.Status == "resolved", TestContext.Current.CancellationToken);
        Assert.Equal(Now.AddSeconds(135), resolved.EndsAt);
        Assert.Equal(2, await db.AlertNotificationDeliveries.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnAlertWithoutANameIsSkippedWithoutBreakingThePoll()
    {
        await using var api = await ApiFactory.StartAsync();
        var nameless = new AlertmanagerAlert("ffeeddccbbaa9988", Now.AddMinutes(-5), Now.AddMinutes(5),
            new Dictionary<string, string> { ["server"] = "dorm" }, new Dictionary<string, string>(),
            new AlertmanagerAlertStatus("active", [], []));

        await Apply(api, 0, []);
        await Apply(api, 45, [nameless, Alert()]);

        Assert.Equal(new[] { "firing" }, await Statuses(api));
    }

    [Fact]
    public async Task AGapDiscardsThePreviousMissingConfirmation()
    {
        await using var api = await ApiFactory.StartAsync();

        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        await Apply(api, 90, []);
        await Apply(api, 240, []);

        Assert.Equal(new[] { "firing" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var gap = await db.DataGaps.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(Now.AddSeconds(90), gap.StartedAt);
        Assert.Equal(Now.AddSeconds(240), gap.EndedAt);
    }

    [Fact]
    public async Task AnExistingAlertAtFirstStartupBuildsHistoryWithoutNotificationBackfill()
    {
        await using var api = await ApiFactory.StartAsync();

        await Apply(api, 0, [Alert()]);
        await Apply(api, 45, []);
        await Apply(api, 90, []);

        Assert.Equal(new[] { "firing", "resolved" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        Assert.Empty(await db.AlertNotificationDeliveries.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BaselineTracksAnOpenEventThatWasAlreadyInHistory()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertEvents.Add(new AlertEvent { Fingerprint = alert.Fingerprint, StartsAt = alert.StartsAt,
                ReceivedAt = alert.StartsAt, AlertName = "HostDown", Status = "firing" });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Apply(api, 0, [alert]);
        await Apply(api, 45, []);
        await Apply(api, 90, []);

        Assert.Equal(new[] { "firing", "resolved" }, await Statuses(api));
    }

    [Fact]
    public async Task SuppressingAnActiveAlertDoesNotResolveIt()
    {
        await using var api = await ApiFactory.StartAsync();

        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        await Apply(api, 90, [Alert("suppressed")]);
        await Apply(api, 135, [Alert("suppressed")]);
        await Apply(api, 180, [Alert()]);

        Assert.Equal(new[] { "firing" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        Assert.Equal(1, await db.AlertNotificationDeliveries.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReappearingFingerprintWithNewSourceTimestampAfterRestartDoesNotFireTwice()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();

        await Apply(api, 0, []);
        await Apply(api, 45, [alert]);
        await Apply(api, 90, []);
        var replacement = alert with { StartsAt = Now.AddSeconds(100) };
        var restarted = Now.AddSeconds(100);
        await Apply(api, 240, [replacement], restarted, Evidence(240, [alert]));
        await Apply(api, 285, [replacement], restarted, Evidence(285, [alert]));

        Assert.Equal(new[] { "firing" }, await Statuses(api));
    }

    [Fact]
    public async Task MissingAlertNeedsTwoFreshSuccessfulEvaluationsWithoutItsInstance()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();

        await Apply(api, 0, []);
        await Apply(api, 45, [alert]);
        await Apply(api, 90, [], evidence: Evidence(90, [alert]));
        await Apply(api, 135, [], evidence: Evidence(135, [alert]));
        await Apply(api, 180, [], prometheusUnavailable: true);
        await Apply(api, 225, [], evidence: Evidence(225, [], healthy: false));
        await Apply(api, 270, [], evidence: Evidence(170, []));
        Assert.Equal(new[] { "firing" }, await Statuses(api));

        await Apply(api, 315, []);
        await Apply(api, 345, [], evidence: Evidence(315, []));
        Assert.Equal(new[] { "firing" }, await Statuses(api));
        await Apply(api, 360, []);

        Assert.Equal(new[] { "firing", "resolved" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var ct = TestContext.Current.CancellationToken;
        Assert.Null((await db.AlertEvents.SingleAsync(x => x.Status == "resolved", ct)).EndsAt);
        Assert.True(await db.DataGaps.AnyAsync(x => x.Reason == "alert_state_unknown", ct));
        Assert.Equal(2, await db.AlertNotificationDeliveries.CountAsync(ct));
    }

    [Fact]
    public async Task FreshRecurrenceAfterInterruptedAlertmanagerPollOpensAnotherEpisode()
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var alert = Alert();
        await Apply(api, 45, [alert]);
        var recurrence = alert with { StartsAt = Now.AddSeconds(100) };
        await Apply(api, 135, [recurrence], interrupted: true);
        await Apply(api, 180, [recurrence]);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(2, await db.AlertEvents.CountAsync(x => x.Status == "firing", ct));
        Assert.Null((await db.AlertEvents.SingleAsync(x => x.Status == "resolved", ct)).EndsAt);
        Assert.Equal(new[] { "firing", "firing" }, await db.AlertNotificationDeliveries.OrderBy(x => x.Id)
            .Select(x => x.AlertEvent.Status).ToArrayAsync(ct));
    }

    [Fact]
    public async Task FirstPrometheusEvidenceCanConfirmARecurrenceAfterTheOldAlertWasObserved()
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var alert = Alert();
        await Apply(api, 45, [alert], prometheusUnavailable: true);
        var recurrence = alert with { StartsAt = Now.AddSeconds(70) };
        await Apply(api, 90, [recurrence], prometheusUnavailable: true);
        await Apply(api, 135, [recurrence]);
        await Apply(api, 180, [recurrence]);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(2, await db.AlertEvents.CountAsync(x => x.Status == "firing", ct));
        Assert.Null((await db.AlertEvents.SingleAsync(x => x.Status == "resolved", ct)).EndsAt);
        Assert.Equal(2, await db.AlertNotificationDeliveries.CountAsync(ct));
    }

    [Fact]
    public async Task AFirstMatchingEvaluationCanConfirmTheAlreadyObservedContinuousAlert()
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var alert = Alert();
        await Apply(api, 45, [alert], prometheusUnavailable: true);
        var remapped = alert with { StartsAt = Now.AddSeconds(70) };
        await Apply(api, 90, [remapped], evidence: Evidence(90, [alert]));
        await Apply(api, 135, [remapped], evidence: Evidence(135, [alert]));
        Assert.Equal(new[] { "firing" }, await Statuses(api));

        await Apply(api, 180, []);
        await Apply(api, 225, []);
        Assert.Equal(new[] { "firing", "resolved" }, await Statuses(api));
    }

    [Fact]
    public async Task FirstEvidenceBetweenOriginalStartAndLastSightingLeavesTheOccurrenceUnknown()
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var alert = Alert();
        await Apply(api, 45, [alert], prometheusUnavailable: true);
        var remapped = alert with { StartsAt = Now.AddSeconds(70) };
        var possibleRecurrence = alert with { StartsAt = Now.AddSeconds(30) };
        await Apply(api, 90, [remapped], evidence: Evidence(90, [possibleRecurrence]));
        await Apply(api, 135, [remapped], evidence: Evidence(135, [possibleRecurrence]));
        await Apply(api, 180, []);
        await Apply(api, 225, []);

        Assert.Equal(new[] { "firing" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var observation = await db.ObservedAlerts.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Null(observation.PrometheusRuleKey);
        Assert.NotNull(observation.UnknownSince);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstEvidenceAfterEitherSourceRestartDoesNotInventAnotherFiring(bool restartPrometheus)
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var alert = Alert();
        await Apply(api, 45, [alert], prometheusUnavailable: true);
        var restart = Now.AddSeconds(60);
        var remapped = alert with { StartsAt = Now.AddSeconds(90) };
        var alertmanager = restartPrometheus ? Uptime : restart;
        var prometheus = restartPrometheus ? restart : Uptime;
        await Apply(api, 225, [remapped], alertmanager, Evidence(225, [remapped], startedAt: prometheus));
        await Apply(api, 270, [remapped], alertmanager, Evidence(270, [remapped], startedAt: prometheus));
        Assert.Equal(new[] { "firing" }, await Statuses(api));
    }

    [Fact]
    public async Task StaleAlertmanagerSightingAfterPrometheusRestartDoesNotProveContinuousRuntime()
    {
        await using var api = await ApiFactory.StartAsync();
        await Apply(api, 0, []);
        var old = Alert() with { StartsAt = Now };
        await Apply(api, 15, [old], prometheusUnavailable: true);
        var restarted = Now.AddSeconds(30);
        await Apply(api, 45, [old], prometheusUnavailable: true);
        var remapped = old with { StartsAt = Now.AddSeconds(90) };
        await Apply(api, 120, [remapped], evidence: Evidence(120, [remapped], startedAt: restarted));
        await Apply(api, 165, [remapped], evidence: Evidence(165, [remapped], startedAt: restarted));

        Assert.Equal(new[] { "firing" }, await Statuses(api));
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var observation = await db.ObservedAlerts.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Null(observation.PrometheusRuleKey);
        Assert.NotNull(observation.UnknownSince);
    }

    [Fact]
    public async Task PrometheusWarmupAndPendingInstanceAfterRestartDoNotResolveOldFiring()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();
        await Apply(api, 0, []);
        await Apply(api, 45, [alert]);
        await Apply(api, 90, []);
        var restarted = Now.AddSeconds(100);
        await Apply(api, 135, [], evidence: Evidence(135, [], startedAt: restarted));
        await Apply(api, 180, [], evidence: Evidence(180, [alert], startedAt: restarted, state: "pending"));
        Assert.Equal(new[] { "firing" }, await Statuses(api));

        var restored = alert with { StartsAt = Now.AddSeconds(200) };
        await Apply(api, 225, [restored], evidence: Evidence(225, [restored], startedAt: restarted));
        await Apply(api, 270, [restored], evidence: Evidence(270, [restored], startedAt: restarted));
        Assert.Equal(new[] { "firing" }, await Statuses(api));
    }

    [Fact]
    public async Task ExternalAlertCannotBeResolvedByAnUnrelatedInstanceOfASameNamedRule()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = Alert();
        var other = alert with { Labels = new Dictionary<string, string> { ["alertname"] = "HostDown", ["server"] = "ams" } };

        await Apply(api, 0, []);
        await Apply(api, 45, [alert], evidence: Evidence(45, [other]));
        await Apply(api, 90, []);
        await Apply(api, 135, []);

        Assert.Equal(new[] { "firing" }, await Statuses(api));
    }

    [Fact]
    public async Task ResolvedOnlyPushIsQueuedForTheRegisteredAndroidDevice()
    {
        await using var api = await ApiFactory.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        await api.SetPasswordAsync("test-permanent-password", temporary: false);
        using var client = api.Anonymous();
        using var login = await client.PostAsJsonAsync("/rynda/api/auth/login",
            new { password = "test-permanent-password", deviceName = "Phone", platform = "android" }, ct);
        var auth = await login.Content.ReadFromJsonAsync<Rynda.Core.LoginResponse>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
        using var registered = await client.PutAsJsonAsync("/rynda/api/devices/current/push",
            new { fcmToken = "sample_registration_token", firing = false, resolved = true }, ct);
        Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
        using var updated = await client.PutAsJsonAsync("/rynda/api/devices/current/push",
            new PushRegistrationRequest("refreshed_registration_token"), ct);
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);

        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        await Apply(api, 90, []);
        await Apply(api, 135, []);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var statuses = await db.AlertNotificationDeliveries.Where(x => x.DeviceId == auth.DeviceId)
            .Select(x => x.AlertEvent.Status).ToListAsync(ct);
        Assert.Equal(new[] { "resolved" }, statuses);
    }

    [Fact]
    public async Task FcmUsesHighPriorityIdOnlyAndHonorsRateLimit()
    {
        using var handler = new FirebaseHttpFake((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(new Uri("https://fcm.googleapis.com/v1/projects/rynda-fixture/messages:send"), request.RequestUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("fixture-access-token", request.Headers.Authorization?.Parameter);
            var message = body.GetProperty("message");
            Assert.Equal("fixture-device-token", message.GetProperty("token").GetString());
            Assert.False(message.TryGetProperty("notification", out _));
            var android = message.GetProperty("android");
            Assert.Equal("high", android.GetProperty("priority").GetString());
            Assert.Equal("55s", android.GetProperty("ttl").GetString());
            var data = message.GetProperty("data");
            Assert.Equal("73", data.GetProperty("id").GetString());
            Assert.Single(data.EnumerateObject());

            var result = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            result.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(95));
            return result;
        });
        using var http = handler.CreateClient("");
        var sender = new FcmClient(http, new FirebaseAccessFake(), "rynda-fixture", TimeProvider.System);

        var outcome = await sender.SendAsync("fixture-device-token", new Dictionary<string, string> { ["id"] = "73" }, 55, TestContext.Current.CancellationToken);
        Assert.Equal(FcmDisposition.Retry, outcome.Disposition);
        Assert.Equal(TimeSpan.FromSeconds(95), outcome.RetryAfter);
    }

    [Fact]
    public async Task RetriedFiringBlocksLaterPushForItsFingerprintButNotItsSignalRBroadcast()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new NotificationClock();
        var sender = new FcmRetryFake();
        await using var api = await ApiFactory.StartAsync([], services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IPushSender>(sender);
        });
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Devices.Add(new Device { Name = "Phone", Platform = "android", FcmToken = "test-token", TokenHash = [1], CreatedAt = Now });
            await db.SaveChangesAsync(ct);
        }

        var dispatcher = ActivatorUtilities.CreateInstance<NotificationDispatcher>(api.Services);
        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        clock.Current = Now.AddSeconds(46);
        Assert.Equal(2, await Drain());
        var firingId = Assert.Single(sender.Calls);

        await Apply(api, 90, []);
        await Apply(api, 135, []);
        clock.Current = Now.AddSeconds(136);
        Assert.Equal(1, await Drain());
        Assert.Equal(new[] { firingId }, sender.Calls);

        clock.Current = Now.AddSeconds(142);
        Assert.Equal(2, await Drain());
        using var readScope = api.Services.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<RyndaDb>();
        var resolvedId = await readDb.AlertEvents.Where(x => x.Status == "resolved").Select(x => x.Id).SingleAsync(ct);
        Assert.Equal(new[] { firingId, firingId, resolvedId }, sender.Calls);

        async Task<int> Drain()
        {
            for (var i = 0; i < 5; i++)
            {
                using var scope = api.Services.CreateScope();
                if (!await dispatcher.DeliverNextAsync(scope.ServiceProvider, ct)) return i;
            }
            throw new InvalidOperationException("Очередь теста не опустела");
        }
    }

    [Fact]
    public async Task NotificationDetailsRequireTheQueuedDeviceAndAValidDeliveryWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new NotificationClock();
        await using var api = await ApiFactory.StartAsync([], services => services.AddSingleton<TimeProvider>(clock));
        await api.SetPasswordAsync("test-permanent-password", temporary: false);
        using var intended = await Android("Intended");
        using var other = await Android("Other");
        using (var register = await intended.PutAsJsonAsync("/rynda/api/devices/current/push", new PushRegistrationRequest("fixture"), ct))
            register.EnsureSuccessStatusCode();

        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        clock.Current = Now.AddSeconds(46);
        using (var register = await other.PutAsJsonAsync("/rynda/api/devices/current/push", new PushRegistrationRequest("other-fixture"), ct))
            register.EnsureSuccessStatusCode();
        using var scope = api.Services.CreateScope();
        var id = await scope.ServiceProvider.GetRequiredService<RyndaDb>().AlertEvents.Select(x => x.Id).SingleAsync(ct);
        var path = $"/rynda/api/notifications/{id}";
        using var response = await intended.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("HostDown", (await response.Content.ReadFromJsonAsync<NotificationEvent>(ct))?.AlertName);
        using var excluded = await other.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.NotFound, excluded.StatusCode);

        clock.Current = Now.AddSeconds(45).AddMinutes(15);
        using var expired = await intended.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);

        async Task<HttpClient> Android(string name)
        {
            var client = api.Anonymous();
            using var login = await client.PostAsJsonAsync("/rynda/api/auth/login",
                new { password = "test-permanent-password", deviceName = name, platform = "android" }, ct);
            login.EnsureSuccessStatusCode();
            var auth = await login.Content.ReadFromJsonAsync<LoginResponse>(ct);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
            return client;
        }
    }

    [Fact]
    public async Task SignalRUsesAndroidDeliveryPreferencesAndKeepsDesktopDefaults()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new NotificationClock();
        var hub = new CapturingHub();
        await using var api = await ApiFactory.StartAsync([], services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IHubContext<NotificationsHub>>(hub);
        });
        var resolvedOnly = Device("Android", """{"firing":false,"resolved":true}""", 1);
        var firingOnly = Device("android", """{"firing":true,"resolved":false}""", 2);
        var desktop = Device("linux", """{"firing":false,"resolved":false}""", 3);
        using (var seed = api.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Devices.AddRange(resolvedOnly, firingOnly, desktop);
            await db.SaveChangesAsync(ct);
        }

        await Apply(api, 0, []);
        await Apply(api, 45, [Alert()]);
        await Apply(api, 90, []);
        await Apply(api, 135, []);
        clock.Current = Now.AddSeconds(136);
        var dispatcher = ActivatorUtilities.CreateInstance<NotificationDispatcher>(api.Services);
        for (var i = 0; i < 2; i++)
        {
            using var send = api.Services.CreateScope();
            Assert.True(await dispatcher.DeliverNextAsync(send.ServiceProvider, ct));
        }

        Assert.Equal(new[] { "firing", "resolved" }, hub.Messages.Select(x => x.Status));
        Assert.True(hub.Messages[0].Users.SetEquals([firingOnly.Id.ToString(), desktop.Id.ToString()]));
        Assert.True(hub.Messages[1].Users.SetEquals([resolvedOnly.Id.ToString(), desktop.Id.ToString()]));

        static Device Device(string platform, string push, byte hash) => new() { Id = Guid.NewGuid(), Name = platform,
            Platform = platform, Push = push, TokenHash = [hash], CreatedAt = Now };
    }

    [Theory]
    [InlineData(19, false)]
    [InlineData(20, true)]
    [InlineData(23, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void QuietHoursApplyInOwnerTimeZoneAcrossMidnight(int utcHour, bool expected)
    {
        const string preferences = """{"start":"23:00","end":"09:00","timeZone":"Europe/Moscow"}""";
        var at = new DateTimeOffset(2026, 11, 27, utcHour, 0, 0, TimeSpan.Zero);
        Assert.Equal(expected, NotificationPreferences.IsQuiet(preferences, null, at));
    }

    static AlertmanagerAlert Alert(string state = "active") => new("aabbcc0011223344", Now.AddMinutes(-5),
        Now.AddMinutes(5), new Dictionary<string, string> { ["alertname"] = "HostDown", ["server"] = "dorm" },
        new Dictionary<string, string>(), new AlertmanagerAlertStatus(state, [], []));

    static PrometheusAlertEvidence Evidence(int seconds, IReadOnlyList<AlertmanagerAlert> alerts, bool healthy = true,
        DateTimeOffset? startedAt = null, string state = "firing") => new(startedAt ?? Uptime,
        [new("fixture/host-down", "HostDown", TimeSpan.FromSeconds(30), Now.AddSeconds(seconds), healthy,
            alerts.Select(a => new PrometheusAlertOccurrence(AlertReadService.LabelKey(a.Labels), state, a.StartsAt)).ToArray())]);

    static async Task Apply(ApiFactory api, int seconds, IReadOnlyList<AlertmanagerAlert> alerts, DateTimeOffset? uptime = null,
        PrometheusAlertEvidence? evidence = null, bool prometheusUnavailable = false, bool interrupted = false)
    {
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var state = new AlertStateChanges(db, Options.Create(new NotificationOptions()));
        await state.ApplyAsync(alerts, uptime ?? Uptime, Now.AddSeconds(seconds), TestContext.Current.CancellationToken, interrupted,
            prometheusUnavailable ? null : evidence ?? Evidence(seconds, alerts));
    }

    static async Task<string[]> Statuses(ApiFactory api)
    {
        using var scope = api.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RyndaDb>().AlertEvents.OrderBy(x => x.Id)
            .Select(x => x.Status).ToArrayAsync(TestContext.Current.CancellationToken);
    }

    sealed class FirebaseAccessFake : IFirebaseAccessToken
    {
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult("fixture-access-token");
    }

    sealed class CapturingHub : IHubContext<NotificationsHub>, IHubClients
    {
        public List<(string Status, HashSet<string> Users)> Messages { get; } = [];

        IHubClients IHubContext<NotificationsHub>.Clients => this;
        IGroupManager IHubContext<NotificationsHub>.Groups => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => new Delivery(this, userIds);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();

        sealed class Delivery(CapturingHub hub, IReadOnlyList<string> ids) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                Assert.Equal("alert", method);
                var message = Assert.IsType<NotificationEvent>(Assert.Single(args));
                hub.Messages.Add((message.Status, ids.ToHashSet()));
                return Task.CompletedTask;
            }
        }
    }

    sealed class NotificationClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    sealed class FcmRetryFake : IPushSender
    {
        public List<long> Calls { get; } = [];

        public Task<FcmResult> SendAsync(string token, byte[]? key, NotificationEvent message, int ttlSeconds, CancellationToken ct)
        {
            Calls.Add(message.Id);
            var result = Calls.Count == 1 ? new FcmResult(FcmDisposition.Retry, TimeSpan.FromSeconds(95)) : new(FcmDisposition.Delivered);
            return Task.FromResult(result);
        }
    }

    sealed class FirebaseHttpFake(Func<HttpRequestMessage, JsonElement, HttpResponseMessage> respond)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new("https://fcm.googleapis.com/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(ct), cancellationToken: ct);
            return respond(request, body.RootElement);
        }
    }
}
