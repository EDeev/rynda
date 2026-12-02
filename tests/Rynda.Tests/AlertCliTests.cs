using System.Net;
using System.Text;
using System.Text.Json;
using Rynda.Cli;

namespace Rynda.Tests;

public sealed class AlertCliTests : IDisposable
{
    const string Id = "a374ccdd-f23a-4d0a-8067-990e28b665a2";
    const string Overview = """
        {"at":"2026-11-27T11:00:00Z","firing":[{"rule":"DiskFull","severity":"critical","target":"dorm","labels":{"server":"dorm"},"summary":"Мало места","since":"2026-11-27T10:00:00Z","forSeconds":300}],"pending":[],"silenced":[],"silences":[],"ruleCount":1,"targetsUp":3,"targetsTotal":3,"targetsDown":[],"certs":[],"nodes":["dorm"],"instances":["dorm:9100"]}
        """;
    const string History = """
        {"days":7,"stepSeconds":60,"from":"2026-11-20T11:00:00Z","to":"2026-11-27T11:00:00Z","missingMinutes":3,"events":[{"rule":"DiskFull","target":"dorm","severity":"critical","start":"2026-11-27T10:00:00Z","end":"2026-11-27T11:00:00Z","open":true,"hasGaps":true}]}
        """;
    const string Rules = """
        {"at":"2026-11-27T11:00:00Z","historyMissingMinutes":3,"rules":[{"name":"DiskFull","state":"firing","health":"ok","severity":"critical","description":"Мало места","threshold":"10%","forSeconds":300,"hits30Days":4}]}
        """;
    const string Silences = """
        [{"id":"a374ccdd-f23a-4d0a-8067-990e28b665a2","matchers":[{"name":"server","value":"dorm","isRegex":false,"isEqual":true}],"comment":"Профилактика","createdBy":"Rynda","startsAt":"2026-11-27T11:00:00Z","endsAt":"2026-11-27T13:00:00Z","state":"active"}]
        """;

    readonly string directory = Directory.CreateTempSubdirectory("rynda-cli-alerts-").FullName;

    [Theory]
    [InlineData("alerts", "/rynda/api/alerts", Overview, "DiskFull")]
    [InlineData("alerts overview", "/rynda/api/alerts", Overview, "Мало места")]
    [InlineData("alerts history --days 7", "/rynda/api/alerts/history?days=7", History, "DiskFull")]
    [InlineData("alerts history --days 7", "/rynda/api/alerts/history?days=7", History, "есть пропуски")]
    [InlineData("alerts rules", "/rynda/api/alerts/rules", Rules, "10%")]
    [InlineData("alerts rules", "/rynda/api/alerts/rules", Rules, "наблюдавшихся периодов за 30 дн. 4")]
    [InlineData("silence list", "/rynda/api/alerts/silences", Silences, Id)]
    public async Task Read_commands_use_expected_route_and_render_data(string command, string path, string response, string visible)
    {
        Task<HttpResponseMessage> Answer(HttpRequestMessage request)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(path, request.RequestUri!.PathAndQuery);
            return Task.FromResult(Response(response));
        }

        var args = command.Split(' ');
        var human = await Run(Answer, args);
        Assert.Equal(0, human.Code);
        Assert.Contains(visible, human.Out);

        var machine = await Run(Answer, [.. args, "--json"]);
        Assert.Equal(0, machine.Code);
        using var json = JsonDocument.Parse(machine.Out);
        Assert.Equal("live", json.RootElement.GetProperty("origin").GetString());
        Assert.Null(json.RootElement.GetProperty("offlineReason").GetString());
        Assert.True(json.RootElement.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task History_cache_matches_only_the_requested_window_and_preserves_its_timestamp()
    {
        Assert.Equal(0, (await Run(_ => Task.FromResult(Response(History)), "alerts", "history", "--days", "7")).Code);

        var saved = await Run(Down, "alerts", "history", "--days", "7", "--json");
        Assert.Equal(CliApp.Stale, saved.Code);
        using var json = JsonDocument.Parse(saved.Out);
        Assert.Equal("cache", json.RootElement.GetProperty("origin").GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 11, 0, 0, TimeSpan.Zero), json.RootElement.GetProperty("at").GetDateTimeOffset());
        Assert.NotNull(json.RootElement.GetProperty("offlineReason").GetString());

        var missing = await Run(Down, "alerts", "history", "--json");
        Assert.Equal(CliApp.Offline, missing.Code);
        Assert.Empty(missing.Out);
    }

    [Fact]
    public async Task Unauthorized_response_is_never_hidden_by_alert_cache()
    {
        Assert.Equal(0, (await Run(_ => Task.FromResult(Response(Overview)), "alerts")).Code);

        var result = await Run(_ => Task.FromResult(Response("""{"code":"token_invalid"}""", HttpStatusCode.Unauthorized)), "alerts", "--json");
        Assert.Equal(CliApp.SignIn, result.Code);
        Assert.Empty(result.Out);
    }

    [Theory]
    [InlineData("create alert --label alertname=DiskFull --label instance=dorm:9100 --hours 1.5", "POST", "/rynda/api/alerts/silences", 1.5)]
    [InlineData("extend " + Id + " --hours 2", "POST", "/rynda/api/alerts/silences/" + Id + "/extend", 2)]
    [InlineData("remove " + Id, "DELETE", "/rynda/api/alerts/silences/" + Id, 0)]
    public async Task Silence_mutations_send_the_exact_action_and_report_server_success(string command, string method, string path, double hours)
    {
        var requests = 0;
        async Task<HttpResponseMessage> Answer(HttpRequestMessage request)
        {
            requests++;
            Assert.Equal(method, request.Method.Method);
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            if (method == "DELETE") return new HttpResponseMessage(HttpStatusCode.NoContent);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(hours, payload.RootElement.GetProperty("hours").GetDouble());
            Assert.Equal("Профилактика", payload.RootElement.GetProperty("reason").GetString());
            if (!command.StartsWith("create", StringComparison.Ordinal)) return Response($$"""{"id":"{{Id}}"}""");
            Assert.Equal("alert", payload.RootElement.GetProperty("target").GetString());
            var labels = payload.RootElement.GetProperty("labels");
            Assert.Equal("DiskFull", labels.GetProperty("alertname").GetString());
            Assert.Equal("dorm:9100", labels.GetProperty("instance").GetString());
            return Response($$"""{"ids":["{{Id}}"]}""");
        }

        var args = command.Split(' ');
        var result = await Run(Answer, ["silence", .. args, .. (method == "DELETE" ? [] : new[] { "--reason", "Профилактика" }), "--json"]);
        Assert.Equal(0, result.Code);
        Assert.Equal(1, requests);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal("live", json.RootElement.GetProperty("origin").GetString());
        Assert.Contains(Id, json.RootElement.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task An_interrupted_silence_mutation_is_not_retried_and_cannot_report_cached_success()
    {
        Assert.Equal(0, (await Run(_ => Task.FromResult(Response(Silences)), "silence", "list")).Code);

        var requests = 0;
        var result = await Run(_ =>
        {
            requests++;
            throw new HttpRequestException("Соединение разорвано");
        }, "silence", "remove", Id, "--json");

        Assert.Equal(CliApp.Offline, result.Code);
        Assert.Empty(result.Out);
        Assert.Equal(1, requests);
        Assert.Contains("неизвестно", result.Err);
        Assert.Contains("rynda silence list", result.Err);
    }

    [Fact]
    public async Task Partial_silence_creation_reports_confirmed_ids_and_retains_an_uncertain_exit()
    {
        const string second = "804abc30-23e3-443a-b38f-9727aa5f3518";
        Assert.Equal(CliApp.Ok, (await Run(_ => Task.FromResult(Response(Silences)), "silence", "list")).Code);
        var requests = 0;
        var result = await Run(request =>
        {
            requests++;
            Assert.Equal(HttpMethod.Post, request.Method);
            return Task.FromResult(Response($$"""
                {"status":503,"code":"alertmanager_unavailable","detail":"Создание подтверждено частично","outcomeUnknown":true,"confirmedIds":["{{Id}}","{{second}}","invalid-id"]}
                """, HttpStatusCode.ServiceUnavailable));
        }, "silence", "create", "node:dorm", "--hours", "2", "--reason", "Профилактика", "--json");

        Assert.Equal(CliApp.Offline, result.Code);
        Assert.Empty(result.Out);
        Assert.Equal(1, requests);
        Assert.Contains(Id, result.Err);
        Assert.Contains(second, result.Err);
        Assert.DoesNotContain("invalid-id", result.Err);
        Assert.Contains("rynda silence list", result.Err);
        Assert.Equal(CliApp.Offline, (await Run(Down, "silence", "list")).Code);
    }

    static Task<HttpResponseMessage> Down(HttpRequestMessage _) =>
        throw new TaskCanceledException("таймаут");

    static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    async Task<(int Code, string Out, string Err)> Run(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var env = new CliEnvironment { DataDirectory = directory, Handler = new Handler(answer), Zone = TimeZoneInfo.Utc };
        var code = await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", .. args], output, error, env);
        return (code, output.ToString(), error.ToString());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
    }
}
