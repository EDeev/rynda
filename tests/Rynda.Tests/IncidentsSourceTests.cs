using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class IncidentsSourceTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("rynda-incidents-source-").FullName;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_same_effective_filters_share_their_cache_without_mixing_query_variants()
    {
        var since = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        var until = since.AddDays(7);
        var filter = new IncidentFilter(since, until, "dorm", "проверка", false);
        using var http = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.List)));
        Assert.Equal(DataOrigin.Live, (await Source(http).ListAsync(filter, Ct)).Data.Origin);

        using var offline = Client(IncidentsCliTests.Down);
        var withoutNetwork = Source(offline);
        var equivalent = filter with { Since = since.ToOffset(TimeSpan.FromHours(3)), Until = until.ToOffset(TimeSpan.FromHours(-4)), Service = " проверка " };
        var saved = await withoutNetwork.ListAsync(equivalent, Ct);
        Assert.Equal(DataOrigin.Cache, saved.Data.Origin);
        Assert.Equal(42, Assert.Single(saved.Data.Value.Incidents).Id);
        Assert.NotNull(saved.OfflineReason);

        IncidentFilter?[] unrelated = [null, filter with { Since = since.AddMinutes(1) }, filter with { Until = until.AddHours(1) },
            filter with { Server = "spb" }, filter with { Service = "другой" }, filter with { Open = true }, filter with { Open = null }];
        foreach (var other in unrelated)
            await Assert.ThrowsAsync<ApiUnavailableException>(() => withoutNetwork.ListAsync(other, Ct));
    }

    [Fact]
    public async Task Event_lookup_uses_device_auth_and_only_its_own_cached_result()
    {
        using var http = Client((request, _) =>
        {
            Assert.Equal("/rynda/api/incidents/by-event/108", request.RequestUri!.PathAndQuery);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("local-test-token", request.Headers.Authorization?.Parameter);
            return Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.Detail));
        });
        var live = await Source(http).ForEventAsync(108, Ct);
        Assert.Equal(DataOrigin.Live, live.Data.Origin);
        Assert.Equal(42, live.Data.Value.Incident.Id);
        Assert.Equal(108, Assert.Single(live.Data.Value.Timeline).Id);

        using var offline = Client(IncidentsCliTests.Down);
        var saved = await Source(offline).ForEventAsync(108, Ct);
        Assert.Equal(DataOrigin.Cache, saved.Data.Origin);
        Assert.Equal(live.Data.At, saved.Data.At);
        await Assert.ThrowsAsync<ApiUnavailableException>(() => Source(offline).ForEventAsync(109, Ct));
    }

    [Fact]
    public async Task A_confirmed_old_id_opens_the_canonical_incident_and_can_be_reused_offline()
    {
        var alias = IncidentsCliTests.Detail.Replace("\"incident\":", "\"requestedId\":41,\"incident\":", StringComparison.Ordinal);
        using var http = Client((request, _) =>
        {
            Assert.Equal("/rynda/api/incidents/41", request.RequestUri!.PathAndQuery);
            return Task.FromResult(IncidentsCliTests.Response(alias));
        });
        var live = await Source(http).DetailAsync(41, Ct);
        Assert.Equal(DataOrigin.Live, live.Data.Origin);
        Assert.Equal(42, live.Data.Value.Incident.Id);

        using var offline = Client(IncidentsCliTests.Down);
        var saved = await Source(offline).DetailAsync(41, Ct);
        Assert.Equal(DataOrigin.Cache, saved.Data.Origin);
        Assert.Equal(42, saved.Data.Value.Incident.Id);

        using var unconfirmed = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(alias)));
        await Assert.ThrowsAsync<ApiUnavailableException>(() => Source(unconfirmed).DetailAsync(40, Ct));
    }

    [Theory]
    [InlineData("incidents/by-event/2001", null)]
    [InlineData("incidents/41", 41L)]
    public async Task Detail_reads_all_pages_even_for_an_old_id_or_an_event_on_the_last_page(string path, long? requestedId)
    {
        var requests = new List<string>();
        using var http = Client((request, _) =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(requests.Count switch
            {
                1 => DetailPage(1, 2_000, "fixed+revision/1=", "before_monitoring", requestedId),
                2 => DetailPage(2_001, 1, "clipped-gaps", "alert_poll_interrupted", requestedId),
                3 => DetailPage(2_002, 0, "more-gaps", null, requestedId),
                4 => DetailPage(2_002, 0, null, "before_monitoring", requestedId),
                _ => throw new InvalidOperationException("Лишний запрос страницы"),
            });
        });
        async Task<Fetched<IncidentDetailResponse>> Read(IncidentsSource source) => requestedId is { } id
            ? (await source.DetailAsync(id, Ct)).Data
            : (await source.ForEventAsync(2_001, Ct)).Data;

        var live = await Read(Source(http));
        Assert.Equal([$"/rynda/api/{path}", $"/rynda/api/{path}?cursor=fixed%2Brevision%2F1%3D",
            $"/rynda/api/{path}?cursor=clipped-gaps", $"/rynda/api/{path}?cursor=more-gaps"], requests);
        Assert.Equal(2_001, live.Value.Timeline.Count);
        Assert.Equal(2_001, live.Value.Timeline[^1].Id);
        Assert.Equal(["alert_poll_interrupted", "before_monitoring"], live.Value.Coverage.Gaps.Select(g => g.Reason));
        Assert.Null(live.Value.NextCursor);

        using var offline = Client(IncidentsCliTests.Down);
        var saved = await Read(Source(offline));
        Assert.Equal(DataOrigin.Cache, saved.Origin);
        Assert.Equal(live.At, saved.At);
        Assert.Equal(live.Value.Timeline.Count, saved.Value.Timeline.Count);
        Assert.Equal(live.Value.Coverage.Gaps.Count, saved.Value.Coverage.Gaps.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_mixed_continuation_keeps_the_previous_complete_snapshot(bool differentSnapshot)
    {
        using var original = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.Detail)));
        await Source(original).DetailAsync(42, Ct);

        var requests = 0;
        using var broken = Client((request, token) => ++requests == 1
            ? Task.FromResult(DetailPage(1, 2, "next", null))
            : differentSnapshot
                ? Task.FromResult(DetailPage(3, 1, null, null, shiftedAt: true))
                : IncidentsCliTests.Down(request, token));
        var (data, reason) = await Source(broken).DetailAsync(42, Ct);

        Assert.Equal(2, requests);
        Assert.Equal(DataOrigin.Cache, data.Origin);
        Assert.Equal(108, Assert.Single(data.Value.Timeline).Id);
        Assert.NotNull(reason);
        using var offline = Client(IncidentsCliTests.Down);
        Assert.Equal(108, Assert.Single((await Source(offline).DetailAsync(42, Ct)).Data.Value.Timeline).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_revision_restarts_once_without_saving_any_partial_response(bool changesAgain)
    {
        using var original = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.Detail)));
        await Source(original).DetailAsync(42, Ct);

        var requests = 0;
        using var changing = Client((_, _) => Task.FromResult(++requests switch
        {
            1 => DetailPage(1, 2, "next-1", null),
            2 => IncidentsCliTests.Response("""{"code":"incident_changed"}""", HttpStatusCode.Conflict),
            3 when changesAgain => DetailPage(4, 1, "next-2", null),
            3 => DetailPage(7, 1, null, null),
            4 => IncidentsCliTests.Response("""{"code":"incident_changed"}""", HttpStatusCode.Conflict),
            _ => throw new InvalidOperationException("Лишний запрос страницы"),
        }));

        var (data, _) = await Source(changing).DetailAsync(42, Ct);
        Assert.Equal(changesAgain ? 4 : 3, requests);
        Assert.Equal(changesAgain ? DataOrigin.Cache : DataOrigin.Live, data.Origin);
        Assert.Equal(changesAgain ? 108 : 7, Assert.Single(data.Value.Timeline).Id);
        using var offline = Client(IncidentsCliTests.Down);
        Assert.Equal(changesAgain ? 108 : 7, Assert.Single((await Source(offline).DetailAsync(42, Ct)).Data.Value.Timeline).Id);
    }

    [Fact]
    public async Task Null_list_members_do_not_replace_a_valid_snapshot()
    {
        using var live = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.List)));
        await Source(live).ListAsync(ct: Ct);

        const string broken = """
            {"at":"2026-11-27T12:30:00Z","since":"2026-11-20T12:30:00Z","until":"2026-11-27T12:30:00Z",
             "incidents":[null],"coverage":{"monitoringSince":null,"lastObservedAt":null,"gaps":[]}}
            """;
        using var invalid = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(broken)));
        var (saved, reason) = await Source(invalid).ListAsync(ct: Ct);

        Assert.Equal(DataOrigin.Cache, saved.Origin);
        Assert.Contains("неполными данными", reason);
        Assert.Equal(42, Assert.Single(saved.Value.Incidents).Id);
        var cache = new ResponseCache(Path.Combine(directory, "incidents.db"));
        Assert.Single(cache.Get<IncidentsResponse>("incidents")!.Value.Value.Incidents);
    }

    [Fact]
    public async Task Cache_write_failure_warns_without_losing_live_result_or_replacing_old_copy()
    {
        using var original = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.List)));
        var old = (await Source(original).ListAsync(ct: Ct)).Data;
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "incidents.db"), Pooling = false,
        }.ToString()))
        {
            await sqlite.OpenAsync(Ct);
            using var command = sqlite.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_cache_write BEFORE UPDATE ON responses
                BEGIN SELECT RAISE(ABORT, 'cache write failed'); END;
                """;
            await command.ExecuteNonQueryAsync(Ct);
        }

        var updated = IncidentsCliTests.List.Replace("\"at\":\"2026-11-27T12:00:00Z\"", "\"at\":\"2026-11-27T13:00:00Z\"",
            StringComparison.Ordinal);
        using var http = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(updated)));
        var source = Source(http);
        var (live, reason) = await source.ListAsync(ct: Ct);
        Assert.Equal(DataOrigin.Live, live.Origin);
        Assert.Equal(old.At.AddHours(1), live.At);
        Assert.Null(reason);
        Assert.Contains("кеш инцидентов не обновлён", source.CacheProblem);

        using var offline = Client(IncidentsCliTests.Down);
        var saved = (await Source(offline).ListAsync(ct: Ct)).Data;
        Assert.Equal(DataOrigin.Cache, saved.Origin);
        Assert.Equal(old.At, saved.At);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("detail")]
    [InlineData("event")]
    public async Task Delayed_response_does_not_replace_a_fresher_snapshot_in_another_cache_session(string route)
    {
        var list = route == "list";
        var wire = list ? IncidentsCliTests.List : IncidentsCliTests.Detail;
        var newer = JsonNode.Parse(wire)!.AsObject();
        var closedAt = new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero);
        newer["at"] = JsonValue.Create(closedAt);
        var closed = list ? newer["incidents"]![0]! : newer["incident"]!;
        closed["state"] = "resolved";
        closed["resolvedAt"] = JsonValue.Create(closedAt.AddMinutes(-1));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = Client(async (_, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return IncidentsCliTests.Response(wire);
        });
        using var latest = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(newer.ToJsonString())));
        var oldResult = Read(Source(slow));
        try
        {
            await started.Task.WaitAsync(Ct);
            Assert.Equal((closedAt, DataOrigin.Live, "resolved"), await Read(Source(latest)));
        }
        finally
        {
            release.TrySetResult();
            await oldResult;
        }

        Assert.Equal("unknown", (await oldResult).State);
        using var offline = Client(IncidentsCliTests.Down);
        Assert.Equal((closedAt, DataOrigin.Cache, "resolved"), await Read(Source(offline)));

        async Task<(DateTimeOffset At, DataOrigin Origin, string State)> Read(IncidentsSource source)
        {
            if (list)
            {
                var (items, _) = await source.ListAsync(ct: Ct);
                return (items.At, items.Origin, Assert.Single(items.Value.Incidents).State);
            }
            var (data, _) = route == "event" ? await source.ForEventAsync(108, Ct) : await source.DetailAsync(42, Ct);
            return (data.At, data.Origin, data.Value.Incident.State);
        }
    }

    [Fact]
    public async Task Backward_server_clock_can_update_the_cache_after_one_confirmation()
    {
        using var original = Client((_, _) => Task.FromResult(IncidentsCliTests.Response(IncidentsCliTests.Detail)));
        var (old, _) = await Source(original).DetailAsync(42, Ct);
        var afterReset = JsonNode.Parse(IncidentsCliTests.Detail)!.AsObject();
        afterReset["at"] = JsonValue.Create(old.At.AddHours(-1));
        var requests = 0;
        using var changed = Client((_, _) =>
        {
            requests++;
            return Task.FromResult(IncidentsCliTests.Response(afterReset.ToJsonString()));
        });
        var (live, _) = await Source(changed).DetailAsync(42, Ct);

        Assert.Equal(2, requests);
        Assert.Equal(DataOrigin.Live, live.Origin);
        Assert.Equal(old.At.AddHours(-1), live.At);
        using var offline = Client(IncidentsCliTests.Down);
        var (cached, _) = await Source(offline).DetailAsync(42, Ct);
        Assert.Equal(DataOrigin.Cache, cached.Origin);
        Assert.Equal(live.At, cached.At);
    }

    IncidentsSource Source(HttpClient http)
    {
        var tokens = new MemoryTokenStore();
        tokens.Set("local-test-token");
        return new(new ApiClient(http, tokens), new ResponseCache(Path.Combine(directory, "incidents.db")));
    }

    static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        ApiClient.CreateHttp(new ClientOptions { ApiBase = new Uri("http://127.0.0.1/rynda/api/") }, new IncidentsCliTests.Handler(send));

    static HttpResponseMessage DetailPage(int firstId, int count, string? nextCursor, string? gap, long? requestedId = null,
        bool shiftedAt = false)
    {
        using var json = JsonDocument.Parse(IncidentsCliTests.Detail);
        var detail = json.RootElement;
        var at = detail.GetProperty("at").GetDateTimeOffset();
        var timeline = Enumerable.Range(firstId, count).Select(id => new IncidentTimelineEvent(id, "firing", "NodeDown",
            "critical", null, at.AddHours(-2).AddSeconds(id), at.AddHours(-2).AddSeconds(id)));
        var sampleCoverage = detail.GetProperty("coverage");
        return IncidentsCliTests.Response(JsonSerializer.Serialize(new
        {
            at = shiftedAt ? at.AddSeconds(1) : at, incident = detail.GetProperty("incident"), timeline, requestedId, nextCursor,
            coverage = new
            {
                monitoringSince = sampleCoverage.GetProperty("monitoringSince"), lastObservedAt = sampleCoverage.GetProperty("lastObservedAt"),
                gaps = gap is null ? Array.Empty<IncidentGap>() : [new IncidentGap(at.AddMinutes(-5), at, gap)],
            },
        }, ApiClient.Json));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
