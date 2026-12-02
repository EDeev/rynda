using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Metrics;

namespace Rynda.Tests;

public sealed class AlertReadTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Overview_matches_panel_states_without_counting_inhibited_alerts_as_silenced()
    {
        const string now = "2026-11-27T12:00:00Z";
        const string later = "2026-11-27T12:05:00Z";
        static string Alert(string fingerprint, string state, string server, string silencedBy, string inhibitedBy) =>
            $$$"""{"fingerprint":"{{{fingerprint}}}","startsAt":"{{{now}}}","endsAt":"{{{later}}}","labels":{"alertname":"TargetDown","server":"{{{server}}}"},"status":{"state":"{{{state}}}","silencedBy":{{{silencedBy}}},"inhibitedBy":{{{inhibitedBy}}}}}""";
        var alerts = string.Join(',', Alert("firing", "active", "dorm", "[]", "[]"),
            Alert("silenced", "suppressed", "ams", "[\"silence\"]", "[]"),
            Alert("inhibited", "suppressed", "msk", "[]", "[\"firing\"]"));
        using var amHttp = new HttpClient(new FakeHttp((request, _) => Json(request.RequestUri!.AbsolutePath switch
        {
            "/scope/api/v2/alerts" => "[" + alerts + "]",
            "/scope/api/v2/silences" => "[]",
            _ => throw new InvalidOperationException(),
        })));
        var am = new Alertmanager(amHttp, Options.Create(new AlertmanagerOptions { Url = "https://am.example/scope", Token = "test-only" }));
        using var prom = new HttpClient(new FakeHttp((request, _) =>
        {
            var uri = request.RequestUri!;
            switch (uri.AbsolutePath)
            {
                case "/api/v1/rules":
                    Assert.Equal("?type=alert", uri.Query);
                    return Json("""{"status":"success","data":{"groups":[{"rules":[{"type":"alerting","name":"TargetDown","state":"pending","health":"ok","duration":120}]}]}}""");
                case "/api/v1/alerts":
                    return Json($$$"""{"status":"success","data":{"alerts":[{"labels":{"alertname":"TargetDown","server":"prg"},"state":"pending","activeAt":"{{{now}}}"}]}}""");
                case "/api/v1/query":
                    var query = System.Web.HttpUtility.ParseQueryString(uri.Query)["query"];
                    return Json(query switch
                    {
                        PromQueries.AllUp => """{"status":"success","data":{"result":[{"metric":{"server":"dorm","job":"node_dorm","instance":"dorm:9100"},"value":[0,"1"]},{"metric":{"job":"blackbox","instance":"https://down.example/"},"value":[0,"0"]}]}}""",
                        PromQueries.CertExpiry => """{"status":"success","data":{"result":[{"metric":{"instance":"https://test.example/a"},"value":[0,"1830000000"]},{"metric":{"instance":"https://test.example/b"},"value":[0,"1820000000"]}]}}""",
                        _ => throw new InvalidOperationException(),
                    });
                default:
                    throw new InvalidOperationException();
            }
        })) { BaseAddress = new Uri("https://prom.example/") };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var read = new AlertReadService(new ClientFactory(prom), Options.Create(new PrometheusOptions()), am, cache, new FixedClock());

        var overview = await read.OverviewAsync(Ct);

        Assert.Equal("dorm", Assert.Single(overview.Firing).Target);
        var pending = Assert.Single(overview.Pending);
        Assert.Equal("prg", pending.Target);
        Assert.Equal(120, pending.ForSeconds);
        Assert.Equal("ams", Assert.Single(overview.Silenced).Target);
        Assert.Equal(1, overview.RuleCount);
        Assert.Equal(2, overview.TargetsTotal);
        Assert.Equal(1, overview.TargetsUp);
        Assert.Equal("https://down.example/", Assert.Single(overview.TargetsDown).Instance);
        Assert.Equal("https://test.example/b", Assert.Single(overview.Certs).Url);
        Assert.Equal("dorm", Assert.Single(overview.Nodes));
    }

    [Fact]
    public async Task Long_history_uses_minute_steps_and_joins_across_chunk_boundaries()
    {
        var windows = new List<(long Start, long End)>();
        var prom = new FakeHttp((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                return HistoryMetadata(uri, 60, 60);
            Assert.EndsWith("/query_range", uri.AbsolutePath);
            var args = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("60", args["step"]);
            Assert.Equal("300s", args["lookback_delta"]);
            var start = long.Parse(args["start"]!);
            var end = long.Parse(args["end"]!);
            Assert.InRange(end - start, 0, 10_000 * 60);
            windows.Add((start, end));
            var t = windows.Count switch { 1 => end, 2 => start, 9 => end, _ => 0 };
            var series = new List<object>();
            if (t != 0) series.Add(HistorySeries("dorm", t));
            if (windows.Count == 1) series.Add(HistorySeries(null, end));
            if (windows.Count == 2) series.Add(HistorySeries(null, start, start + 60));
            if (windows.Count == 9)
            {
                series.Add(HistorySeries("ams", end - 60));
                series.Add(HistorySeries(null, end - 60, end));
            }
            return HistoryResult(series.ToArray());
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var client = new HttpClient(prom) { BaseAddress = new Uri("https://prom.example/") };
        var read = new AlertReadService(new ClientFactory(client), Options.Create(new PrometheusOptions()),
            null!, cache, new FixedClock());

        var history = await read.HistoryAsync(60, Ct);

        Assert.Equal(60, history.StepSeconds);
        Assert.Equal(9, windows.Count);
        for (var i = 1; i < windows.Count; i++) Assert.Equal(windows[i - 1].End + 60, windows[i].Start);
        Assert.Equal(Now, history.To);
        Assert.Equal(60 * 24 * 60 + 1 - 5, history.MissingMinutes);
        Assert.Collection(history.Events,
            live => { Assert.True(live.Open); Assert.Equal(Now, live.End); },
            justEnded =>
            {
                Assert.False(justEnded.Open);
                Assert.Equal("ams", justEnded.Target);
                Assert.Equal(Now.AddMinutes(-1), justEnded.Start);
                Assert.Equal(Now, justEnded.End);
            },
            joined =>
            {
                Assert.False(joined.Open);
                Assert.Equal("dorm", joined.Target);
                Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(windows[0].End), joined.Start);
                Assert.Equal(TimeSpan.FromMinutes(2), joined.End - joined.Start);
            });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Running_alert_is_not_split_by_outage_and_rules_count_observed_periods(bool observedQuietMinute)
    {
        var last = Now.ToUnixTimeSeconds();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var prom = new HttpClient(new FakeHttp((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                return HistoryMetadata(uri, 30, 60);
            if (uri.AbsolutePath.EndsWith("/rules", StringComparison.Ordinal))
                return Json("""{"status":"success","data":{"groups":[{"rules":[{"type":"alerting","name":"TargetDown"}]}]}}""");
            var args = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Assert.Contains("and on()", args["query"]);
            Assert.Contains("""time() - timestamp(up{job="prometheus"}) < 60""", args["query"]);
            if (long.Parse(args["end"]!) != last) return HistoryResult();
            return HistoryResult(
                HistorySeries("dorm", last - 480, last - 420, last - 180, last - 120),
                HistorySeries(null, last - 480, last - 420, last - 180, last - 120, observedQuietMinute ? last - 60 : last - 120));
        })) { BaseAddress = new Uri("https://prom.example/") };
        var read = new AlertReadService(new ClientFactory(prom), Options.Create(new PrometheusOptions()), null!, cache, new FixedClock());

        var history = await read.HistoryAsync(30, Ct);
        var episode = Assert.Single(history.Events);
        Assert.Equal(Now.AddMinutes(-8), episode.Start);
        Assert.Equal(Now.AddMinutes(observedQuietMinute ? -1 : -2), episode.End);
        Assert.False(episode.Open);
        Assert.True(episode.HasGaps);
        Assert.True(history.MissingMinutes > 0);

        var rules = await read.RulesAsync(Ct);
        Assert.Equal(1, Assert.Single(rules.Rules).Hits30Days);
        Assert.Equal(history.MissingMinutes, rules.HistoryMissingMinutes);
    }

    [Theory]
    [InlineData(120, "300s")]
    [InlineData(600, "660s")]
    [InlineData(null, "300s")]
    public async Task History_preserves_an_episode_across_rule_evaluations(int? intervalSeconds, string expectedLookback)
    {
        var last = Now.ToUnixTimeSeconds();
        var evaluationMinutes = (intervalSeconds ?? 600) / 60;
        var first = last - 3 * evaluationMinutes * 60;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var prom = new HttpClient(new FakeHttp((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/query", StringComparison.Ordinal))
                return HistoryMetadata(uri, 30, intervalSeconds);
            if (uri.AbsolutePath.EndsWith("/rules", StringComparison.Ordinal))
                return Json("""{"status":"success","data":{"groups":[{"rules":[{"type":"alerting","name":"TargetDown"}]}]}}""");
            var args = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Assert.Contains("""ALERTS{alertstate="firing"} and on()""", args["query"]);
            Assert.DoesNotContain("timestamp(ALERTS", args["query"]);
            Assert.Equal("60", args["step"]);
            Assert.Equal(expectedLookback, args["lookback_delta"]);
            if (long.Parse(args["end"]!) != last) return HistoryResult();

            /* Prometheus повторяет последнее значение между вычислениями. В последней точке пришла метка stale. */
            var covered = Enumerable.Range(0, evaluationMinutes * 3 + 1).Select(i => first + i * 60).ToArray();
            var lookbackMinutes = int.Parse(args["lookback_delta"]!.TrimEnd('s')) / 60;
            var firing = covered.SkipLast(1).Where((_, i) => i % evaluationMinutes < lookbackMinutes).ToArray();
            return HistoryResult(HistorySeries("dorm", firing), HistorySeries(null, covered));
        })) { BaseAddress = new Uri("https://prom.example/") };
        var read = new AlertReadService(new ClientFactory(prom), Options.Create(new PrometheusOptions()), null!, cache, new FixedClock());

        var history = await read.HistoryAsync(30, Ct);
        var episode = Assert.Single(history.Events);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(first), episode.Start);
        Assert.Equal(intervalSeconds.HasValue ? Now : Now.AddMinutes(-6), episode.End);
        Assert.False(episode.Open);
        Assert.Equal(!intervalSeconds.HasValue, episode.HasGaps);
        Assert.Equal(intervalSeconds.HasValue, history.MissingMinutes.HasValue);
        Assert.Equal(1, Assert.Single((await read.RulesAsync(Ct)).Rules).Hits30Days);
    }

    [Fact]
    public async Task Malformed_alert_snapshot_is_not_reported_as_an_empty_snapshot()
    {
        using var client = new HttpClient(new FakeHttp((request, _) =>
        {
            Assert.Equal("/scope/api/v2/alerts", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            return Json("""[{"fingerprint":"abc","labels":{"alertname":"Down"}}]""");
        }));
        var alertmanager = new Alertmanager(client, Options.Create(new AlertmanagerOptions
        {
            Url = "https://am.example/scope", Token = "test-only",
        }));

        await Assert.ThrowsAsync<AlertmanagerUnavailableException>(() => AlertReadSource.GetAlertmanagerAlertsAsync(alertmanager, Ct));
    }

    internal static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    static HttpResponseMessage HistoryResult(params object[] result) =>
        Json(JsonSerializer.Serialize(new { status = "success", data = new { result } }));

    static HttpResponseMessage HistoryMetadata(Uri uri, int days, int? evaluationSeconds)
    {
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query)["query"];
        if (query == PromQueries.AllUp) return HistoryResult();
        Assert.Equal($$"""max(max_over_time(prometheus_rule_group_interval_seconds{job="prometheus"}[{{days}}d] @ {{Now.ToUnixTimeSeconds()}}))""", query);
        return evaluationSeconds is { } seconds
            ? Json($$$"""{"status":"success","data":{"result":[{"metric":{},"value":[0,"{{{seconds}}}"]}]}}""")
            : HistoryResult();
    }

    static object HistorySeries(string? server, params long[] times) => new
    {
        metric = server is null ? new Dictionary<string, string>() : new Dictionary<string, string>
        {
            ["alertname"] = "TargetDown", ["server"] = server, ["alertstate"] = "firing",
        },
        values = times.Select(timestamp => new object[] { timestamp, "1" }),
    };

    internal sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        public FakeHttp(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> reply)
            : this((request, ct) => Task.FromResult(reply(request, ct))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, cancellationToken);
    }

    internal sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
