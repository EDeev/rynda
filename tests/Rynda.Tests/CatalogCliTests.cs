using System.Net;
using System.Text;
using System.Text.Json;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class CatalogCliTests : IDisposable
{
    const string Catalog = """
        {
          "cursor": 5,
          "nextOffset": null,
          "groups": [
            {"id":"00000000-0000-0000-0000-000000000001","code":"providers","title":"Провайдеры","sort":1,"version":1,"updatedAt":"2026-11-27T12:00:00Z","deletedAt":null},
            {"id":"00000000-0000-0000-0000-000000000002","code":"development","title":"Разработка","sort":2,"version":2,"updatedAt":"2026-11-27T12:00:00Z","deletedAt":null}
          ],
          "items": [
            {"id":"00000000-0000-0000-0000-000000000003","groupId":"00000000-0000-0000-0000-000000000001","title":"Облако\u001b[2J","url":"https://example.com/","note":"Управление счётом","tags":["Инфраструктура"],"sort":1,"version":3,"updatedAt":"2026-11-27T12:00:00Z","deletedAt":null,"check":{"kind":"bb","target":"https://example.com/"},"status":"down"},
            {"id":"00000000-0000-0000-0000-000000000004","groupId":"00000000-0000-0000-0000-000000000002","title":"Forgejo","url":"https://example.org/","note":null,"tags":["Репозитории"],"sort":1,"version":4,"updatedAt":"2026-11-27T12:00:00Z","deletedAt":null,"check":{"kind":"bb","target":"https://example.org/"},"status":"unknown"},
            {"id":"00000000-0000-0000-0000-000000000005","groupId":null,"title":"Закладки","url":"https://example.net/","note":null,"tags":[],"sort":1,"version":5,"updatedAt":"2026-11-27T12:00:00Z","deletedAt":null,"check":null,"status":null}
          ]
        }
        """;

    readonly string directory = Directory.CreateTempSubdirectory("rynda-cli-catalog-").FullName;
    static readonly DateTimeOffset Downloaded = new(2026, 11, 27, 12, 30, 0, TimeSpan.Zero);
    readonly Clock clock = new();

    [Fact]
    public async Task Full_catalog_shows_groups_links_and_notes_without_terminal_control_characters()
    {
        var result = await Run(Live, "catalog");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Contains("Провайдеры (providers)", result.Out);
        Assert.Contains("Инфраструктура", result.Out);
        Assert.Contains("Управление счётом", result.Out);
        Assert.Contains("https://example.com/", result.Out);
        Assert.Contains("проверка не прошла", result.Out);
        Assert.Contains("нет данных проверки", result.Out);
        Assert.Contains("без проверки", result.Out);
        Assert.Contains("Без раздела", result.Out);
        Assert.DoesNotContain('\u001b', result.Out);
    }

    [Theory]
    [InlineData("providers", "счетом", "Облако")]
    [InlineData("ПРОВАЙДЕРЫ", "инфраструктура", "Облако")]
    [InlineData("--search", "репозитории", "Forgejo")]
    [InlineData("--search", "example.net", "Закладки")]
    public async Task Catalog_filters_by_section_and_matches_fields_case_insensitively(string section, string query, string title)
    {
        var result = await Run(Live, "catalog", section, query, "--json");

        Assert.Equal(CliApp.Ok, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        var root = json.RootElement;
        Assert.Equal("live", root.GetProperty("origin").GetString());
        Assert.Equal(Downloaded, root.GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("offlineReason").ValueKind);
        var item = Assert.Single(root.GetProperty("data").GetProperty("items").EnumerateArray());
        Assert.StartsWith(title, item.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Filtered_online_read_saves_the_entire_catalog_for_offline_search()
    {
        Assert.Equal(CliApp.Ok, (await Run(Live, "catalog", "providers")).Code);

        clock.Now = Downloaded.AddDays(1);
        var unavailable = await Run(_ => throw new HttpRequestException("нет сети"), "catalog", "development");
        Assert.Equal(CliApp.Stale, unavailable.Code);
        Assert.Contains("сохранённые данные от 27 ноября 12:30", unavailable.Out);
        Assert.Contains("Forgejo", unavailable.Out);

        var result = await Run(_ => Response("{}"), "catalog", "development", "--json");

        Assert.Equal(CliApp.Stale, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        var root = json.RootElement;
        Assert.Equal("cache", root.GetProperty("origin").GetString());
        Assert.Equal(Downloaded, root.GetProperty("at").GetDateTimeOffset());
        Assert.NotNull(root.GetProperty("offlineReason").GetString());
        var item = Assert.Single(root.GetProperty("data").GetProperty("items").EnumerateArray());
        Assert.Equal("Forgejo", item.GetProperty("title").GetString());
        Assert.Equal("unknown", item.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, true)]
    [InlineData(100, true)]
    [InlineData(100, false)]
    public async Task Conflicting_concurrent_reads_verify_the_current_cursor_after_restore(int oldCursor, bool oldFinishesLast)
    {
        var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        var authoritative = Catalog.Replace("\"status\":\"down\"", "\"status\":\"ok\"", StringComparison.Ordinal);
        var oldCalls = 0;
        var newCalls = 0;
        var old = Run(async (_, token) =>
        {
            if (++oldCalls > 1) return Response(authoritative);
            oldStarted.SetResult();
            await oldRelease.Task.WaitAsync(token);
            return Response(Catalog.Replace("\"cursor\": 5", $"\"cursor\": {oldCursor}", StringComparison.Ordinal));
        }, "catalog");

        await oldStarted.Task.WaitAsync(ct);
        clock.Now = Downloaded.AddMinutes(1);
        var newer = Run(async (_, token) =>
        {
            if (++newCalls > 1) return Response(authoritative);
            newStarted.SetResult();
            await newRelease.Task.WaitAsync(token);
            return Response(authoritative);
        }, "catalog");

        var first = oldFinishesLast ? (Request: newer, Release: newRelease) : (Request: old, Release: oldRelease);
        var last = oldFinishesLast ? (Request: old, Release: oldRelease) : (Request: newer, Release: newRelease);
        try
        {
            await newStarted.Task.WaitAsync(ct);
            clock.Now = Downloaded.AddMinutes(2);
            first.Release.SetResult();
            Assert.Equal(CliApp.Ok, (await first.Request).Code);

            clock.Now = Downloaded.AddMinutes(3);
            last.Release.SetResult();
            Assert.Equal(CliApp.Ok, (await last.Request).Code);
        }
        finally
        {
            oldRelease.TrySetResult();
            newRelease.TrySetResult();
            await Task.WhenAll(old, newer);
        }

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        var wasRefreshed = oldCursor > 5;
        Assert.Equal(wasRefreshed ? 3 : 2, oldCalls + newCalls);
        Assert.Equal(CliApp.Stale, cached.Code);
        using var json = JsonDocument.Parse(cached.Out);
        var root = json.RootElement;
        var savedAt = Downloaded.AddMinutes(oldFinishesLast && !wasRefreshed ? 2 : 3);
        Assert.Equal(savedAt, root.GetProperty("at").GetDateTimeOffset());
        var data = root.GetProperty("data");
        Assert.Equal(5, data.GetProperty("cursor").GetInt64());
        Assert.Equal("ok", data.GetProperty("items")[0].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_early_request_retried_after_a_later_read_verifies_its_higher_cursor(bool refreshUnavailable)
    {
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var older = Run(async (_, token) =>
        {
            switch (++calls)
            {
                case 1:
                    initial.SetResult();
                    return Response("{}", HttpStatusCode.ServiceUnavailable);
                case 2:
                    await release.Task.WaitAsync(token);
                    return Page(6, null, [0, 1], [0, 1, 2]);
                case 3:
                    return refreshUnavailable
                        ? Response("{}", HttpStatusCode.TooManyRequests)
                        : Page(6, null, [0, 1], [0, 1, 2]);
                default:
                    throw new InvalidOperationException("Лишний запрос каталога");
            }
        }, "catalog", "--json");

        try
        {
            await initial.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(CliApp.Ok, (await Run(Live, "catalog")).Code);
        }
        finally
        {
            release.SetResult();
            await older;
        }
        var live = await older;
        Assert.Equal(3, calls);
        Assert.Equal(CliApp.Ok, live.Code);
        using var liveJson = JsonDocument.Parse(live.Out);
        Assert.Equal(6, liveJson.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());
        if (refreshUnavailable) Assert.Contains("кеш каталога не обновлён", live.Err);

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, cached.Code);
        using var json = JsonDocument.Parse(cached.Out);
        Assert.Equal(refreshUnavailable ? 5 : 6, json.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task A_second_overlap_preserves_the_confirmed_snapshot_without_another_refresh()
    {
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var reader = Run(async (_, token) =>
        {
            switch (++calls)
            {
                case 1:
                    initial.SetResult();
                    await releaseInitial.Task.WaitAsync(token);
                    return Page(6, null, [0, 1], [0, 1, 2]);
                case 2:
                    refreshing.SetResult();
                    await releaseRefresh.Task.WaitAsync(token);
                    return Page(8, null, [0, 1], [0, 1, 2]);
                default:
                    throw new InvalidOperationException("Лишний запрос каталога");
            }
        }, "catalog", "--json");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await initial.Task.WaitAsync(deadline.Token);
            Assert.Equal(CliApp.Ok, (await Run(Live, "catalog")).Code);
            releaseInitial.SetResult();
            await refreshing.Task.WaitAsync(deadline.Token);
            Assert.Equal(CliApp.Ok, (await Run(_ => Page(7, null, [0, 1], [0, 1, 2]), "catalog")).Code);
        }
        finally
        {
            releaseInitial.TrySetResult();
            releaseRefresh.TrySetResult();
            await reader;
        }

        var live = await reader;
        Assert.Equal(2, calls);
        Assert.Equal(CliApp.Ok, live.Code);
        Assert.Contains("кеш каталога не обновлён", live.Err);
        using var liveJson = JsonDocument.Parse(live.Out);
        Assert.Equal(8, liveJson.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, cached.Code);
        using var json = JsonDocument.Parse(cached.Out);
        Assert.Equal(7, json.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task Sequential_read_can_replace_a_legacy_snapshot_after_the_database_is_restored()
    {
        var legacy = JsonSerializer.Deserialize<CatalogResponse>(Catalog, ApiClient.Json);
        Assert.NotNull(legacy);
        var path = ResponseCache.PathFor(directory, new Uri("http://127.0.0.1/rynda/api/"), "cli-cache");
        Assert.True(new ResponseCache(path).Put("catalog:full", legacy, Downloaded));

        var before = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, before.Code);
        using var original = JsonDocument.Parse(before.Out);
        Assert.Equal(5, original.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());

        clock.Now = Downloaded.AddMinutes(1);
        var restored = Catalog.Replace("\"cursor\": 5", "\"cursor\": 4", StringComparison.Ordinal);
        Assert.Equal(CliApp.Ok, (await Run(_ => Response(restored), "catalog")).Code);

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, cached.Code);
        using var json = JsonDocument.Parse(cached.Out);
        Assert.Equal(4, json.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task Later_request_updates_the_offline_snapshot_when_the_device_clock_moves_backward()
    {
        Assert.Equal(CliApp.Ok, (await Run(Live, "catalog")).Code);
        clock.Now = Downloaded.AddHours(-1);
        Assert.Equal(CliApp.Ok, (await Run(_ => Page(6, null, [0, 1], [0, 1, 2]), "catalog")).Code);

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, cached.Code);
        using var json = JsonDocument.Parse(cached.Out);
        Assert.Equal(6, json.RootElement.GetProperty("data").GetProperty("cursor").GetInt64());
        Assert.Equal(clock.Now, json.RootElement.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public async Task Unavailable_cache_does_not_prevent_a_live_catalog_read()
    {
        var path = ResponseCache.PathFor(directory, new Uri("http://127.0.0.1/rynda/api/"), "cli-cache");
        Directory.CreateDirectory(path);

        var result = await Run(Live, "catalog");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Contains("Forgejo", result.Out);
        Assert.Contains("кеш не", result.Err);
    }

    [Fact]
    public async Task Pages_are_joined_in_order_and_saved_as_one_offline_snapshot()
    {
        var requests = new List<string>();
        var result = await Run(request =>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            return requests.Count == 1 ? Page(6, 2, [0, 1], [0, 1]) : Page(6, null, [], [2]);
        }, "catalog", "--json");
        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Equal(["/rynda/api/catalog/page?status=true", "/rynda/api/catalog/page?status=true&offset=2&cursor=6"], requests);

        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        Assert.Equal(CliApp.Stale, cached.Code);
        using var liveJson = JsonDocument.Parse(result.Out);
        using var cachedJson = JsonDocument.Parse(cached.Out);
        var data = cachedJson.RootElement.GetProperty("data");
        Assert.Equal(liveJson.RootElement.GetProperty("data").GetRawText(), data.GetRawText());
        Assert.Equal(6, data.GetProperty("cursor").GetInt64());
        Assert.Equal(["Провайдеры", "Разработка"], data.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("title").GetString()));
        Assert.Equal(["Облако\u001b[2J", "Forgejo", "Закладки"], data.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_cursor_restarts_once_without_saving_partial_snapshots(bool changeAgain)
    {
        Assert.Equal(CliApp.Ok, (await Run(Live, "catalog")).Code);
        clock.Now = Downloaded.AddMinutes(1);
        var requests = 0;
        var result = await Run(_ => ++requests switch
        {
            1 => Page(6, 1, [0], [0]),
            2 => Response("""{"code":"catalog_changed"}""", HttpStatusCode.Conflict),
            3 => Page(7, 1, [1], [1]),
            4 when changeAgain => Response("""{"code":"catalog_changed"}""", HttpStatusCode.Conflict),
            4 => Page(7, null, [], [2]),
            _ => throw new InvalidOperationException("Запрошено больше четырёх страниц"),
        }, "catalog", "--json");
        Assert.Equal(4, requests);
        Assert.Equal(changeAgain ? CliApp.Stale : CliApp.Ok, result.Code);
        var cached = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");
        using var json = JsonDocument.Parse(cached.Out);
        var data = json.RootElement.GetProperty("data");
        Assert.Equal(changeAgain ? 5 : 7, data.GetProperty("cursor").GetInt64());
        Assert.Equal(changeAgain ? 3 : 2, data.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Rejected_authentication_does_not_expose_cached_links()
    {
        Assert.Equal(CliApp.Ok, (await Run(Live, "catalog")).Code);

        var result = await Run(_ => Response("""{"code":"token_invalid"}""", HttpStatusCode.Unauthorized), "catalog", "--json");

        Assert.Equal(CliApp.SignIn, result.Code);
        Assert.Empty(result.Out);
        Assert.Contains("rynda login", result.Err);
    }

    [Fact]
    public async Task Offline_without_snapshot_reports_missing_data()
    {
        var result = await Run(_ => Response("{}", HttpStatusCode.TooManyRequests), "catalog", "--json");

        Assert.Equal(CliApp.Offline, result.Code);
        Assert.Empty(result.Out);
        Assert.Contains("сохранённых данных нет", result.Err);
    }

    [Fact]
    public async Task Unknown_section_lists_available_codes_while_an_empty_search_succeeds()
    {
        var unknown = await Run(Live, "catalog", "missing");
        Assert.Equal(CliApp.Failed, unknown.Code);
        Assert.Empty(unknown.Out);
        Assert.Contains("providers", unknown.Err);

        var empty = await Run(Live, "catalog", "providers", "missing");
        Assert.Equal(CliApp.Ok, empty.Code);
        Assert.Contains("Совпадений нет.", empty.Out);
    }

    static HttpResponseMessage Live(HttpRequestMessage request)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/rynda/api/catalog/page?status=true", request.RequestUri!.PathAndQuery);
        return Response(Catalog);
    }

    static HttpResponseMessage Page(long cursor, int? nextOffset, int[] groups, int[] items)
    {
        using var json = JsonDocument.Parse(Catalog);
        var all = json.RootElement;
        return Response(JsonSerializer.Serialize(new
        {
            cursor, nextOffset,
            groups = groups.Select(i => all.GetProperty("groups")[i]),
            items = items.Select(i => all.GetProperty("items")[i]),
        }));
    }

    static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    Task<(int Code, string Out, string Err)> Run(Func<HttpRequestMessage, HttpResponseMessage> answer, params string[] args) =>
        Run((request, _) => Task.FromResult(answer(request)), args);

    async Task<(int Code, string Out, string Err)> Run(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var env = new CliEnvironment { DataDirectory = directory, Handler = new Handler(answer), Zone = TimeZoneInfo.Utc, Time = clock };
        var code = await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", .. args], output, error, env);
        return (code, output.ToString(), error.ToString());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Downloaded;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }
}
