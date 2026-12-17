using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Catalog;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class CatalogStatusTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Seed_matches_the_verified_panel_snapshot()
    {
        Assert.Equal(8, CatalogPanelSeed.Groups.Length);
        Assert.Equal(31, CatalogPanelSeed.Items.Length);
        var lines = new List<string>();
        foreach (var group in CatalogPanelSeed.Groups)
        {
            lines.Add(string.Join('\t', group.Code, group.Title, group.Sort));
            lines.AddRange(CatalogPanelSeed.Items.Where(item => item.GroupId == group.Id).Select(item =>
                string.Join('\t', item.Title, item.Url, item.Sort, item.CheckKind, item.CheckTarget)));
        }

        // SHA-256 of the ordered seed rows, including links and check arguments.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        Assert.Equal("962854E1808790E2DDF859906EA692D7EE911B0A14AC21F9F71517C058F89878", hash);
        Assert.Equal(31, CatalogPanelSeed.Items.Select(item => item.Id).Distinct().Count());
    }

    [Fact]
    public async Task Statuses_match_panel_checks_and_are_cached()
    {
        var bb = CatalogPanelSeed.Items.Where(item => item.CheckKind == "bb").DistinctBy(item => item.CheckTarget).Take(3).ToArray();
        var prom = CatalogPanelSeed.Items.Single(item => item.CheckKind == "prom");
        var direct = CatalogPanelSeed.Items.Single(item => item.CheckKind == "http");
        var none = CatalogPanelSeed.Items.First(item => item.CheckKind is null);
        var queries = new FakePrometheus();
        queries.Override["probe_success"] = Vector(
            (bb[0].CheckTarget!, "1"), (bb[1].CheckTarget!, "0"), (bb[1].CheckTarget!, "1"),
            (bb[2].CheckTarget!, "NaN"));
        queries.Override[prom.CheckTarget!] = Vector(("vpn", "1"));
        using var probe = new DirectProbe(HttpStatusCode.Unauthorized);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var status = new CatalogStatusService(new Clients(queries, probe), Options.Create(new PrometheusOptions()), cache);
        var input = bb.Append(prom).Append(direct).Append(none)
            .Select(item => (item.Id, item.Url, item.CheckKind, item.CheckTarget)).ToArray();

        var result = await status.ReadAsync(input, Ct);
        Assert.Equal(CatalogStatus.Ok, result[bb[0].Id]);
        Assert.Equal(CatalogStatus.Down, result[bb[1].Id]);
        Assert.Equal(CatalogStatus.Unknown, result[bb[2].Id]);
        Assert.Equal(CatalogStatus.Ok, result[prom.Id]);
        Assert.Equal(CatalogStatus.Ok, result[direct.Id]);
        Assert.Equal(CatalogStatus.Unknown, result[none.Id]);

        _ = await status.ReadAsync(input, Ct);
        Assert.Equal(2, queries.Queries.Count);
        Assert.Equal(new[] { direct.Url }, probe.Urls);
    }

    [Fact]
    public async Task Unrecognized_direct_and_prometheus_checks_are_ignored()
    {
        var prom = CatalogPanelSeed.Items.Single(item => item.CheckKind == "prom");
        var direct = CatalogPanelSeed.Items.Single(item => item.CheckKind == "http");
        const string changedUrl = "https://other.example/";
        var queries = new FakePrometheus();
        using var probe = new DirectProbe(HttpStatusCode.OK);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var status = new CatalogStatusService(new Clients(queries, probe), Options.Create(new PrometheusOptions()), cache);

        var result = await status.ReadAsync([
            (direct.Id, changedUrl, direct.CheckKind, direct.CheckTarget),
            (prom.Id, prom.Url, prom.CheckKind, "vector(1)"),
            (Guid.NewGuid(), prom.Url, prom.CheckKind, "up{job=\"x\"} or vector(1)"),
            (Guid.NewGuid(), prom.Url, prom.CheckKind, "up{job=\"x\"}\n"),
            (Guid.NewGuid(), "javascript:alert(1)", direct.CheckKind, "javascript:alert(1)")
        ], Ct);

        Assert.Equal(5, result.Count);
        Assert.All(result.Values, value => Assert.Equal(CatalogStatus.Unknown, value));
        Assert.Empty(queries.Queries);
        Assert.Empty(probe.Urls);
    }

    [Fact]
    public async Task New_links_can_use_an_exact_existing_blackbox_label()
    {
        var id = Guid.NewGuid();
        var missing = Guid.NewGuid();
        const string target = "https://catalog.example/health";
        var queries = new FakePrometheus();
        queries.Override["probe_success"] = Vector((target, "1"));
        using var probe = new DirectProbe(HttpStatusCode.OK);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var status = new CatalogStatusService(new Clients(queries, probe), Options.Create(new PrometheusOptions()), cache);

        var result = await status.ReadAsync([
            (id, "https://catalog.example/", "bb", target),
            (missing, "https://catalog.example/", "bb", target + "/")
        ], Ct);

        Assert.Equal(CatalogStatus.Ok, result[id]);
        Assert.Equal(CatalogStatus.Unknown, result[missing]);
        Assert.Equal(new[] { "probe_success" }, queries.Queries);
        Assert.Empty(probe.Urls);
    }

    [Theory]
    [InlineData(null, CatalogStatus.Down)]
    [InlineData("NaN", CatalogStatus.Unknown)]
    public async Task Named_check_distinguishes_empty_results_from_a_missing_sample(string? reading, CatalogStatus expected)
    {
        var prom = CatalogPanelSeed.Items.Single(item => item.CheckKind == "prom");
        var queries = new FakePrometheus();
        queries.Override[prom.CheckTarget!] = reading is null ? Vector() : Vector(("vpn", reading));
        using var probe = new DirectProbe(HttpStatusCode.OK);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var status = new CatalogStatusService(new Clients(queries, probe), Options.Create(new PrometheusOptions()), cache);

        var result = await status.ReadAsync([(prom.Id, prom.Url, prom.CheckKind, prom.CheckTarget)], Ct);

        Assert.Equal(expected, result[prom.Id]);
    }

    [Fact]
    public async Task Monitoring_failure_leaves_other_checks_available()
    {
        var bb = CatalogPanelSeed.Items.First(item => item.CheckKind == "bb");
        var prom = CatalogPanelSeed.Items.Single(item => item.CheckKind == "prom");
        var direct = CatalogPanelSeed.Items.Single(item => item.CheckKind == "http");
        var queries = new FakePrometheus { Down = true };
        using var probe = new DirectProbe(HttpStatusCode.ServiceUnavailable);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var status = new CatalogStatusService(new Clients(queries, probe), Options.Create(new PrometheusOptions()), cache);
        var input = new[] { bb, prom, direct }.Select(item => (item.Id, item.Url, item.CheckKind, item.CheckTarget));

        var result = await status.ReadAsync(input, Ct);

        Assert.Equal(CatalogStatus.Unknown, result[bb.Id]);
        Assert.Equal(CatalogStatus.Unknown, result[prom.Id]);
        Assert.Equal(CatalogStatus.Down, result[direct.Id]);
    }

    static string Vector(params (string Instance, string Value)[] rows) =>
        JsonSerializer.Serialize(new
        {
            status = "success",
            data = new
            {
                result = rows.Select(row => new
                {
                    metric = new { instance = row.Instance },
                    value = new object[] { 0, row.Value }
                })
            }
        });

    sealed class Clients(FakePrometheus prom, DirectProbe direct) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name switch
        {
            MetricsService.HttpClientName => new HttpClient(prom, disposeHandler: false)
                { BaseAddress = new Uri("https://prometheus.example/") },
            CatalogStatusService.HttpClientName => new HttpClient(direct, disposeHandler: false),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    sealed class DirectProbe(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
