using System.Net;
using System.Net.Http.Json;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class SummarySourceTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    static readonly ServersResponse Servers = new(Now.AddMinutes(-1), []);
    static readonly ServicesResponse Services = new(Now.AddMinutes(-2), [], []);
    static readonly CertInfo[] Certificates = [new("https://example.org/", Now.AddDays(5), 5, true)];
    static readonly AlertsResponse Alerts = new(Now.AddMinutes(-3), [], [], [], [], 2, 1, 1, [], [], [], []);

    readonly string directory = Directory.CreateTempSubdirectory("rynda-summary-").FullName;
    ResponseCache Cache() => new(Path.Combine(directory, "summary.db"));

    [Fact]
    public async Task Reads_four_live_sections_with_their_own_timestamps_and_existing_cache_keys()
    {
        using var http = CreateHttp((path, _) => Task.FromResult(Live(path)));
        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        AssertSection(summary.Servers, DataOrigin.Live, Servers.At);
        Assert.Empty(summary.Servers.Data!.Value.Servers);
        AssertSection(summary.Services, DataOrigin.Live, Services.At);
        AssertSection(summary.Certificates, DataOrigin.Live, Now);
        Assert.Equal("https://example.org/", Assert.Single(summary.Certificates.Data!.Value).Url);
        AssertSection(summary.Alerts, DataOrigin.Live, Alerts.At);

        var cache = Cache();
        Assert.Equal(Servers.At, cache.Get<ServersResponse>("servers")?.At);
        Assert.Equal(Services.At, cache.Get<ServicesResponse>("services")?.At);
        Assert.Equal(Now, cache.Get<IReadOnlyList<CertInfo>>("certs")?.At);
        Assert.Equal(Alerts.At, cache.Get<AlertsResponse>("alerts")?.At);
    }

    [Fact]
    public async Task Partial_failure_keeps_each_sections_origin_timestamp_and_reason()
    {
        var cache = Cache();
        Assert.True(cache.Put("servers", Servers, Servers.At));
        Assert.True(cache.Put("alerts", Alerts, Alerts.At));
        using var http = CreateHttp((path, _) => Task.FromResult(path switch
        {
            "servers" => RateLimited(11),
            "services" => RateLimited(22),
            "certs" => Live(path),
            "alerts" => RateLimited(33),
            _ => throw new InvalidOperationException(path),
        }));

        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        AssertSection(summary.Servers, DataOrigin.Cache, Servers.At, "11 с");
        Assert.Null(summary.Services.Data);
        Assert.Contains("22 с", summary.Services.Reason);
        AssertSection(summary.Certificates, DataOrigin.Live, Now);
        AssertSection(summary.Alerts, DataOrigin.Cache, Alerts.At, "33 с");
    }

    [Fact]
    public async Task Error_other_than_unavailability_does_not_hide_behind_cache_or_discard_other_sections()
    {
        Assert.True(Cache().Put("services", Services, Services.At));
        using var http = CreateHttp((path, _) => Task.FromResult(path == "services"
            ? Json(new { detail = "Раздел отключён" }, HttpStatusCode.NotFound)
            : Live(path)));

        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        Assert.Null(summary.Services.Data);
        Assert.Equal("Раздел отключён", summary.Services.Reason);
        AssertSection(summary.Servers, DataOrigin.Live, Servers.At);
        AssertSection(summary.Certificates, DataOrigin.Live, Now);
        AssertSection(summary.Alerts, DataOrigin.Live, Alerts.At);
    }

    [Fact]
    public async Task Malformed_objects_can_use_valid_cache_and_never_become_live_or_replace_it()
    {
        Assert.True(Cache().Put("servers", Servers, Servers.At));
        using var http = CreateHttp((path, _) => Task.FromResult(path is "servers" or "services"
            ? Json(new { })
            : Live(path)));

        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        AssertSection(summary.Servers, DataOrigin.Cache, Servers.At, "API ответил не тем");
        Assert.Null(summary.Services.Data);
        Assert.Contains("API ответил не тем", summary.Services.Reason);
        AssertSection(summary.Certificates, DataOrigin.Live, Now);
        AssertSection(summary.Alerts, DataOrigin.Live, Alerts.At);
        Assert.Empty(Cache().Get<ServersResponse>("servers")!.Value.Value.Servers);
        Assert.Null(Cache().Get<ServicesResponse>("services"));
    }

    [Fact]
    public async Task Null_collection_elements_do_not_replace_valid_cached_data()
    {
        var cache = Cache();
        Assert.True(cache.Put("servers", Servers, Servers.At));
        Assert.True(cache.Put("certs", Certificates, Now.AddDays(-1)));
        using var http = CreateHttp((path, _) => Task.FromResult(path switch
        {
            "servers" => Json(new { at = Now, servers = new ServerStatus?[] { null } }),
            "certs" => Json(new CertInfo?[] { null }),
            _ => Live(path),
        }));

        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        AssertSection(summary.Servers, DataOrigin.Cache, Servers.At, "неполными данными");
        Assert.Empty(summary.Servers.Data!.Value.Servers);
        AssertSection(summary.Certificates, DataOrigin.Cache, Now.AddDays(-1), "неполными данными");
        Assert.Equal(Certificates[0], Assert.Single(summary.Certificates.Data!.Value));
        Assert.Empty(Cache().Get<ServersResponse>("servers")!.Value.Value.Servers);
        Assert.Equal(Certificates[0], Assert.Single(Cache().Get<IReadOnlyList<CertInfo>>("certs")!.Value.Value));
    }

    [Fact]
    public async Task An_old_cache_entry_without_required_collections_is_unavailable()
    {
        Assert.True(Cache().Put("servers", new { at = Servers.At }, Servers.At));
        using var http = CreateHttp((path, _) => Task.FromResult(path == "servers" ? RateLimited(11) : Live(path)));

        var summary = await Source(http).ReadAsync(TestContext.Current.CancellationToken);

        Assert.Null(summary.Servers.Data);
        Assert.Contains("11 с", summary.Servers.Reason);
        AssertSection(summary.Services, DataOrigin.Live, Services.At);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "token_invalid", typeof(SignInRequiredException))]
    [InlineData(HttpStatusCode.Forbidden, "password_change_required", typeof(PasswordChangeRequiredException))]
    [InlineData(HttpStatusCode.Unauthorized, "unexpected_code", typeof(ApiException))]
    public async Task Authentication_failure_aborts_the_read_even_with_cached_data(HttpStatusCode status, string code, Type error)
    {
        Assert.True(Cache().Put("services", Services, Services.At));
        using var http = CreateHttp((path, _) => Task.FromResult(path switch
        {
            "servers" => Live(path),
            "services" => Json(new { code }, status),
            _ => throw new InvalidOperationException("Запрос после отказа авторизации"),
        }));

        await Assert.ThrowsAsync(error, () => Source(http).ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_is_propagated_without_using_cache_or_reading_later_sections()
    {
        using var requested = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.True(Cache().Put("services", Services, Services.At));
        using var http = CreateHttp((path, token) =>
        {
            if (path == "servers") return Task.FromResult(Live(path));
            Assert.Equal("services", path);
            requested.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Live(path));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Source(http).ReadAsync(requested.Token));
    }

    SummarySource Source(HttpClient http) => new(new ApiClient(http, new MemoryTokenStore()), Cache(), new Clock());

    static HttpClient CreateHttp(Func<string, CancellationToken, Task<HttpResponseMessage>> send) =>
        ApiClient.CreateHttp(new ClientOptions { ApiBase = new Uri("http://127.0.0.1/rynda/api/") }, new Handler(send));

    static HttpResponseMessage Live(string path) => path switch
    {
        "servers" => Json(Servers),
        "services" => Json(Services),
        "certs" => Json(Certificates),
        "alerts" => Json(Alerts),
        _ => throw new InvalidOperationException(path),
    };

    static HttpResponseMessage Json<T>(T value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value, options: ApiClient.Json) };

    static HttpResponseMessage RateLimited(int seconds)
    {
        var response = Json(new { }, HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        return response;
    }

    static void AssertSection<T>(SummarySection<T> section, DataOrigin origin, DateTimeOffset at, string? reason = null)
    {
        var data = Assert.IsType<Fetched<T>>(section.Data);
        Assert.Equal(origin, data.Origin);
        Assert.Equal(at, data.At);
        if (reason is null) Assert.Null(section.Reason);
        else Assert.Contains(reason, section.Reason);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class Handler(Func<string, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return send(request.RequestUri!.Segments[^1], cancellationToken);
        }
    }
}
