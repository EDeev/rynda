using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class IncidentEndpointTests
{
    const string Route = "/rynda/api/incidents";
    const string Password = "постоянный-пароль-37";
    static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Incident_reads_require_permanent_password_and_empty_database_is_unknown()
    {
        await using var api = await StartAsync();
        var anonymous = api.Anonymous();
        string[] paths = [Route, $"{Route}/1", $"{Route}/by-event/1"];
        foreach (var path in paths) Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path, Ct)).StatusCode);
        await api.SetPasswordAsync(Password, temporary: true);
        var (temporary, _) = await api.LoginAsync(Password);
        foreach (var path in paths) Assert.Equal(HttpStatusCode.Forbidden, (await temporary.GetAsync(path, Ct)).StatusCode);
        await api.SetPasswordAsync(Password, temporary: false);
        var (http, _) = await api.LoginAsync(Password);

        var list = await ReadAsync<IncidentsResponse>(http, Route);
        Assert.Empty(list.Incidents);
        Assert.Equal(Now.AddDays(-7), list.Since);
        Assert.Equal(Now, list.At);
        Assert.Null(list.Coverage.MonitoringSince);
        Assert.Null(list.Coverage.LastObservedAt);
        Assert.Equal(new IncidentGap(list.Since, list.Until, "before_monitoring"), Assert.Single(list.Coverage.Gaps));
        Assert.Equal((HttpStatusCode.NotFound, "incident_not_found"), await ProblemAsync(await http.GetAsync($"{Route}/by-event/1", Ct)));
    }

    [Fact]
    public async Task Range_overlaps_open_incident_and_marks_active_poll_stoppage_without_resolution()
    {
        await using var api = await StartAsync();
        var from = Now.AddDays(-1);
        var lastPoll = Now.AddMinutes(-3);
        var oldOpen = NewIncident("dorm", "forgejo", Now.AddDays(-8));
        var confirmedUnknownEnd = NewIncident("dorm", "forgejo", from.AddHours(4));
        confirmedUnknownEnd.ConfirmedAt = from.AddHours(5);
        var closedAtStart = NewIncident("dorm", "forgejo", from.AddHours(-1));
        closedAtStart.ResolvedAt = from;
        closedAtStart.ConfirmedAt = from;
        await SeedAsync(api, db =>
        {
            db.AlertPollStates.Add(new AlertPollState { Id = 1, FirstSuccessfulAt = from.AddHours(-3), LastSuccessfulAt = lastPoll });
            db.Incidents.AddRange(oldOpen, confirmedUnknownEnd, closedAtStart, NewIncident("dorm", "other", from.AddMinutes(2)));
            db.DataGaps.Add(new DataGap { StartedAt = from.AddHours(-2), EndedAt = from.AddHours(1), Reason = "alertmanager_restarted" });
        });
        var (http, _) = await api.LoginAsync(Password);
        var exactPath = $"{Route}?since={Date(from.ToOffset(TimeSpan.FromHours(3)))}&until={Date(Now)}&server=dorm&service=forgejo";

        var list = await ReadAsync<IncidentsResponse>(http, exactPath);
        Assert.Equal(from, list.Since);
        Assert.Equal(Now, list.Until);
        Assert.Collection(list.Incidents,
            incident =>
            {
                Assert.Equal(confirmedUnknownEnd.Id, incident.Id);
                Assert.Equal("resolved", incident.State);
                Assert.Equal(confirmedUnknownEnd.ConfirmedAt, incident.ConfirmedAt);
                Assert.Null(incident.ResolvedAt);
                Assert.Null(incident.DurationSeconds);
            },
            incident =>
            {
                Assert.Equal(oldOpen.Id, incident.Id);
                Assert.Equal("unknown", incident.State);
                Assert.Null(incident.ResolvedAt);
                Assert.Null(incident.ConfirmedAt);
            });
        Assert.Equal(lastPoll, list.Coverage.LastObservedAt);
        Assert.Equal(new[] { new IncidentGap(from, from.AddHours(1), "alertmanager_restarted"), new IncidentGap(lastPoll, Now, "alert_poll_interrupted") }, list.Coverage.Gaps);
        Assert.Equal(oldOpen.Id, Assert.Single((await ReadAsync<IncidentsResponse>(http, exactPath + "&open=true")).Incidents).Id);
        Assert.Equal(confirmedUnknownEnd.Id, Assert.Single((await ReadAsync<IncidentsResponse>(http, exactPath + "&open=false")).Incidents).Id);
    }

    [Fact]
    public async Task Detail_follows_event_and_merged_ids_and_counts_only_union_of_confirmed_downtime()
    {
        await using var api = await StartAsync();
        var started = Now.AddHours(-8);
        var incident = NewIncident("dorm", null, started);
        incident.ResolvedAt = started.AddHours(3).AddMinutes(10);
        incident.ConfirmedAt = incident.ResolvedAt.Value.AddMinutes(1);
        incident.Flaps = 1;
        var child = NewIncident("dorm", "old-forgejo", started.AddMinutes(30));
        var first = Firing("node", started);
        var simultaneous = Firing("service", started.AddMinutes(30));
        simultaneous.AlertName = "TargetDown";
        simultaneous.Service = "postgresql_dorm";
        var second = Firing("node", started.AddHours(2).AddMinutes(10));
        AlertEvent[] events = [first, Resolve(first, started.AddHours(2)), simultaneous, Resolve(simultaneous, started.AddHours(1)), second,
            Resolve(second, incident.ResolvedAt.Value)];
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertPollStates.Add(new AlertPollState { Id = 1, FirstSuccessfulAt = started.AddHours(-1), LastSuccessfulAt = Now });
            db.Incidents.Add(incident);
            db.AlertEvents.AddRange(events);
            await db.SaveChangesAsync(Ct);
            child.MergedIntoId = incident.Id;
            db.Incidents.Add(child);
            db.IncidentEvents.AddRange(events.Select(e => new IncidentEvent { IncidentId = incident.Id, AlertEventId = e.Id }));
            db.IncidentOccurrences.AddRange(new[] { first, simultaneous, second }.Select(e => new IncidentOccurrence
            {
                IncidentId = incident.Id, SourceEventId = e.Id, StartedAt = e.StartsAt, SeenThrough = e.ReceivedAt,
                IsRepeat = e.Id == second.Id,
            }));
            db.IncidentProjectionStates.Add(new IncidentProjectionState { Id = 1, LastEventId = events.Max(e => e.Id) });
            await db.SaveChangesAsync(Ct);
        }
        var (http, _) = await api.LoginAsync(Password);

        var detail = await ReadAsync<IncidentDetailResponse>(http, $"{Route}/by-event/{simultaneous.Id}");
        Assert.Equal(incident.Id, detail.Incident.Id);
        Assert.Equal(3 * 3600, detail.Incident.DurationSeconds);
        Assert.Equal(1, detail.Incident.Repeats);
        Assert.Equal(new[] { first.Id, simultaneous.Id, events[3].Id, events[1].Id, second.Id, events[5].Id }, detail.Timeline.Select(e => e.Id));
        Assert.Equal(second.Id, Assert.Single(detail.Timeline, e => e.IsRepeat).Id);
        var byOldWire = await ReadAsync<JsonElement>(http, $"{Route}/{child.Id}");
        Assert.Equal(new[] { false, false, false, false, true, false },
            byOldWire.GetProperty("timeline").EnumerateArray().Select(e => e.GetProperty("isRepeat").GetBoolean()));
        var byOldId = byOldWire.Deserialize<IncidentDetailResponse>(JsonSerializerOptions.Web)!;
        Assert.Equal(detail.Incident, byOldId.Incident);
        Assert.Equal(detail.Timeline, byOldId.Timeline);
        Assert.Null(detail.RequestedId);
        Assert.Equal(child.Id, byOldId.RequestedId);
        Assert.Equal(incident.Id, Assert.Single((await ReadAsync<IncidentsResponse>(http, Route)).Incidents).Id);
        Assert.Equal(incident.Id, Assert.Single((await ReadAsync<IncidentsResponse>(http, $"{Route}?service=postgresql_dorm")).Incidents).Id);
        Assert.Empty((await ReadAsync<IncidentsResponse>(http, $"{Route}?service=postgresql")).Incidents);
    }

    [Fact]
    public async Task Live_observation_is_open_but_waiting_for_recovery_confirmation_is_unknown()
    {
        await using var api = await StartAsync();
        var started = Now.AddMinutes(-10);
        var incident = NewIncident("dorm", null, started);
        var firing = Firing("node", started);
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertPollStates.Add(new AlertPollState { Id = 1, FirstSuccessfulAt = started.AddHours(-1), LastSuccessfulAt = Now });
            db.Incidents.Add(incident);
            db.ObservedAlerts.Add(new ObservedAlert { AlertEvent = firing, Fingerprint = firing.Fingerprint, LastObservedAt = Now });
            await db.SaveChangesAsync(Ct);
            db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, AlertEventId = firing.Id });
            db.IncidentProjectionStates.Add(new IncidentProjectionState { Id = 1, LastEventId = firing.Id });
            await db.SaveChangesAsync(Ct);
        }
        var (http, _) = await api.LoginAsync(Password);
        var path = $"{Route}/{incident.Id}";
        var open = await ReadAsync<IncidentDetailResponse>(http, path);
        Assert.Equal("open", open.Incident.State);
        Assert.Equal(600, open.Incident.DurationSeconds);
        Assert.Equal(Now, open.Incident.LastObservedAt);

        await SeedAsync(api, db =>
        {
            var observation = db.ObservedAlerts.Single();
            observation.LastObservedAt = Now.AddSeconds(-45);
            observation.FirstMissingAt = Now.AddSeconds(-30);
        });
        var unknown = await ReadAsync<IncidentDetailResponse>(http, path);
        Assert.Equal("unknown", unknown.Incident.State);
        Assert.Null(unknown.Incident.DurationSeconds);
        Assert.Null(unknown.Incident.ResolvedAt);
        Assert.Equal(Now.AddSeconds(-45), unknown.Incident.LastObservedAt);
        Assert.Equal(Now, unknown.Coverage.LastObservedAt);
        Assert.Equal(new IncidentGap(Now.AddSeconds(-30), Now, "alert_state_unknown"), Assert.Single(unknown.Coverage.Gaps));

        var recovery = Resolve(firing, Now.AddMinutes(-1));
        recovery.EndsAt = null;
        recovery.LastSeenAt = Now.AddSeconds(-45);
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertEvents.Add(recovery);
            db.Incidents.Single().ConfirmedAt = Now;
            db.ObservedAlerts.Remove(db.ObservedAlerts.Single());
            await db.SaveChangesAsync(Ct);
            db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, AlertEventId = recovery.Id });
            db.IncidentProjectionStates.Single().LastEventId = recovery.Id;
            await db.SaveChangesAsync(Ct);
        }
        var recovered = await ReadAsync<IncidentDetailResponse>(http, path);
        Assert.Equal("resolved", recovered.Incident.State);
        Assert.Null(recovered.Incident.ResolvedAt);
        Assert.Equal(Now.AddSeconds(-45), recovered.Incident.LastObservedAt);
        var observedRecovery = Assert.Single(recovered.Timeline, e => e.Status == "resolved");
        Assert.False(observedRecovery.TimeKnown);
        Assert.Equal(observedRecovery.ReceivedAt, observedRecovery.At);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Response_time_and_period_include_the_poll_committed_before_the_read_snapshot(bool list, bool resolved)
    {
        var clock = new FixedClock();
        var pause = new PauseIncidentRead();
        await using var api = await StartAsync(clock, pause);
        var started = Now.AddMinutes(-10);
        var incident = NewIncident("dorm", null, started);
        var firing = Firing("snapshot", started);
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.AlertPollStates.Add(new AlertPollState { Id = 1, FirstSuccessfulAt = started.AddHours(-1), LastSuccessfulAt = Now });
            db.Incidents.Add(incident);
            db.ObservedAlerts.Add(new ObservedAlert { AlertEvent = firing, Fingerprint = firing.Fingerprint, LastObservedAt = Now });
            await db.SaveChangesAsync(Ct);
            db.IncidentEvents.Add(new IncidentEvent { IncidentId = incident.Id, AlertEventId = firing.Id });
            db.IncidentProjectionStates.Add(new IncidentProjectionState { Id = 1, LastEventId = firing.Id });
            await db.SaveChangesAsync(Ct);
        }

        var (http, _) = await api.LoginAsync(Password);
        var observedAt = Now.AddSeconds(45);
        pause.Arm();
        var pending = http.GetAsync(list ? Route : $"{Route}/{incident.Id}", Ct);
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await SeedAsync(api, db =>
            {
                db.AlertPollStates.Single().LastSuccessfulAt = observedAt;
                if (resolved)
                {
                    var row = db.Incidents.Single();
                    row.ResolvedAt = observedAt.AddSeconds(-15);
                    row.ConfirmedAt = observedAt;
                    db.ObservedAlerts.Remove(db.ObservedAlerts.Single());
                }
                else db.ObservedAlerts.Single().LastObservedAt = observedAt;
            });
            clock.Current = observedAt.AddSeconds(1);
        }
        finally { pause.Release.TrySetResult(); }

        using var response = await pending;
        response.EnsureSuccessStatusCode();
        if (list)
        {
            var data = (await response.Content.ReadFromJsonAsync<IncidentsResponse>(Ct))!;
            Assert.Equal(clock.Current, data.At);
            Assert.Equal(clock.Current, data.Until);
            Assert.Equal(clock.Current.AddDays(-7), data.Since);
            var open = Assert.Single(data.Incidents);
            Assert.Equal("open", open.State);
            Assert.Equal(observedAt, open.LastObservedAt);
            Assert.Equal(observedAt, data.Coverage.LastObservedAt);
        }
        else
        {
            var data = (await response.Content.ReadFromJsonAsync<IncidentDetailResponse>(Ct))!;
            Assert.Equal(clock.Current, data.At);
            Assert.Equal("resolved", data.Incident.State);
            Assert.Equal(observedAt, data.Incident.ConfirmedAt);
            Assert.Equal(observedAt, data.Coverage.LastObservedAt);
        }
    }

    [Fact]
    public async Task Long_detail_from_an_old_event_pages_timeline_and_gaps_and_rejects_changed_revision()
    {
        var clock = new FixedClock();
        await using var api = await StartAsync(clock);
        var started = Now.AddHours(-7);
        var incident = NewIncident("dorm", "large", started);
        incident.ConfirmedAt = incident.ResolvedAt = Now.AddHours(-1);
        long eventId;
        await using (var scope = api.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Incidents.Add(incident);
            db.AlertPollStates.Add(new AlertPollState { Id = 1, FirstSuccessfulAt = started, LastSuccessfulAt = Now });
            await db.SaveChangesAsync(Ct);
            eventId = await SeedStepsAsync(db, incident, 1, 2_001);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO data_gaps(started_at, ended_at, reason)
                SELECT {started} + n * interval '1 second', {started} + (n + 0.5) * interval '1 second', 'fixture_gap'
                FROM generate_series(1, 2003) AS n
                """, Ct);
        }
        var (http, _) = await api.LoginAsync(Password);
        var path = $"{Route}/by-event/{eventId}";
        var first = await ReadAsync<IncidentDetailResponse>(http, path);
        Assert.NotNull(first.NextCursor);
        Assert.DoesNotContain(first.Timeline, e => e.Id == eventId);
        var timeline = first.Timeline.ToList();
        var gaps = first.Coverage.Gaps.ToList();
        var cursor = first.NextCursor;
        clock.Current = Now.AddMinutes(2);
        await SeedAsync(api, db => db.AlertPollStates.Single().LastSuccessfulAt = clock.Current);
        var pages = 1;
        while (cursor is not null)
        {
            Assert.True(++pages <= 9);
            var page = await ReadAsync<IncidentDetailResponse>(http, $"{path}?cursor={Uri.EscapeDataString(cursor)}");
            Assert.Equal(first.At, page.At);
            Assert.Equal(first.Incident, page.Incident);
            Assert.Equal(first.Coverage.LastObservedAt, page.Coverage.LastObservedAt);
            timeline.AddRange(page.Timeline);
            gaps.AddRange(page.Coverage.Gaps);
            cursor = page.NextCursor;
        }
        Assert.Equal(eventId, timeline[^1].Id);
        Assert.Equal(2_001, timeline.Select(e => e.Id).Distinct().Count());
        Assert.Equal(2_003, gaps.Distinct().Count());
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await ProblemAsync(await http.GetAsync($"{path}?cursor=bad", Ct)));

        await using (var scope = api.Services.CreateAsyncScope())
            await SeedStepsAsync(scope.ServiceProvider.GetRequiredService<RyndaDb>(), incident, 2_002, 10_001);
        var stale = await http.GetAsync($"{path}?cursor={Uri.EscapeDataString(first.NextCursor)}", Ct);
        Assert.Equal((HttpStatusCode.Conflict, "incident_changed"), await ProblemAsync(stale));
        var list = await ReadAsync<IncidentsResponse>(http, $"{Route}?since={Date(Now.AddHours(-2))}&until={Date(Now)}&service=large");
        Assert.Equal(incident.Id, Assert.Single(list.Incidents).Id);
    }

    static async Task<long> SeedStepsAsync(RyndaDb db, Incident incident, int from, int through)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH inserted AS (
                INSERT INTO alert_events(fingerprint, alert_name, status, starts_at, received_at, labels)
                SELECT concat('large-', n), 'Fixture', 'firing',
                    {incident.StartedAt} + n * interval '1 second', {incident.StartedAt} + n * interval '1 second', jsonb_build_object()
                FROM generate_series({from}, {through}) AS n
                RETURNING id
            )
            INSERT INTO incident_events(incident_id, alert_event_id) SELECT {incident.Id}, id FROM inserted
            """, Ct);
        var last = await db.AlertEvents.MaxAsync(e => e.Id, Ct);
        if (await db.IncidentProjectionStates.FindAsync([1], Ct) is { } state) state.LastEventId = last;
        else db.IncidentProjectionStates.Add(new IncidentProjectionState { Id = 1, LastEventId = last });
        await db.SaveChangesAsync(Ct);
        return last;
    }

    [Fact]
    public async Task Invalid_or_overlarge_range_returns_an_explicit_problem()
    {
        await using var api = await StartAsync();
        await SeedAsync(api, db => db.Incidents.AddRange(Enumerable.Range(0, 501)
            .Select(i => NewIncident("dorm", i == 500 ? "selected" : null, Now.AddSeconds(-i - 1)))));
        var (http, _) = await api.LoginAsync(Password);
        string[] badQueries = ["since=2026-11-20", "since=2026-11-20T15%3A00%3A00", $"since={Date(Now.AddDays(-91))}",
            $"until={Date(Now.AddMinutes(1))}", "server=DORM", "service=%20", "open=yes"];
        foreach (var query in badQueries)
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await ProblemAsync(await http.GetAsync($"{Route}?{query}", Ct)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "incident_range_too_large"), await ProblemAsync(await http.GetAsync(Route, Ct)));
        Assert.Equal("selected", Assert.Single((await ReadAsync<IncidentsResponse>(http, $"{Route}?service=selected")).Incidents).Service);
    }

    static Incident NewIncident(string? server, string? service, DateTimeOffset started) =>
        new() { Key = Guid.NewGuid().ToString(), Title = "Проверка", Server = server, Service = service, StartedAt = started };

    static AlertEvent Firing(string fingerprint, DateTimeOffset at) =>
        new() { Fingerprint = fingerprint, AlertName = "HostDown", StartsAt = at, ReceivedAt = at, Status = "firing" };

    static AlertEvent Resolve(AlertEvent firing, DateTimeOffset at) =>
        new() { Fingerprint = firing.Fingerprint, AlertName = firing.AlertName, StartsAt = firing.StartsAt, EndsAt = at,
            ReceivedAt = at.AddMinutes(1), Status = "resolved" };

    static async Task<ApiFactory> StartAsync(FixedClock? clock = null, PauseIncidentRead? pause = null)
    {
        var api = await ApiFactory.StartAsync(new(), services =>
        {
            services.AddSingleton<TimeProvider>(clock ?? new FixedClock());
            if (pause is not null) services.ConfigureDbContext<RyndaDb>(options => options.AddInterceptors(pause));
        });
        await api.SetPasswordAsync(Password, temporary: false);
        return api;
    }

    static async Task SeedAsync(ApiFactory api, Action<RyndaDb> seed)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        seed(db);
        await db.SaveChangesAsync(Ct);
    }

    static async Task<T> ReadAsync<T>(HttpClient http, string path) => (await http.GetFromJsonAsync<T>(path, Ct))!;

    static async Task<(HttpStatusCode, string?)> ProblemAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (response.StatusCode, json.GetProperty("code").GetString());
    }

    static string Date(DateTimeOffset value) => Uri.EscapeDataString(value.ToString("O"));

    sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    sealed class PauseIncidentRead : DbCommandInterceptor
    {
        int armed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction?.IsolationLevel == IsolationLevel.RepeatableRead && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
