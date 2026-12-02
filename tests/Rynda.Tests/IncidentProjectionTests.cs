using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Api.Notifications;
using Rynda.Api.Incidents;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class IncidentProjectionTests
{
    static readonly DateTimeOffset At = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Successful_alert_poll_projects_an_incident_and_missing_alert_is_not_recovery()
    {
        await using var api = await ApiFactory.StartAsync();
        var alert = new AlertmanagerAlert("source-occurrence", At.AddSeconds(-30), At.AddMinutes(5),
            new Dictionary<string, string> { ["alertname"] = "TargetDown", ["job"] = "postgresql_dorm",
                ["instance"] = "192.0.2.6:9187", ["server"] = "dorm" },
            null, new AlertmanagerAlertStatus("active", [], []));

        await ApplyAsync(api, At, [alert]);
        await ApplyAsync(api, At.AddSeconds(45), []);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var incident = await db.Incidents.SingleAsync(Ct);
        Assert.Equal(alert.StartsAt, incident.StartedAt);
        Assert.Null(incident.ResolvedAt);
        Assert.Equal(0, incident.Flaps);
        var eventLink = await db.IncidentEvents.SingleAsync(Ct);
        Assert.Equal(incident.Id, eventLink.IncidentId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Later_replica_joins_a_sighted_occurrence_in_live_polls_and_replay(bool exactFirstRecovery)
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Replica("first", -30, "warning");
        var second = Replica("second", 105, "critical");

        await ApplyAsync(api, At, [first], Evidence(At, [first]));
        await ApplyAsync(api, At.AddSeconds(45), [first], Evidence(At.AddSeconds(45), [first]));
        await ApplyAsync(api, At.AddSeconds(90), [first], Evidence(At.AddSeconds(90), [first]));
        await ApplyAsync(api, At.AddSeconds(135), [first, second], Evidence(At.AddSeconds(135), [first, second]));

        await ApplyAsync(api, At.AddSeconds(180), [second], exactFirstRecovery ? Evidence(At.AddSeconds(180), [second]) : null);
        await ApplyAsync(api, At.AddSeconds(225), [second], Evidence(At.AddSeconds(225), [second]));
        if (!exactFirstRecovery)
            await ApplyAsync(api, At.AddSeconds(270), [second], Evidence(At.AddSeconds(270), [second]));
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            var incident = Assert.Single(await db.Incidents.Where(row => row.MergedIntoId == null).ToListAsync(Ct));
            Assert.Null(incident.ConfirmedAt);
            Assert.Equal(0, incident.Flaps);
            Assert.Equal(3, await db.IncidentEvents.CountAsync(row => row.IncidentId == incident.Id, Ct));
        }

        var expectedEnd = At.AddSeconds(exactFirstRecovery ? 270 : 315);
        var expectedConfirmation = expectedEnd.AddSeconds(45);
        await ApplyAsync(api, expectedEnd, [], Evidence(expectedEnd, []));
        await ApplyAsync(api, expectedConfirmation, [], Evidence(expectedConfirmation, []));
        using var final = api.Services.CreateScope();
        var finalDb = final.ServiceProvider.GetRequiredService<RyndaDb>();
        var recovered = await finalDb.Incidents.SingleAsync(row => row.MergedIntoId == null, Ct);
        Assert.Equal(first.StartsAt, recovered.StartedAt);
        Assert.Equal(exactFirstRecovery ? expectedEnd : (DateTimeOffset?)null, recovered.ResolvedAt);
        Assert.Equal(expectedConfirmation, recovered.ConfirmedAt);
        Assert.Equal(0, recovered.Flaps);
        Assert.Equal(4, await finalDb.IncidentEvents.CountAsync(row => row.IncidentId == recovered.Id, Ct));
        Assert.False(await finalDb.IncidentOccurrences.AnyAsync(row => row.IsRepeat, Ct));

        var persistedFirstRecovery = await finalDb.AlertEvents.SingleAsync(row => row.Status == "resolved" && row.Fingerprint == first.Fingerprint, Ct);
        Assert.Equal(At.AddSeconds(135), persistedFirstRecovery.LastSeenAt);
        Assert.Equal(exactFirstRecovery ? At.AddSeconds(180) : (DateTimeOffset?)null, persistedFirstRecovery.EndsAt);
        await AssertReplayMatchesAsync(finalDb);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_proven_late_overlap_unifies_ids_in_live_polls_and_replay(bool exactFirstRecovery)
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Replica("a", -30, "warning");
        var second = Replica("b", 60, "critical");
        await ApplyAsync(api, At, [first], Evidence(At, [first]));
        await ApplyAsync(api, At.AddSeconds(45), [first], Evidence(At.AddSeconds(45), [first]));
        var firstMissing = At.AddSeconds(90);
        await ApplyAsync(api, firstMissing, [second], exactFirstRecovery ? Evidence(firstMissing, [second]) : null);

        long firstId;
        long secondId;
        long secondEventId;
        using (var pending = api.Services.CreateScope())
        {
            var db = pending.ServiceProvider.GetRequiredService<RyndaDb>();
            var current = await db.Incidents.OrderBy(row => row.Id).ToArrayAsync(Ct);
            Assert.Equal(2, current.Length);
            Assert.All(current, row => Assert.Null(row.MergedIntoId));
            firstId = current[0].Id;
            secondId = current[1].Id;
            secondEventId = await db.IncidentEvents.Where(row => row.IncidentId == secondId).Select(row => row.AlertEventId).SingleAsync(Ct);
        }

        await ApplyAsync(api, At.AddSeconds(135), [second], Evidence(At.AddSeconds(135), [second]));
        if (!exactFirstRecovery)
            await ApplyAsync(api, At.AddSeconds(180), [second], Evidence(At.AddSeconds(180), [second]));

        using (var afterFirstRecovery = api.Services.CreateScope())
        {
            var db = afterFirstRecovery.ServiceProvider.GetRequiredService<RyndaDb>();
            var source = await db.AlertEvents.SingleAsync(row => row.Fingerprint == first.Fingerprint && row.Status == "resolved", Ct);
            Assert.Equal(exactFirstRecovery ? firstMissing : (DateTimeOffset?)null, source.EndsAt);
            Assert.Equal(At.AddSeconds(45), source.LastSeenAt);
            Assert.Equal(exactFirstRecovery ? firstId : (long?)null, await db.Incidents.Where(row => row.Id == secondId)
                .Select(row => row.MergedIntoId).SingleAsync(Ct));
            Assert.Null(await db.Incidents.Where(row => row.Id == (exactFirstRecovery ? firstId : secondId))
                .Select(row => row.ConfirmedAt).SingleAsync(Ct));
        }

        var secondMissing = At.AddSeconds(exactFirstRecovery ? 180 : 225);
        var secondConfirmed = secondMissing.AddSeconds(45);
        await ApplyAsync(api, secondMissing, [], Evidence(secondMissing, []));
        await ApplyAsync(api, secondConfirmed, [], Evidence(secondConfirmed, []));

        using var final = api.Services.CreateScope();
        var finalDb = final.ServiceProvider.GetRequiredService<RyndaDb>();
        var canonical = exactFirstRecovery ? firstId : secondId;
        var row = await finalDb.Incidents.SingleAsync(row => row.Id == canonical, Ct);
        Assert.Equal(secondConfirmed, row.ConfirmedAt);
        Assert.Equal(secondMissing, row.ResolvedAt);
        Assert.Equal(0, row.Flaps);
        Assert.False(await finalDb.IncidentOccurrences.AnyAsync(episode => episode.IsRepeat, Ct));
        await AssertReplayMatchesAsync(finalDb);

        const string password = "Rynda test password 37";
        await api.SetPasswordAsync(password, temporary: false);
        var (http, _) = await api.LoginAsync(password);
        using (http)
        {
            var byOldId = await http.GetFromJsonAsync<IncidentDetailResponse>($"/rynda/api/incidents/{secondId}", Ct);
            var byEvent = await http.GetFromJsonAsync<IncidentDetailResponse>($"/rynda/api/incidents/by-event/{secondEventId}", Ct);
            Assert.Equal(canonical, byOldId!.Incident.Id);
            Assert.Equal(exactFirstRecovery ? secondId : (long?)null, byOldId.RequestedId);
            Assert.Equal(canonical, byEvent!.Incident.Id);
        }
    }

    [Fact]
    public async Task Recovery_of_one_replica_cannot_make_a_new_replica_a_repeat_while_the_first_is_open()
    {
        await using var api = await ApiFactory.StartAsync();
        var a = Replica("a", -30, "warning");
        var b = Replica("b", 105, "critical");
        var c = Replica("c", 250, "warning");
        (int Seconds, AlertmanagerAlert[] Active)[] polls =
        [
            (0, [a]), (45, [a]), (90, [a]), (135, [a, b]), (180, [a]), (225, [a]),
            (270, [a, c]), (315, [c]), (360, [c]), (405, []), (450, []),
        ];
        foreach (var (seconds, active) in polls)
        {
            var at = At.AddSeconds(seconds);
            await ApplyAsync(api, at, active, Evidence(at, active));
        }

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var incident = await db.Incidents.SingleAsync(row => row.MergedIntoId == null, Ct);
        Assert.Equal(0, incident.Flaps);
        Assert.Equal(At.AddSeconds(450), incident.ConfirmedAt);
        Assert.Equal(6, await db.IncidentEvents.CountAsync(row => row.IncidentId == incident.Id, Ct));
        Assert.False(await db.IncidentOccurrences.AnyAsync(row => row.IsRepeat, Ct));
        await AssertReplayMatchesAsync(db);
    }

    [Fact]
    public async Task A_gap_only_overlap_does_not_join_replicas_of_the_same_alert()
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Replica("first", -30, "warning");
        var second = Replica("second", 90, "critical");
        await ApplyAsync(api, At, [first], Evidence(At, [first]));
        await ApplyAsync(api, At.AddSeconds(45), [first], Evidence(At.AddSeconds(45), [first]));
        await ApplyAsync(api, At.AddSeconds(180), [first, second], Evidence(At.AddSeconds(180), [first, second]));
        await ApplyAsync(api, At.AddSeconds(225), []);
        await ApplyAsync(api, At.AddSeconds(270), [], Evidence(At.AddSeconds(270), []));
        await ApplyAsync(api, At.AddSeconds(315), [], Evidence(At.AddSeconds(315), []));

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        Assert.True(await db.DataGaps.AnyAsync(gap => gap.Reason == "alert_poll_interrupted", Ct));
        Assert.Equal(2, await db.Incidents.CountAsync(row => row.MergedIntoId == null, Ct));
        await AssertReplayMatchesAsync(db);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upgrade_reconciles_open_sightings_and_rechecks_after_a_poll_without_new_events(bool uncertain)
    {
        await using var api = await ApiFactory.StartAsync();
        var a = Replica("legacy-a", -30, "warning");
        var b = Replica("legacy-b", 60, "critical");
        var checkpoint = At.AddSeconds(105);
        using (var seed = api.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertPollStates.Add(new AlertPollState
            {
                Id = 1, FirstSuccessfulAt = At, LastSuccessfulAt = checkpoint, AlertmanagerStartedAt = At.AddHours(-2),
            });
            db.ObservedAlerts.AddRange(Observation(a, At), Observation(b, At.AddSeconds(90)));
            if (uncertain)
                db.DataGaps.Add(new DataGap { StartedAt = At.AddSeconds(45), EndedAt = checkpoint, Reason = "alert_poll_interrupted" });
            await db.SaveChangesAsync(Ct);
        }

        await ProjectAsync(api);
        if (uncertain)
        {
            await AssertProjectionAsync(expectedOpen: 2);
            var resume = At.AddSeconds(150);
            await ApplyAsync(api, resume, [a, b], Evidence(resume, [a, b]));
            await AssertProjectionAsync(expectedOpen: 2); // Восстановленное наблюдение закрывает пробел в этом опросе.
            var next = At.AddSeconds(195);
            await ApplyAsync(api, next, [a, b], Evidence(next, [a, b]));
        }
        await AssertProjectionAsync(expectedOpen: 1);
        await ProjectAsync(api);
        await AssertProjectionAsync(expectedOpen: 1);

        ObservedAlert Observation(AlertmanagerAlert source, DateTimeOffset receivedAt) =>
            new()
            {
                Fingerprint = source.Fingerprint, SourceStartsAt = source.StartsAt, LastObservedAt = checkpoint,
                UnknownSince = uncertain ? checkpoint : null, AlertmanagerStartedAt = At.AddHours(-2), FiringConsidered = true,
                AlertEvent = new AlertEvent
                {
                    Fingerprint = source.Fingerprint, AlertName = "ServiceDown", Status = "firing", Server = "dorm",
                    Service = "node_dorm", StartsAt = source.StartsAt, ReceivedAt = receivedAt,
                    Labels = JsonSerializer.Serialize(source.Labels),
                },
            };

        async Task AssertProjectionAsync(int expectedOpen)
        {
            using var scope = api.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            var rows = await db.Incidents.OrderBy(row => row.Id).ToArrayAsync(Ct);
            Assert.Equal(2, rows.Length);
            Assert.Equal(expectedOpen, rows.Count(row => row.MergedIntoId is null));
            Assert.Null(rows[0].ConfirmedAt);
            Assert.Equal(expectedOpen == 1 ? rows[0].Id : (long?)null, rows[1].MergedIntoId);
            Assert.Equal(2, await db.AlertEvents.CountAsync(Ct));
            Assert.Equal(expectedOpen == 1 ? 2 : 1, await db.IncidentEvents.CountAsync(row => row.IncidentId == rows[0].Id, Ct));
            Assert.All(rows, row => Assert.Equal(0, row.Flaps));
            Assert.False(await db.IncidentOccurrences.AnyAsync(row => row.IsRepeat, Ct));
        }
    }

    [Fact]
    public async Task Replay_does_not_use_recovery_receipt_or_invalid_times_as_sightings()
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Firing("first", "ServiceDown", "node_dorm", "192.0.2.6:9100", -1, 0, "dorm");
        var second = Firing("second", "ServiceDown", "node_dorm", "192.0.2.6:9100", 2, 3, "dorm");
        var invalidRecovery = Resolution(first, 5, 6);
        invalidRecovery.LastSeenAt = At.AddMinutes(6);
        await SaveAsync(api, first, second, invalidRecovery);
        await ProjectAsync(api);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var rows = await db.Incidents.OrderBy(row => row.Id).ToArrayAsync(Ct);
        Assert.Equal(2, rows.Length);
        Assert.Null(rows[0].ResolvedAt);
        Assert.Equal(invalidRecovery.ReceivedAt, rows[0].ConfirmedAt);
    }

    static async Task AssertReplayMatchesAsync(RyndaDb live)
    {
        Assert.Empty(await live.ObservedAlerts.ToListAsync(Ct));
        await using var archive = await ApiFactory.StartAsync();
        using var scope = archive.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        db.AlertEvents.AddRange(await live.AlertEvents.AsNoTracking().OrderBy(row => row.Id).ToListAsync(Ct));
        db.DataGaps.AddRange(await live.DataGaps.AsNoTracking().OrderBy(row => row.Id).ToListAsync(Ct));
        await db.SaveChangesAsync(Ct);
        await IncidentProjector.EnsureAsync(db, Ct);

        // Восстановление архива может выдать другой ID временной карточке. Группы сравниваем по исходным событиям.
        Assert.Equal(await SummariesAsync(live), await SummariesAsync(db));
        Assert.Equal(await EventGroupsAsync(live), await EventGroupsAsync(db));
        Assert.Equal(await live.IncidentOccurrences.Where(row => row.IsRepeat).OrderBy(row => row.SourceEventId)
                .Select(row => row.SourceEventId).ToArrayAsync(Ct),
            await db.IncidentOccurrences.Where(row => row.IsRepeat).OrderBy(row => row.SourceEventId)
                .Select(row => row.SourceEventId).ToArrayAsync(Ct));

        static async Task<ReplayIncident[]> SummariesAsync(RyndaDb context)
        {
            var rows = await context.Incidents.Where(row => row.MergedIntoId == null)
                .Select(row => new ReplayIncident(context.IncidentEvents.Where(link => link.IncidentId == row.Id).Min(link => link.AlertEventId),
                    row.StartedAt, row.ResolvedAt, row.ConfirmedAt, row.Flaps))
                .ToArrayAsync(Ct);
            return rows.OrderBy(row => row.FirstEvent).ToArray();
        }

        static async Task<(long Event, long FirstEvent)[]> EventGroupsAsync(RyndaDb context)
        {
            var links = await context.IncidentEvents.AsNoTracking().ToListAsync(Ct);
            return links.GroupBy(link => link.IncidentId)
                .SelectMany(group => group.Select(link => (Event: link.AlertEventId, FirstEvent: group.Min(member => member.AlertEventId))))
                .OrderBy(link => link.Event).ToArray();
        }
    }

    sealed record ReplayIncident(long FirstEvent, DateTimeOffset StartedAt, DateTimeOffset? ResolvedAt,
        DateTimeOffset? ConfirmedAt, int Flaps);

    static AlertmanagerAlert Replica(string replica, int startSeconds, string severity) =>
        new(replica, At.AddSeconds(startSeconds), At.AddMinutes(15),
            new Dictionary<string, string>
            {
                ["alertname"] = "ServiceDown", ["job"] = "node_dorm", ["instance"] = "192.0.2.6:9100",
                ["server"] = "dorm", ["name"] = "fixture.service", ["prometheus_replica"] = replica, ["severity"] = severity,
            }, null, new AlertmanagerAlertStatus("active", [], []));

    static PrometheusAlertEvidence Evidence(DateTimeOffset at, IReadOnlyList<AlertmanagerAlert> active) =>
        new(At.AddHours(-2), [new("fixture/service-down", "ServiceDown", TimeSpan.FromSeconds(30), at, true,
            active.Select(alert => new PrometheusAlertOccurrence(AlertReadService.LabelKey(alert.Labels), "firing", alert.StartsAt))
                .ToArray())]);

    [Fact]
    public async Task Backfill_counts_a_confirmed_repeat_by_cause_across_source_fingerprints()
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Firing("warning-fingerprint", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", -2, 0, "dorm", "warning");
        var repeat = Firing("critical-fingerprint", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", 16, 16, "dorm", "critical");
        var independent = Firing("critical-fingerprint", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", 33, 33, "dorm", "critical");
        var recovered = Resolution(first, 2, 1);
        var repeatRecovered = Resolution(repeat, 18, 17);
        await SaveAsync(api, first, recovered, repeat, repeatRecovered, independent);

        await Task.WhenAll(ProjectAsync(api), ProjectAsync(api));
        await ProjectAsync(api);
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var incidents = await db.Incidents.OrderBy(row => row.StartedAt).ToListAsync(Ct);
        Assert.Equal(2, incidents.Count);
        Assert.Equal(first.StartsAt, incidents[0].StartedAt);
        Assert.Equal(1, incidents[0].Flaps);
        Assert.Equal(At.AddMinutes(17), incidents[0].ResolvedAt);
        Assert.Equal(At.AddMinutes(18), incidents[0].ConfirmedAt);
        Assert.Equal(0, incidents[1].Flaps);
        Assert.Null(incidents[1].ConfirmedAt);

        var links = await db.IncidentEvents.ToDictionaryAsync(row => row.AlertEventId, row => row.IncidentId, Ct);
        Assert.Equal(5, links.Count);
        Assert.Equal(incidents[0].Id, links[first.Id]);
        Assert.Equal(incidents[0].Id, links[repeat.Id]);
        Assert.Equal(incidents[0].Id, links[recovered.Id]);
        Assert.Equal(incidents[1].Id, links[independent.Id]);
        var repeats = await db.IncidentOccurrences.Where(row => row.IsRepeat).Select(row => row.SourceEventId).ToArrayAsync(Ct);
        Assert.Equal(repeat.Id, Assert.Single(repeats));
        Assert.Equal(independent.Id, await db.IncidentProjectionStates.Select(row => row.LastEventId).SingleAsync(Ct));
    }

    [Fact]
    public async Task Confirmed_recovery_without_a_time_does_not_create_a_repeat_or_an_exact_end()
    {
        await using var api = await ApiFactory.StartAsync();
        var first = Firing("source", "ServiceDown", "node_dorm", "192.0.2.6:9100", -1, 0, "dorm", "warning");
        var recurrence = Firing("source", "ServiceDown", "node_dorm", "192.0.2.6:9100", 3, 4, "dorm", "warning");
        await SaveAsync(api, first, Resolution(first, 2, null), recurrence);
        await ProjectAsync(api);

        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var incidents = await db.Incidents.OrderBy(row => row.StartedAt).ToListAsync(Ct);
        Assert.Equal(2, incidents.Count);
        Assert.Equal(At.AddMinutes(2), incidents[0].ConfirmedAt);
        Assert.Null(incidents[0].ResolvedAt);
        Assert.Null(incidents[1].ConfirmedAt);
        Assert.All(incidents, row => Assert.Equal(0, row.Flaps));
    }

    [Fact]
    public async Task Late_ssh_proof_groups_only_the_direct_service_and_preserves_its_old_id()
    {
        await using var api = await ApiFactory.StartAsync();
        var previousPostgres = Firing("postgres", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", -25, -22, "dorm");
        var postgres = Firing("postgres", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", 0, 3, "dorm");
        var collector = Firing("collector", "TargetDown", "unrelated_collector", "192.0.2.6:9187", 0, 3, "dorm");
        var otherTarget = Firing("other-target", "TargetDown", "postgresql_dorm", "192.0.2.7:9187", 0, 3, "dorm");
        var exporter = Firing("node-dorm", "TargetDown", "node_dorm", "192.0.2.6:9100", 1, 4, "dorm");
        await SaveAsync(api, previousPostgres, Resolution(previousPostgres, -20, -21), postgres, collector, otherTarget, exporter);
        await ProjectAsync(api);

        long oldPostgresId;
        long parentId;
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            Assert.Equal(5, await db.Incidents.CountAsync(row => row.MergedIntoId == null, Ct));
            var links = await db.IncidentEvents.ToDictionaryAsync(row => row.AlertEventId, row => row.IncidentId, Ct);
            oldPostgresId = links[postgres.Id];
            parentId = links[exporter.Id];
            Assert.NotEqual(parentId, oldPostgresId);
        }

        var ssh = Firing("ssh", "BlackboxProbeFailed", "blackbox_ssh", "192.0.2.6:31415", 2, 5);
        var postgresRecovered = Resolution(postgres, 8, 7);
        var exporterRecovered = Resolution(exporter, 9, 8);
        var sshRecovered = Resolution(ssh, 9, 8);
        await SaveAsync(api, ssh, postgresRecovered, exporterRecovered, sshRecovered);
        await ProjectAsync(api);
        await ProjectAsync(api);

        using var checkScope = api.Services.CreateScope();
        var check = checkScope.ServiceProvider.GetRequiredService<RyndaDb>();
        var parent = await check.Incidents.SingleAsync(row => row.Id == parentId, Ct);
        Assert.Equal("Узел dorm недоступен", parent.Title);
        Assert.Equal("dorm", parent.Server);
        Assert.Null(parent.Service);
        Assert.Equal(At, parent.StartedAt);
        Assert.Equal(At.AddMinutes(8), parent.ResolvedAt);
        Assert.Equal(At.AddMinutes(9), parent.ConfirmedAt);
        Assert.Equal(0, parent.Flaps);
        var serviceOccurrence = await check.IncidentOccurrences.SingleAsync(row => row.SourceEventId == postgres.Id, Ct);
        Assert.Equal(parentId, serviceOccurrence.IncidentId);
        Assert.False(serviceOccurrence.IsRepeat);
        Assert.Equal(parentId, await check.Incidents.Where(row => row.Id == oldPostgresId).Select(row => row.MergedIntoId).SingleAsync(Ct));
        Assert.Equal(4, await check.Incidents.CountAsync(row => row.MergedIntoId == null, Ct));
        var finalLinks = await check.IncidentEvents.ToDictionaryAsync(row => row.AlertEventId, row => row.IncidentId, Ct);
        Assert.Equal(parentId, finalLinks[postgres.Id]);
        Assert.Equal(parentId, finalLinks[postgresRecovered.Id]);
        Assert.Equal(parentId, finalLinks[ssh.Id]);
        Assert.Equal(parentId, finalLinks[sshRecovered.Id]);
        Assert.NotEqual(parentId, finalLinks[previousPostgres.Id]);
        Assert.NotEqual(parentId, finalLinks[collector.Id]);
        Assert.NotEqual(parentId, finalLinks[otherTarget.Id]);
    }

    [Fact]
    public async Task Overlap_inside_a_monitoring_gap_does_not_prove_a_shared_failure()
    {
        await using var api = await ApiFactory.StartAsync();
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.DataGaps.Add(new DataGap { StartedAt = At.AddMinutes(1), EndedAt = At.AddMinutes(6), Reason = "alert_poll_interrupted" });
            await db.SaveChangesAsync(Ct);
        }

        var postgres = Firing("postgres", "TargetDown", "postgresql_dorm", "192.0.2.6:9187", 0, 7, "dorm");
        var exporter = Firing("node", "TargetDown", "node_dorm", "192.0.2.6:9100", 1, 5, "dorm");
        var ssh = Firing("ssh", "BlackboxProbeFailed", "blackbox_ssh", "192.0.2.6:31415", 2, 4);
        await SaveAsync(api, postgres, exporter, ssh);
        await ProjectAsync(api);

        using var checkScope = api.Services.CreateScope();
        var check = checkScope.ServiceProvider.GetRequiredService<RyndaDb>();
        Assert.Equal(3, await check.Incidents.CountAsync(row => row.MergedIntoId == null, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migration_only_backdates_coverage_to_durable_data(bool archivedEvent)
    {
        var connection = await TestPostgres.NewDatabaseAsync();
        try
        {
            var options = new DbContextOptionsBuilder<RyndaDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
            await using var db = new RyndaDb(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261127123211_Catalog", Ct);
            var lastSuccess = At.AddMinutes(10);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO alert_poll_states (id, last_successful_at, alertmanager_started_at)
                VALUES (1, {lastSuccess}, {At.AddHours(-2)});
                """, Ct);
            if (archivedEvent)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO alert_events (fingerprint, alert_name, status, starts_at, received_at, labels)
                    VALUES ('archive', 'ServiceDown', 'firing', {At.AddHours(-1)}, {At}, jsonb_build_object());
                    """, Ct);

            await migrator.MigrateAsync(cancellationToken: Ct);
            await IncidentProjector.EnsureAsync(db, Ct);
            var state = await db.AlertPollStates.SingleAsync(Ct);
            Assert.Equal(archivedEvent ? At : lastSuccess, state.FirstSuccessfulAt);
            Assert.Equal(lastSuccess, state.LastSuccessfulAt);
            Assert.Equal(archivedEvent ? 1 : 0, await db.Incidents.CountAsync(Ct));
        }
        finally { await TestPostgres.DropDatabaseAsync(connection); }
    }

    [Fact]
    public async Task Repeat_marker_migration_preserves_preexisting_occurrence()
    {
        var connection = await TestPostgres.NewDatabaseAsync();
        try
        {
            var options = new DbContextOptionsBuilder<RyndaDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
            await using var db = new RyndaDb(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261127132757_IncidentsProjection", Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO alert_events (id, fingerprint, alert_name, status, starts_at, received_at, labels)
                VALUES (42, 'stand', 'ServiceDown', 'firing', {At}, {At}, jsonb_build_object());
                INSERT INTO incidents (id, key, title, started_at, flaps) VALUES (9, 'stand', 'Сбой', {At}, 0);
                INSERT INTO incident_occurrences (source_event_id, incident_id, signal, started_at, seen_through)
                VALUES (42, 9, 0, {At}, {At});
                """, Ct);

            await migrator.MigrateAsync(cancellationToken: Ct);
            var occurrence = await db.IncidentOccurrences.SingleAsync(Ct);
            Assert.Equal(42, occurrence.SourceEventId);
            Assert.Equal(9, occurrence.IncidentId);
            Assert.False(occurrence.IsRepeat);
        }
        finally { await TestPostgres.DropDatabaseAsync(connection); }
    }

    static AlertEvent Firing(string fingerprint, string rule, string job, string instance, int start, int received,
        string? server = null, string severity = "warning") => new()
    {
        Fingerprint = fingerprint, AlertName = rule, Status = "firing", Server = server, Service = job, Severity = severity,
        StartsAt = At.AddMinutes(start), ReceivedAt = At.AddMinutes(received),
        Labels = JsonSerializer.Serialize(new { alertname = rule, job, instance, server, severity }),
    };

    static AlertEvent Resolution(AlertEvent firing, int received, int? end) => new()
    {
        Fingerprint = firing.Fingerprint, AlertName = firing.AlertName, Status = "resolved",
        Server = firing.Server, Service = firing.Service, Severity = firing.Severity, Labels = firing.Labels,
        StartsAt = firing.StartsAt, ReceivedAt = At.AddMinutes(received), EndsAt = end is { } exact ? At.AddMinutes(exact) : null,
    };

    static async Task SaveAsync(ApiFactory api, params AlertEvent[] events)
    {
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        db.AlertEvents.AddRange(events);
        await db.SaveChangesAsync(Ct);
    }

    static async Task ProjectAsync(ApiFactory api)
    {
        using var scope = api.Services.CreateScope();
        await IncidentProjector.EnsureAsync(scope.ServiceProvider.GetRequiredService<RyndaDb>(), Ct);
    }

    static async Task ApplyAsync(ApiFactory api, DateTimeOffset now, IReadOnlyList<AlertmanagerAlert> snapshot,
        PrometheusAlertEvidence? evidence = null)
    {
        using var scope = api.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AlertStateChanges>()
            .ApplyAsync(snapshot, At.AddHours(-2), now, Ct, evidence: evidence);
    }
}
