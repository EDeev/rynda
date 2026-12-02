using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Alerts;
using Rynda.Api.Metrics;
using Rynda.Core;
using static Rynda.Tests.AlertReadTests;

namespace Rynda.Tests;

public sealed class SilenceEndpointTests
{
    const string Route = "/rynda/api/alerts/silences";
    const string Password = "постоянный-пароль-2";
    const string Id = "a374ccdd-f23a-4d0a-8067-990e28b665a2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Interrupted_node_creation_returns_confirmed_ids_and_leaves_the_last_outcome_unknown()
    {
        var prom = new FakeHttp((_, _) => Json("""
            {"status":"success","data":{"result":[
              {"metric":{"job":"node_dorm","server":"dorm","instance":"dorm:9100"},"value":[1794394422,"1"]},
              {"metric":{"job":"ssh","instance":"dorm:31415"},"value":[1794394422,"1"]}
            ]}}
            """));
        var requests = new List<HttpMethod>();
        var am = new FakeHttp((request, _) =>
        {
            requests.Add(request.Method);
            Assert.Equal(HttpMethod.Post, request.Method);
            return requests.Count == 1
                ? Json($$"""{"silenceID":"{{Id}}"}""")
                : throw new HttpRequestException("Внутренний ответ источника");
        });
        await using var api = await Start(prom, am);
        var (http, _) = await api.LoginAsync(Password);

        var response = await http.PostAsJsonAsync(Route, new CreateSilenceRequest("node:dorm", 1, "Причина владельца"), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("alertmanager_unavailable", body.GetProperty("code").GetString());
        Assert.Equal(Id, Assert.Single(body.GetProperty("confirmedIds").EnumerateArray()).GetString());
        Assert.True(body.GetProperty("outcomeUnknown").GetBoolean());
        var detail = body.GetProperty("detail").GetString();
        Assert.Contains("Проверьте список", detail);
        Assert.DoesNotContain("Внутренний ответ источника", detail);
        Assert.DoesNotContain("Причина владельца", detail);
        Assert.Equal([HttpMethod.Post, HttpMethod.Post], requests);
    }

    [Fact]
    public async Task Read_errors_distinguish_prometheus_timeout_from_alertmanager_failure()
    {
        var prom = new FakeHttp((_, _) => PrometheusTimeout());
        var am = new FakeHttp((_, _) => Json("{}", HttpStatusCode.BadGateway));
        await using var api = await Start(prom, am);
        var (http, _) = await api.LoginAsync(Password);

        var timedOut = await http.GetAsync("/rynda/api/alerts/history?days=1", Ct);
        Assert.Equal(HttpStatusCode.BadGateway, timedOut.StatusCode);
        var timeoutBody = await timedOut.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("prometheus_unavailable", timeoutBody.GetProperty("code").GetString());

        var amDown = await http.GetAsync(Route, Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, amDown.StatusCode);
        var readBody = await amDown.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("alertmanager_unavailable", readBody.GetProperty("code").GetString());
        Assert.Contains("Обновите данные", readBody.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Exact_alert_rejects_ambiguous_labels_and_posts_only_verified_labels()
    {
        var now = DateTimeOffset.UtcNow;
        var writes = 0;
        object Alert(string fingerprint, string mount) => new
        {
            fingerprint, startsAt = now, endsAt = now.AddMinutes(5),
            labels = new { alertname = "DiskSpaceLow", server = "dorm", mountpoint = mount, severity = "critical" },
            status = new { state = "active", silencedBy = Array.Empty<string>(), inhibitedBy = Array.Empty<string>() },
        };
        var am = new FakeHttp(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
                return Json(JsonSerializer.Serialize(new[] { Alert("first", "/"), Alert("second", "/data") }));
            writes++;
            Assert.Equal(HttpMethod.Post, request.Method);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var matchers = doc.RootElement.GetProperty("matchers").Deserialize<SilenceMatcher[]>(JsonSerializerOptions.Web)!;
            Assert.Contains(new SilenceMatcher("mountpoint", "/", false, true), matchers);
            Assert.Contains(new SilenceMatcher("severity", "critical", false, true), matchers);
            Assert.All(matchers, m => { Assert.False(m.IsRegex); Assert.True(m.IsEqual); });
            return Json($$"""{"silenceID":"{{Id}}"}""");
        });
        var prom = new FakeHttp((_, _) => Json("""{"status":"success","data":{"alerts":[]}}"""));
        await using var api = await Start(prom, am);
        var (http, _) = await api.LoginAsync(Password);

        var labels = new Dictionary<string, string> { ["alertname"] = "DiskSpaceLow", ["server"] = "dorm" };
        var request = new CreateSilenceRequest("alert", 1, "Профилактика", labels);
        var invalid = await http.PostAsJsonAsync(Route, request, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var rawMatchers = await http.PostAsJsonAsync(Route, new { target = "alert", hours = 1, reason = "test", labels,
            matchers = new[] { new SilenceMatcher("server", ".*", true, true) } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, rawMatchers.StatusCode);
        Assert.Equal(0, writes);
        labels.Add("mountpoint", "/");
        (await http.PostAsJsonAsync(Route, request, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task Unknown_or_invalid_target_never_writes_and_known_node_uses_equality_matchers()
    {
        var postBodies = new List<JsonElement>();
        var prom = new FakeHttp((request, _) =>
        {
            Assert.EndsWith("/query", request.RequestUri!.AbsolutePath);
            return Json("""{"status":"success","data":{"result":[{"metric":{"job":"node_dorm","server":"dorm","instance":"dorm:9100"},"value":[1794394422,"1"]}]}}""");
        });
        var am = new FakeHttp(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/scope/api/v2/silences", request.RequestUri!.AbsolutePath);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            postBodies.Add(doc.RootElement.Clone());
            return Json($$"""{"silenceID":"{{Id}}"}""");
        });
        await using var api = await Start(prom, am);
        var (http, _) = await api.LoginAsync(Password);

        var unknown = await http.PostAsJsonAsync(Route, new CreateSilenceRequest("node:unknown", 1, "Тест"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var missingReason = await http.PostAsJsonAsync(Route, new CreateSilenceRequest("node:dorm", 1, "  "), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        Assert.Empty(postBodies);
        var success = await http.PostAsJsonAsync(Route, new CreateSilenceRequest("node:dorm", 1.5, " Тест "), Ct);
        success.EnsureSuccessStatusCode();
        Assert.Equal([Id], (await success.Content.ReadFromJsonAsync<CreatedSilences>(Ct))!.Ids);
        var post = Assert.Single(postBodies);
        var matcher = Assert.Single(post.GetProperty("matchers").EnumerateArray());
        Assert.Equal("dorm", matcher.GetProperty("value").GetString());
        Assert.Equal("server", matcher.GetProperty("name").GetString());
        Assert.True(matcher.GetProperty("isEqual").GetBoolean());
        Assert.False(matcher.GetProperty("isRegex").GetBoolean());
        Assert.Equal("Тест", post.GetProperty("comment").GetString());
    }

    [Fact]
    public async Task Temporary_password_cannot_list_or_mutate_silences()
    {
        var unexpected = new FakeHttp((_, _) => Unexpected());
        await using var api = await Start(unexpected, unexpected);
        await api.SetPasswordAsync(Password, temporary: true);
        var (http, _) = await api.LoginAsync(Password);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(Route, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.DeleteAsync($"{Route}/{Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Extend_preserves_existing_scope_and_reads_new_id_while_remove_handles_missing_id()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        var end = start.AddDays(2);
        const string replacementId = "04cb5ad8-618a-40be-9b20-209c912d1d04";
        var matcher = new SilenceMatcher("instance", "srv[0-9]+", true, true);
        var requests = new List<HttpMethod>();
        var am = new FakeHttp(async (request, ct) =>
        {
            requests.Add(request.Method);
            if (request.Method == HttpMethod.Get)
            {
                Assert.EndsWith($"/silence/{Id}", request.RequestUri!.AbsolutePath);
                return Json(JsonSerializer.Serialize(new { id = Id, startsAt = start, endsAt = end, matchers = new[] { matcher },
                    status = new { state = "active" } }, JsonSerializerOptions.Web));
            }
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/silences", request.RequestUri!.AbsolutePath);
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var silence = doc.RootElement;
                Assert.Equal(Id, silence.GetProperty("id").GetString());
                Assert.Equal(start, silence.GetProperty("startsAt").GetDateTimeOffset());
                Assert.Equal(end.AddHours(2), silence.GetProperty("endsAt").GetDateTimeOffset());
                Assert.Equal("Новая причина", silence.GetProperty("comment").GetString());
                Assert.Equal(matcher, Assert.Single(silence.GetProperty("matchers").Deserialize<SilenceMatcher[]>(JsonSerializerOptions.Web)!));
                return Json($$"""{"silenceID":"{{replacementId}}"}""");
            }
            Assert.Equal(HttpMethod.Delete, request.Method);
            Assert.EndsWith($"/silence/{replacementId}", request.RequestUri!.AbsolutePath);
            return Json("{}", HttpStatusCode.NotFound);
        });
        await using var api = await Start(new FakeHttp((_, _) => Unexpected()), am);
        var (http, _) = await api.LoginAsync(Password);
        var extend = await http.PostAsJsonAsync($"{Route}/{Id}/extend", new ExtendSilenceRequest(2, "Новая причина"), Ct);
        extend.EnsureSuccessStatusCode();
        Assert.Equal(replacementId, (await extend.Content.ReadFromJsonAsync<ExtendedSilence>(Ct))!.Id);
        var remove = await http.DeleteAsync($"{Route}/{replacementId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, remove.StatusCode);
        Assert.Equal([HttpMethod.Get, HttpMethod.Post, HttpMethod.Delete], requests);
    }

    static HttpResponseMessage Unexpected() => throw new Xunit.Sdk.XunitException("Upstream should not run");

    static HttpResponseMessage PrometheusTimeout() => throw new TaskCanceledException("monitoring timeout", new TimeoutException());

    static async Task<ApiFactory> Start(HttpMessageHandler prom, HttpMessageHandler am)
    {
        var api = await ApiFactory.StartAsync(new()
        {
            ["Alertmanager:Url"] = "https://am.example/scope", ["Alertmanager:Token"] = "test-only",
            ["Notifications:Enabled"] = "false",
        }, services =>
        {
            services.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom);
            services.AddHttpClient<Alertmanager>().ConfigurePrimaryHttpMessageHandler(() => am);
        });
        await api.SetPasswordAsync(Password, temporary: false);
        return api;
    }
}
