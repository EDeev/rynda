using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

public sealed class SummaryCliTests : IDisposable
{
    const string At = "2026-11-27T11:00:00Z";
    static readonly DateTimeOffset Now = new(2026, 11, 27, 11, 30, 0, TimeSpan.Zero);
    readonly string directory = Directory.CreateTempSubdirectory("rynda-cli-summary-").FullName;
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    public SummaryCliTests() => new SettingsStore(directory).Save(new AppSettings { ApiBase = "https://rynda.test/rynda/api/" });

    [Fact]
    public async Task No_arguments_show_the_four_line_summary_with_local_time_and_problems()
    {
        var result = await Run((request, _) => Sample(request, Now.AddSeconds(18)));

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Equal(new[]
        {
            "Сводка Rynda · 11:30",
            "Серверы       5 из 6 в сети · dorm: нет связи",
            "Сервисы       1 не отвечает · Forgejo",
            "Сертификаты   1 истекает за 14 дней · example.org (9 дн.)",
            "Алерты        1 активен · 2 ожидают · 0 заглушены",
        }, result.Out.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData("2026-11-27T11:29:59Z", "данные от 27 ноября 11:29")]
    [InlineData("2026-11-26T11:30:00Z", "данные от 26 ноября 11:30")]
    [InlineData("2026-11-27T14:30:59+03:00", null)]
    public async Task Summary_marks_live_sections_from_a_different_minute(string collectedAt, string? notice)
    {
        var result = await Run((request, _) => Sample(request, Segment(request) == "servers" ? DateTimeOffset.Parse(collectedAt) : Now));

        Assert.Equal(CliApp.Ok, result.Code);
        var serverRow = Assert.Single(result.Out.Split(Environment.NewLine), line => line.StartsWith("Серверы", StringComparison.Ordinal));
        if (notice is null) Assert.DoesNotContain("данные от", result.Out);
        else Assert.Contains(notice, serverRow);
    }

    [Theory]
    [InlineData("cpu", CliApp.Stale, "dorm: нет данных (CPU)")]
    [InlineData("ram", CliApp.Stale, "dorm: нет данных (память)")]
    [InlineData("disk", CliApp.Stale, "dorm: нет данных (диск)")]
    [InlineData("temperature", CliApp.Stale, "dorm: нет данных (температура)")]
    [InlineData("over_limit", CliApp.Ok, null)]
    [InlineData("offline", CliApp.Ok, "dorm: нет связи")]
    public async Task Summary_distinguishes_missing_required_metrics_from_an_offline_server_or_high_utilization(string state,
        int exitCode, string? notice)
    {
        var complete = new ServerStatus("dorm", "dorm", true, 25, 25, 50, null, null, 42, null, HasTempSensor: true);
        var server = state switch
        {
            "cpu" => complete with { Cpu = null },
            "ram" => complete with { Ram = null },
            "disk" => complete with { Disk = null },
            "temperature" => complete with { TempC = null },
            "over_limit" => complete with { Ram = 99, Disk = 99, Swap = 99, TempC = 99 },
            "offline" => complete with { Online = false, Cpu = null, Ram = null, Disk = null, TempC = null },
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
        Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct) => Segment(request) == "servers"
            ? Task.FromResult(Response(JsonSerializer.Serialize(new ServersResponse(Now, [server]), ApiClient.Json)))
            : Live(request, ct);

        var human = await Run(Answer);
        Assert.Equal(exitCode, human.Code);
        if (notice is null) Assert.DoesNotContain("нет данных", human.Out);
        else Assert.Contains(notice, human.Out);

        var machine = await Run(Answer, "--json");
        Assert.Equal(exitCode, machine.Code);
        Assert.Equal(exitCode == CliApp.Ok ? "live" : "partial", Status(machine.Out.TrimEnd()));
    }

    [Fact]
    public async Task Json_without_a_subcommand_dispatches_the_summary_and_respects_the_api_option()
    {
        var seen = new ConcurrentBag<string>();
        var result = await Run((request, ct) =>
        {
            Assert.Equal("summary.test", request.RequestUri!.Host);
            seen.Add(request.RequestUri.AbsolutePath);
            return Live(request, ct);
        }, "--api", "https://summary.test/scope/", "--json");

        Assert.Equal(CliApp.Ok, result.Code);
        Assert.Equal(new[] { "/scope/alerts", "/scope/certs", "/scope/servers", "/scope/services" }, seen.Order());
        using var json = JsonDocument.Parse(Assert.Single(result.Out.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal("live", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(Now, json.RootElement.GetProperty("at").GetDateTimeOffset());
        var servers = json.RootElement.GetProperty("servers");
        Assert.Equal("live", servers.GetProperty("origin").GetString());
        Assert.Equal(DateTimeOffset.Parse(At), servers.GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Array, servers.GetProperty("data").GetProperty("servers").ValueKind);
    }

    [Fact]
    public async Task Summary_identifies_cached_live_and_unavailable_sections_in_the_same_frame()
    {
        var first = await Run((request, ct) => Segment(request) == "servers" ? Live(request, ct) : TimedOut(), "--json");
        Assert.Equal(CliApp.Stale, first.Code);

        var result = await Run((request, ct) => Segment(request) is "servers" or "certs" ? TimedOut() : Live(request, ct), "--json");

        Assert.Equal(CliApp.Stale, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        var root = json.RootElement;
        Assert.Equal("partial", root.GetProperty("status").GetString());
        Assert.Equal("cache", root.GetProperty("servers").GetProperty("origin").GetString());
        Assert.NotNull(root.GetProperty("servers").GetProperty("offlineReason").GetString());
        Assert.Equal("live", root.GetProperty("services").GetProperty("origin").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("certificates").GetProperty("data").ValueKind);
        Assert.NotNull(root.GetProperty("certificates").GetProperty("offlineReason").GetString());

        var human = await Run((request, ct) => Segment(request) is "servers" or "certs" ? TimedOut() : Live(request, ct));
        Assert.Contains("из кеша, 27 ноября 11:00", human.Out);
        Assert.Contains("нет данных · API не ответил вовремя", human.Out);
    }

    [Fact]
    public async Task Summary_offline_without_a_cache_emits_an_explicit_unavailable_frame()
    {
        var result = await Run((_, _) => TimedOut(), "--json");

        Assert.Equal(CliApp.Offline, result.Code);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal("unavailable", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("alerts").GetProperty("at").ValueKind);
        Assert.NotNull(json.RootElement.GetProperty("alerts").GetProperty("offlineReason").GetString());
    }

    [Theory]
    [InlineData("servers", """{"at":"2026-11-27T11:00:00Z","servers":[],"hidden":0}""", CliApp.Stale, "мониторинг не прислал серверы")]
    [InlineData("servers", """{"at":"2026-11-27T11:00:00Z","servers":[],"hidden":6}""", CliApp.Ok, "все серверы скрыты")]
    [InlineData("servers", """{"at":"2026-11-27T11:00:00Z","servers":[{"id":"dorm","title":"dorm","online":false,"noData":true,"cpu":null,"ram":null,"disk":null,"swap":null,"load1":null,"tempC":null,"bootTime":null}]}""", CliApp.Stale, "dorm: нет данных мониторинга")]
    [InlineData("services", """{"at":"2026-11-27T11:00:00Z","services":[],"sites":[]}""", CliApp.Stale, "мониторинг не прислал сервисы и сайты")]
    [InlineData("services", """{"at":"2026-11-27T11:00:00Z","services":[{"id":"forgejo","title":"Forgejo","job":"http","server":null,"up":null}],"sites":[]}""", CliApp.Stale, "нет данных проверки для 1 · Forgejo")]
    [InlineData("certs", "[]", CliApp.Stale, "мониторинг не прислал сертификаты")]
    public async Task Live_sections_distinguish_missing_monitoring_from_intentionally_hidden_servers(string route, string payload,
        int exitCode, string message)
    {
        Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct) =>
            Segment(request) == route ? Task.FromResult(Response(payload)) : Live(request, ct);

        var human = await Run(Answer);
        Assert.Equal(exitCode, human.Code);
        Assert.Contains(message, human.Out);

        var machine = await Run(Answer, "--json");
        Assert.Equal(exitCode, machine.Code);
        Assert.Equal(exitCode == CliApp.Ok ? "live" : "partial", Status(machine.Out.TrimEnd()));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("--version")]
    [InlineData("--no-such-option")]
    [InlineData("unknown-command")]
    [InlineData("watch --interval 0")]
    [InlineData("watch --interval 4294968")]
    public async Task Help_version_and_invalid_arguments_do_not_fetch_a_summary(string args)
    {
        var called = false;
        var result = await Run((_, _) =>
        {
            called = true;
            return TimedOut();
        }, args.Split(' '));

        Assert.False(called);
        Assert.Equal(args is "--help" or "--version" ? CliApp.Ok : CliApp.Failed, result.Code);
    }

    [Theory]
    [InlineData(401, "token_invalid")]
    [InlineData(403, "password_change_required")]
    public async Task Authorization_errors_end_default_and_watch_without_a_frame(int status, string problemCode)
    {
        Task<HttpResponseMessage> Answer(HttpRequestMessage request, CancellationToken ct) =>
            Segment(request) == "alerts"
                ? Task.FromResult(Response($$"""{"code":"{{problemCode}}"}""", (HttpStatusCode)status))
                : Live(request, ct);

        Assert.Equal(CliApp.Ok, (await Run(Live, "--json")).Code);  // auth must not fall back to a previously saved frame
        foreach (var args in new[] { new[] { "--json" }, new[] { "watch", "--json" } })
        {
            var result = await Run(Answer, args).WaitAsync(Deadline, TestContext.Current.CancellationToken);
            Assert.Equal(CliApp.SignIn, result.Code);
            Assert.Empty(result.Out);
            Assert.Contains(status == 401 ? "rynda login" : "rynda password", result.Err);
        }
    }

    [Fact]
    public async Task Watch_prints_a_frame_immediately_then_delays_for_fifteen_seconds_and_can_be_interrupted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var output = new FrameWriter();
        using var error = new StringWriter();
        var clock = new WatchClock();
        var task = CliApp.RunAsync(["watch", "--json"], output, error, CreateEnvironment(Live, stop.Token, clock));
        try
        {
            Assert.Equal("live", Status(await output.Frames.Reader.ReadAsync(ct).AsTask().WaitAsync(Deadline, ct)));
            Assert.Equal(TimeSpan.FromSeconds(15), await clock.Interval.Task.WaitAsync(Deadline, ct));
        }
        finally { await stop.CancelAsync(); }

        Assert.Equal(CliApp.Interrupted, await task.WaitAsync(Deadline, ct));
        Assert.False(output.Frames.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Json_watch_keeps_running_after_an_unavailable_frame_and_emits_one_json_line_per_update()
    {
        var recovered = 0;
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var output = new FrameWriter();
        using var error = new StringWriter();
        var task = CliApp.RunAsync(["--json", "watch", "--interval", "1"], output, error,
            CreateEnvironment((r, requestCt) => Volatile.Read(ref recovered) == 0 ? TimedOut() : Live(r, requestCt), stop.Token));
        try
        {
            Assert.Equal("unavailable", Status(await output.Frames.Reader.ReadAsync(ct).AsTask().WaitAsync(Deadline, ct)));
            Volatile.Write(ref recovered, 1);
            Assert.Equal("live", Status(await output.Frames.Reader.ReadAsync(ct).AsTask().WaitAsync(Deadline, ct)));
        }
        finally { await stop.CancelAsync(); }

        Assert.Equal(CliApp.Interrupted, await task.WaitAsync(Deadline, ct));
        Assert.DoesNotContain('\u001b', output.ToString());
        Assert.DoesNotContain("Ctrl+C", output.ToString());
    }

    [Fact]
    public async Task Watch_cancellation_reaches_in_flight_http_and_leaves_stdout_empty()
    {
        var testCt = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(testCt);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> Waiting(HttpRequestMessage request, CancellationToken ct)
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
                throw;
            }
            return await Live(request, ct);
        }

        var task = CliApp.RunAsync(["watch", "--json"], output, error, CreateEnvironment(Waiting, stop.Token));
        try { await entered.Task.WaitAsync(Deadline, testCt); }
        finally { await stop.CancelAsync(); }

        await cancelled.Task.WaitAsync(Deadline, testCt);
        Assert.Equal(CliApp.Interrupted, await task.WaitAsync(Deadline, testCt));
        Assert.Empty(output.ToString());
    }

    static string Status(string line)
    {
        Assert.DoesNotContain('\n', line);
        using var json = JsonDocument.Parse(line);
        return json.RootElement.GetProperty("status").GetString()!;
    }

    static string Segment(HttpRequestMessage request) => request.RequestUri!.Segments[^1];

    static Task<HttpResponseMessage> Live(HttpRequestMessage request, CancellationToken ct) => Segment(request) == "alerts"
        ? Task.FromResult(Response($$"""
                {"at":"{{At}}","firing":[],"pending":[],"silenced":[],"silences":[],"ruleCount":0,"targetsUp":0,"targetsTotal":0,"targetsDown":[],"certs":[],"nodes":[],"instances":[]}
                """))
        : Sample(request, ct);

    static Task<HttpResponseMessage> Sample(HttpRequestMessage request, CancellationToken _) => Sample(request, DateTimeOffset.Parse(At));

    static Task<HttpResponseMessage> Sample(HttpRequestMessage request, DateTimeOffset at)
    {
        var firing = new AlertStatus("DiskFull", "critical", "dorm", new Dictionary<string, string>(), "", at, null);
        object data = Segment(request) switch
        {
            "servers" => new ServersResponse(at, new[] { "spb", "ams", "prg", "msk", "sgp", "dorm" }
                .Select(id => new ServerStatus(id, id, id != "dorm", 1, 1, 1, null, null, null, null)).ToArray()),
            "services" => new ServicesResponse(at, [new("forgejo", "Forgejo", "http", "dorm", false)], []),
            "certs" => new[] { new CertInfo("https://example.org/status", Now.AddDays(9.5), 9.5, true) },
            "alerts" => new AlertsResponse(at, [firing], [firing, firing], [], [], 3, 0, 0, [], [], [], []),
            _ => throw new InvalidOperationException($"Неожиданный маршрут {request.RequestUri}."),
        };
        return Task.FromResult(Response(JsonSerializer.Serialize(data, ApiClient.Json)));
    }

    static Task<HttpResponseMessage> TimedOut() => throw new TaskCanceledException("таймаут");

    static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    async Task<(int Code, string Out, string Err)> Run(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer,
        params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await CliApp.RunAsync(args, output, error, CreateEnvironment(answer, TestContext.Current.CancellationToken));
        return (code, output.ToString(), error.ToString());
    }

    CliEnvironment CreateEnvironment(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, CancellationToken cancellation,
        TimeProvider? time = null) => new()
    {
        DataDirectory = directory, Handler = new Handler(answer), Zone = TimeZoneInfo.Utc, Time = time ?? new Clock(),
        Cancellation = cancellation,
    };

    public void Dispose() => Directory.Delete(directory, recursive: true);

    class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class WatchClock : Clock
    {
        public TaskCompletionSource<TimeSpan> Interval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interval.TrySetResult(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    sealed class FrameWriter : StringWriter
    {
        public Channel<string> Frames { get; } = Channel.CreateUnbounded<string>();

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value is not null) Frames.Writer.TryWrite(value);
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }
}
