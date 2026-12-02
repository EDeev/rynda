using System.Net;
using System.Text;
using System.Text.Json;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class IncidentsCliTests : IDisposable
{
    internal const string List = """
        {
          "at":"2026-11-27T12:00:00Z", "since":"2026-11-20T12:00:00Z", "until":"2026-11-27T12:00:00Z",
          "incidents":[{"id":42,"title":"Проверка узла","server":"dorm","service":null,"startedAt":"2026-11-27T10:00:00Z","resolvedAt":null,"state":"unknown","durationSeconds":null,"repeats":1}],
          "coverage":{"monitoringSince":"2026-11-26T12:00:00Z","lastObservedAt":"2026-11-27T11:55:00Z","gaps":[{"from":"2026-11-27T11:55:00Z","to":"2026-11-27T12:00:00Z","reason":"alert_poll_interrupted"}]}
        }
        """;

    internal const string Detail = """
        {
          "at":"2026-11-27T12:20:00Z",
          "incident":{"id":42,"title":"Проверка узла","server":"dorm","service":null,"startedAt":"2026-11-27T10:00:00Z","resolvedAt":null,"state":"unknown","durationSeconds":null,"repeats":1},
          "timeline":[{"id":108,"status":"firing","rule":"NodeDown","severity":"critical","summary":"Узел не отвечает","at":"2026-11-27T10:00:00Z","receivedAt":"2026-11-27T10:00:45Z"}],
          "coverage":{"monitoringSince":"2026-11-26T12:00:00Z","lastObservedAt":"2026-11-27T11:55:00Z","gaps":[{"from":"2026-11-27T11:55:00Z","to":"2026-11-27T12:20:00Z","reason":"alert_poll_interrupted"}]}
        }
        """;

    readonly string directory = Directory.CreateTempSubdirectory("rynda-incidents-").FullName;
    readonly Clock clock = new();

    [Fact]
    public async Task List_uses_utc_ranges_and_encoded_filters_with_global_options()
    {
        var result = await Run((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/rynda/api/incidents", request.RequestUri!.AbsolutePath);
            Assert.Equal("?since=2026-11-20T00%3A00%3A00.0000000Z&until=2026-11-27T11%3A30%3A00.0000000Z&server=dorm&service=a%2Bb%20%26%20c&open=true", request.RequestUri.Query);
            return Task.FromResult(Response(List));
        }, "incidents", "--since", "2026-11-20", "--until", "2026-11-27T14:30:00+03:00",
            "--server", "dorm", "--service", "a+b & c", "--open", "--json");

        Assert.Equal(CliApp.Ok, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        var root = json.RootElement;
        Assert.Equal("live", root.GetProperty("origin").GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero), root.GetProperty("at").GetDateTimeOffset());
        var data = root.GetProperty("data");
        Assert.Equal("alert_poll_interrupted", data.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("incidents")[0].GetProperty("durationSeconds").ValueKind);
    }

    [Theory]
    [InlineData("--since")]
    [InlineData("--since", "yesterday")]
    [InlineData("--since", "2026-11-20T10:30:00")]
    [InlineData("--since", "2026-11-27", "--until", "2026-11-27")]
    [InlineData("--since", "2026-11-28", "--until", "2026-11-27")]
    [InlineData("--since", "2026-01-20", "--until", "2026-11-27")]
    [InlineData("--server")]
    [InlineData("--service", " ")]
    [InlineData("show")]
    [InlineData("show", "0")]
    [InlineData("show", "unknown")]
    public async Task Malformed_filters_and_nonpositive_ids_fail_without_request(params string[] args)
    {
        var requests = 0;
        var result = await Run((_, _) => { requests++; return Task.FromResult(Response(List)); }, ["incidents", .. args]);

        Assert.Equal(CliApp.Failed, result.Code);
        Assert.NotEmpty(result.Err);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task Default_cache_survives_clock_change_without_leaking_to_another_filter()
    {
        Assert.Equal(CliApp.Ok, (await Run(LiveList, "incidents", "--json")).Code);
        clock.Now = clock.Now.AddHours(4);

        var saved = await Run(Down, "incidents", "--json");
        Assert.Equal(CliApp.Stale, saved.Code);
        using var json = JsonDocument.Parse(saved.Out);
        Assert.Equal("cache", json.RootElement.GetProperty("origin").GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero), json.RootElement.GetProperty("at").GetDateTimeOffset());

        var different = await Run(Down, "incidents", "--open", "--json");
        Assert.Equal(CliApp.Offline, different.Code);
        Assert.Empty(different.Out);
    }

    [Fact]
    public async Task Show_uses_the_requested_id_and_does_not_hide_authentication_or_not_found_with_cache()
    {
        var result = await Run((request, _) =>
        {
            Assert.Equal("/rynda/api/incidents/42", request.RequestUri!.PathAndQuery);
            return Task.FromResult(Response(Detail));
        }, "incidents", "show", "42", "--json");
        Assert.Equal(CliApp.Ok, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal(108, json.RootElement.GetProperty("data").GetProperty("timeline")[0].GetProperty("id").GetInt64());
        Assert.Equal(CliApp.Stale, (await Run(Down, "incidents", "show", "42", "--json")).Code);
        Assert.Equal(CliApp.Offline, (await Run(Down, "incidents", "show", "43", "--json")).Code);

        var denied = await Run((_, _) => Task.FromResult(Response("""{"code":"token_invalid"}""", HttpStatusCode.Unauthorized)),
            "incidents", "show", "42", "--json");
        Assert.Equal(CliApp.SignIn, denied.Code);
        Assert.Empty(denied.Out);
        var missing = await Run((_, _) => Task.FromResult(Response("""{"code":"incident_not_found","detail":"Инцидент не найден"}""", HttpStatusCode.NotFound)),
            "incidents", "show", "42", "--json");
        Assert.Equal(CliApp.Failed, missing.Code);
        Assert.Empty(missing.Out);
        Assert.Contains("Инцидент не найден", missing.Err);
    }

    [Fact]
    public async Task Cancellation_is_not_converted_to_saved_output()
    {
        Assert.Equal(CliApp.Ok, (await Run(LiveList, "incidents", "--json")).Code);
        using var requested = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var result = await RunWithCancellation((_, token) =>
        {
            requested.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Response(List));
        }, ["incidents", "--json"], requested.Token);
        Assert.Equal(CliApp.Interrupted, result.Code);
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task Human_list_shows_actual_incident_dates_and_orders_gaps()
    {
        var period = new IncidentsResponse(clock.Now, At(0), clock.Now,
        [
            new(42, "Недоступен", "dorm", "Forgejo", At(10, 24), null, "open", null, 1),
            new(43, "Сайт", null, null, At(23, 55).AddDays(-1), At(0, 3), "resolved", 8 * 60, 0),
        ], new(At(8), At(11), [new(At(11), At(11, 5), "alert_poll_interrupted"), new(At(10, 31), At(10, 36), "alert_state_unknown")]));

        var result = await Run((_, _) => HumanResponse(period), "incidents");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Contains("Инциденты", result.Out);
        Assert.Contains("#42 Не работает · Forgejo / dorm · с 10:24", result.Out);
        Assert.Contains("повторов 1", result.Out);
        Assert.Contains("#43 Восстановлен · Сайт · 26 ноября 23:55–00:03 · 8 мин", result.Out);
        InOrder(result.Out, "Нет данных с 10:31 по 10:36", "Нет данных с 11:00 по 11:05");
        Assert.DoesNotContain("В норме", result.Out);
    }

    [Fact]
    public async Task Human_detail_keeps_observation_span_separate_from_downtime_and_interleaves_gaps()
    {
        var detail = new IncidentDetailResponse(clock.Now,
            new(42, "Сбой Forgejo", "dorm", "Forgejo", At(10, 24), At(10, 47), "resolved", null, 1),
        [
            Step(1, "firing", At(10, 24), "Сервис перестал отвечать\u001b[31m\u202e"),
            Step(5, "firing", At(10, 25), "Сработала связанная проверка", rule: "LinkedCheck"),
            Step(2, "resolved", At(10, 37)),
            Step(3, "firing", At(10, 41), isRepeat: true),
            Step(4, "resolved", At(10, 47)),
        ], new(At(8), At(10, 47), [new(At(10, 31), At(10, 36), "alert_poll_interrupted")]));

        var result = await Run((_, _) => HumanResponse(detail), "incidents", "show", "42");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Contains("Инцидент #42", result.Out);
        Assert.Contains("Forgejo · dorm · Восстановлен", result.Out);
        Assert.Contains("10:24–10:47 · 23 мин · повторов 1", result.Out);
        Assert.Contains("Точное время простоя неизвестно", result.Out);
        Assert.DoesNotContain('\u001b', result.Out);
        Assert.DoesNotContain('\u202e', result.Out);
        Assert.DoesNotContain("В норме", result.Out);
        InOrder(result.Out, "10:24 Сервис перестал отвечать", "10:25 Сработала связанная проверка", "10:31–10:36 Нет данных",
            "10:37 Восстановление подтверждено", "10:41 Сбой повторился", "10:47 Восстановление подтверждено");

        var cached = await Run(Down, "incidents", "show", "42");
        Assert.Equal(CliApp.Stale, cached.Code);
        Assert.Contains("сохранённые данные от 27 ноября 12:25", cached.Out);
        Assert.Contains("Точное время простоя неизвестно", cached.Out);
    }

    [Theory]
    [InlineData("resolved", false, "Восстановлен", "10:24–10:47", "Восстановление подтверждено · точное время неизвестно")]
    [InlineData("unknown", false, "Состояние неизвестно", "10:24–10:31", "Точное время простоя неизвестно")]
    [InlineData("resolved", true, "Восстановлен", "10:24–10:47", "Подтверждённый простой · 8 мин")]
    public async Task Human_detail_distinguishes_confirmation_unknown_state_and_confirmed_downtime(string state, bool exact,
        string status, string interval, string detailText)
    {
        var confirmed = state == "resolved" ? At(10, 47) : (DateTimeOffset?)null;
        var detail = new IncidentDetailResponse(clock.Now,
            new(42, "Сбой Forgejo", "dorm", "Forgejo", At(10, 24), exact ? confirmed : null, state,
                exact ? 8 * 60 : null, 0, confirmed, At(10, 31)),
            confirmed is { } at ? [Step(1, "resolved", at, timeKnown: exact)] : [Step(1, "firing", At(10, 24))],
            new(At(8), At(10, 47), []));

        var result = await Run((_, _) => HumanResponse(detail), "incidents", "show", "42");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Contains(status, result.Out);
        Assert.Contains(interval, result.Out);
        Assert.Contains(detailText, result.Out);
        if (state == "unknown") Assert.DoesNotContain("Восстановление подтверждено", result.Out);
    }

    static Task<HttpResponseMessage> LiveList(HttpRequestMessage request, CancellationToken _)
    {
        Assert.Equal("/rynda/api/incidents", request.RequestUri!.PathAndQuery);
        return Task.FromResult(Response(List));
    }

    internal static Task<HttpResponseMessage> Down(HttpRequestMessage _, CancellationToken __) =>
        Task.FromResult(Response("{}", HttpStatusCode.TooManyRequests));

    internal static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static Task<HttpResponseMessage> HumanResponse<T>(T value) => Task.FromResult(Response(JsonSerializer.Serialize(value, ApiClient.Json)));

    static DateTimeOffset At(int hour, int minute = 0) => new(2026, 11, 27, hour, minute, 0, TimeSpan.Zero);

    static IncidentTimelineEvent Step(long id, string status, DateTimeOffset at, string? text = null, bool timeKnown = true,
        bool isRepeat = false, string rule = "ServiceDown") => new(id, status, rule, "critical", text, at, at, timeKnown, isRepeat);

    static void InOrder(string output, params string[] parts)
    {
        var offset = 0;
        foreach (var part in parts)
        {
            var index = output.IndexOf(part, offset, StringComparison.Ordinal);
            Assert.True(index >= 0, $"Строка «{part}» не найдена после позиции {offset} в выводе:\n{output}");
            offset = index + part.Length;
        }
    }

    Task<(int Code, string Out, string Err)> Run(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        params string[] args) => RunWithCancellation(send, args, TestContext.Current.CancellationToken);

    async Task<(int Code, string Out, string Err)> RunWithCancellation(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        string[] args, CancellationToken cancellation)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var env = new CliEnvironment
        {
            DataDirectory = directory, Handler = new Handler(send), Zone = TimeZoneInfo.Utc, Time = clock, Cancellation = cancellation,
        };
        var code = await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", .. args], output, error, env);
        return (code, output.ToString(), error.ToString());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 27, 12, 25, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
