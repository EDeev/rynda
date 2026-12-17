using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Tests;

/* Новая установка и чужой Prometheus: в программе нет ничьих серверов и ссылок, имена заданий и меток она узнаёт сама */
public class EmptyInstallTests
{
    const string Perm = "постоянный-пароль-2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static string Rows(params string[] rows) =>
        $$$"""{"status":"success","data":{"resultType":"vector","result":[{{{string.Join(",", rows)}}}]}}""";
    static string Row(string labels, string value) => $$"""{"metric":{{{labels}}},"value":[1794394422,"{{value}}"]}""";
    static string Jobs(params string[] jobs) => Rows([.. jobs.Select(j => Row($"\"job\":\"{j}\"", "1"))]);

    /* Отвечает только на перечисленные запросы, на остальные - пусто */
    sealed class OtherPrometheus(Dictionary<string, string> answers) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["query"] ?? "";
            lock (Queries) Queries.Add(q);
            var body = req.RequestUri.AbsolutePath.EndsWith("query_range", StringComparison.Ordinal)
                ? """{"status":"success","data":{"resultType":"matrix","result":[{"metric":{},"values":[[1794394422,"12"]]}]}}"""
                : answers.GetValueOrDefault(q) ?? Rows();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    static async Task<(ApiFactory Api, HttpClient Http)> Start(HttpMessageHandler prom)
    {
        var api = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom), empty: true);
        await api.SetPasswordAsync(Perm, temporary: false);
        return (api, (await api.LoginAsync(Perm)).Client);
    }

    [Fact]
    public async Task New_install_has_no_servers_sites_or_links()
    {
        var (api, http) = await Start(new OtherPrometheus([]));
        await using var lease = api;
        Assert.Empty((await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Servers);
        Assert.Empty((await http.GetFromJsonAsync<ServerListResponse>("/rynda/api/settings/servers", Json, Ct))!.Servers);
        var catalog = await http.GetFromJsonAsync<JsonElement>("/rynda/api/catalog", Ct);
        Assert.Empty(catalog.GetProperty("groups").EnumerateArray());
        Assert.Empty(catalog.GetProperty("items").EnumerateArray());
        var services = await http.GetFromJsonAsync<JsonElement>("/rynda/api/services", Ct);
        Assert.Empty(services.GetProperty("services").EnumerateArray());
        Assert.Empty(services.GetProperty("sites").EnumerateArray());
    }

    /* Обычная учебная настройка Prometheus: задание node, метки server нет, серверы различаются по instance */
    [Fact]
    public async Task Plain_prometheus_without_server_label_works()
    {
        const string up = """min by (instance) (up{job=~"node_.*|node"})""";
        var prom = new OtherPrometheus(new()
        {
            [PromLayouts.Nodes] = Jobs("node"),
            [PromLayouts.WebProbes] = Jobs("sites"),
            [PromLayouts.AllProbes] = Jobs("sites", "tcp"),
            [PromLayouts.Selfs] = Jobs("self"),
            [up] = Rows(Row("\"instance\":\"192.168.1.10:9100\"", "1"), Row("\"instance\":\"Web-1.example.org:9100\"", "0"),
                Row("\"instance\":\"192.168.1.20:9100\"", "1"), Row("\"instance\":\"192.168.1.20:19100\"", "0")),
            ["""max by (instance) (last_over_time(up{job=~"node_.*|node"}[30d]))"""] = Rows(Row("\"instance\":\"gone.example.org:9100\"", "1")),
            [PromQueries.AllUp] = Rows(Row("\"job\":\"node\",\"instance\":\"192.168.1.10:9100\"", "1"), Row("\"job\":\"sites\",\"instance\":\"https://example.org/\"", "1")),
            ["""up{job=~"node_.*|node"}"""] = Rows(Row("\"job\":\"node\",\"instance\":\"192.168.1.10:9100\"", "1")),
            ["""up{job=~"sites"}"""] = Rows(Row("\"job\":\"sites\",\"instance\":\"https://example.org/\"", "1")),
            ["""min by (instance) (probe_success{job=~"sites"})"""] = Rows(Row("\"instance\":\"https://example.org/\"", "1")),
            ["""up{job=~"tcp"}"""] = Rows(Row("\"job\":\"tcp\",\"instance\":\"192.168.1.10:5432\"", "1")),
            ["""min by (instance) (probe_success{job=~"tcp"})"""] = Rows(Row("\"instance\":\"192.168.1.10:5432\"", "1")),
        });
        var (api, http) = await Start(prom);
        await using var lease = api;

        var servers = (await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Servers;
        Assert.Equal(["192.168.1.10", "192.168.1.20", "web-1.example.org"], servers.Select(s => s.Id).Order());
        Assert.True(servers.Single(s => s.Id == "192.168.1.10").Online);
        Assert.False(servers.Single(s => s.Id == "192.168.1.20").Online);   // одна из двух целей на этом адресе упала
        Assert.All(servers, s => Assert.True(s.NeedsTitle));

        var all = await http.GetFromJsonAsync<JsonElement>("/rynda/api/services", Ct);
        Assert.Equal("example.org", Assert.Single(all.GetProperty("sites").EnumerateArray()).GetProperty("title").GetString());
        var services = all.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(2, services.Count);
        Assert.All(services, s => Assert.Equal("192.168.1.10", s.GetProperty("server").GetString()));

        using var series = await http.GetAsync("/rynda/api/servers/192.168.1.10/series?metric=cpu&range=24h", Ct);
        Assert.Equal(HttpStatusCode.OK, series.StatusCode);
        Assert.Contains(prom.Queries, q => q.Contains("instance=\"192.168.1.10:9100\"", StringComparison.Ordinal));

        /* Сервера больше нет среди целей, а запись и история о нём остались: график есть */
        await using (var conn = new Npgsql.NpgsqlConnection(api.Connection))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = new Npgsql.NpgsqlCommand("INSERT INTO servers (name, title, sort, hidden, needs_title) VALUES ('gone.example.org', 'Бывший', 9, false, false)", conn);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        api.Services.GetRequiredService<MetricsService>().Invalidate();
        var gone = await http.GetFromJsonAsync<JsonElement>("/rynda/api/servers/gone.example.org/series?metric=cpu&range=24h", Ct);
        Assert.NotEmpty(gone.GetProperty("points").EnumerateArray());
        Assert.Contains(prom.Queries, q => q.Contains("instance=\"gone.example.org:9100\"", StringComparison.Ordinal));
        Assert.DoesNotContain(prom.Queries.Where(q => q != PromLayouts.NodesWithServer), q => q.Contains("server", StringComparison.Ordinal));
    }

    static async Task<PromLayout> Ask(Dictionary<string, string> answers, string? label = null)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new HttpClient(new OtherPrometheus(answers)) { BaseAddress = new Uri("http://127.0.0.1:9090/") };
        return await new PromLayouts(new AlertReadTests.ClientFactory(http), Options.Create(new PrometheusOptions { ServerLabel = label }),
            cache, NullLogger<PromLayouts>.Instance).GetAsync();
    }

    [Fact]
    public async Task Usual_names_leave_queries_as_they_are()
    {
        var layout = await Ask(new()
        {
            [PromLayouts.Nodes] = Jobs("node_a", "node_b"),
            [PromLayouts.NodesWithServer] = Jobs("node_a", "node_b"),
            [PromLayouts.WebProbes] = Jobs("blackbox_http"),
            [PromLayouts.AllProbes] = Jobs("blackbox_http", "blackbox_ssh"),
            [PromLayouts.Selfs] = Jobs("prometheus"),
        });
        Assert.Equal("server", layout.ServerLabel);
        foreach (var q in new[] { PromQueries.Up, PromQueries.SshUp, PromQueries.SiteUp, PromQueries.SiteTargets, PromQueries.PrometheusUptime })
            Assert.Equal(q, layout.Apply(q));
    }

    [Fact]
    public async Task Configured_label_wins_and_names_are_escaped()
    {
        var layout = await Ask(new() { [PromLayouts.Nodes] = Jobs("linux.hosts") }, "host");
        Assert.Equal("host", layout.ServerLabel);
        Assert.Equal("""min by (host) (up{job=~"node_.*|linux\\.hosts"})""", layout.Apply(PromQueries.Up));
        Assert.Equal("""min by (job, instance, host) (probe_success{job="blackbox_ssh"})""", layout.Apply(PromQueries.SshUp));
    }

    /* Prometheus не ответил на вопрос об именах: прежние служат дальше, а без них это ошибка, а не чужая раскладка молча */
    [Fact]
    public async Task Failed_discovery_keeps_the_known_layout_or_fails()
    {
        var answers = new Dictionary<string, string> { [PromLayouts.Nodes] = Jobs("linux"), [PromLayouts.WebProbes] = Jobs("sites"), [PromLayouts.AllProbes] = Jobs("sites", "tcp") };
        var down = true;
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new HttpClient(new Switch(new OtherPrometheus(answers), () => down)) { BaseAddress = new Uri("http://127.0.0.1:9090/") };
        var layouts = new PromLayouts(new AlertReadTests.ClientFactory(http), Options.Create(new PrometheusOptions()), cache, NullLogger<PromLayouts>.Instance);

        await Assert.ThrowsAsync<PrometheusUnavailableException>(layouts.GetAsync);
        down = false;
        var known = await layouts.GetAsync();
        Assert.Equal(["linux"], known.NodeJobs);

        down = true;
        cache.Remove(nameof(PromLayouts));
        Assert.Same(known, await layouts.GetAsync());

        /* Одно задание из двух давно молчит - из раскладки оно не выпадает, иначе его up=0 никто не увидел бы */
        down = false;
        answers[PromLayouts.Nodes] = Jobs("linux2");
        cache.Remove(nameof(PromLayouts));
        Assert.Equal(["linux", "linux2"], (await layouts.GetAsync()).NodeJobs);

        /* Все цели пропали давно - имена их заданий прежние */
        down = false;
        answers.Clear();
        cache.Remove(nameof(PromLayouts));
        var after = await layouts.GetAsync();
        Assert.Equal(("instance", "linux", "sites", "tcp"), (after.ServerLabel, after.NodeJobs[0], after.WebJobs[0], after.PortJobs[0]));
    }

    sealed class Switch(HttpMessageHandler inner, Func<bool> down) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            down() ? throw new HttpRequestException("Connection refused") : base.SendAsync(r, ct);
    }

    static PromSample Target(string job, string instance, string? server) => new(
        server is null ? new Dictionary<string, string> { ["job"] = job, ["instance"] = instance }
            : new Dictionary<string, string> { ["job"] = job, ["instance"] = instance, ["server"] = server }, 1);

    /* Заглушка "весь сервер" и код сервера в алерте - при любой метке, которой различаются серверы */
    [Fact]
    public void Server_of_an_alert_is_found_by_any_label()
    {
        static string Show(AlertTargets t, string node) => string.Join(" | ", t.LabelsOf(node).Select(l => string.Join(',', l.Select(p => $"{p.Key}={p.Value}"))));
        static Dictionary<string, string> Labels(params (string, string)[] pairs) => pairs.ToDictionary(p => p.Item1, p => p.Item2);

        var byAddress = new PromLayout("instance", ["node"], ["sites"], ["tcp"], "prometheus");
        var targets = new AlertTargets(byAddress.Name([Target("node", "192.168.1.10:9100", null), Target("postgres", "192.168.1.10:9187", null),
            Target("node", "Web-1.example.org:9100", null), Target("sites", "https://web-1.example.org/", null)]), byAddress);
        Assert.Equal(["192.168.1.10", "web-1.example.org"], targets.Nodes);
        Assert.Equal("instance=192.168.1.10:9100 | instance=192.168.1.10:9187", Show(targets, "192.168.1.10"));
        Assert.Contains("instance=Web-1.example.org:9100", Show(targets, "web-1.example.org"));
        Assert.Equal("192.168.1.10", targets.ServerOf(Labels(("instance", "192.168.1.10:9187"), ("job", "postgres"))));
        Assert.Null(targets.ServerOf(Labels(("instance", "https://web-1.example.org/"), ("job", "sites"))));
        Assert.Null(targets.ServerOf(Labels(("instance", "10.9.9.9:1"), ("job", "redis"))));

        var byHost = new PromLayout("host", ["node"], ["sites"], ["tcp"], "prometheus");
        PromSample Host(string job, string instance, string host) => new(Labels(("job", job), ("instance", instance), ("host", host)), 1);
        targets = new AlertTargets(byHost.Name([Host("node", "10.0.0.1:9100", "Home 1"), Target("tcp", "10.0.0.1:22", null)]), byHost);
        Assert.Equal("host=Home 1 | instance=10.0.0.1:22,host=", Show(targets, "home-1"));
        Assert.Equal("home-1", targets.ServerOf(Labels(("host", "Home 1"), ("name", "nginx"))));
        Assert.Equal("home-1 · nginx", targets.Display(Labels(("host", "Home 1"), ("name", "nginx"))));
    }

    [Fact]
    public void Alert_finds_its_service_by_rule_note_then_by_target()
    {
        PromSample[] targets = [Target("panel", "a:1", "web"), Target("worker", "b:1", "web"), Target("worker", "b:2", "web"),
            Target("blackbox_http", "https://example.org/shop/", null), Target("node_web", "a:9100", "web")];
        var rules = new Dictionary<string, string>
        {
            ["PanelSlow"] = "panel", ["ShopBroken"] = "example.org/shop", ["Two"] = "worker", ["Backup"] = "Ночная копия",
        };
        var items = new AlertItems(targets, PromLayout.Default, new AlertTargets(targets), rules, new HashSet<(string, string)> { ("panel", "web") });
        string? Find(params (string, string)[] labels) => items.Find(labels.ToDictionary(x => x.Item1, x => x.Item2));

        Assert.Equal(TargetIds.Service("panel", "web", "a:1"), Find(("alertname", "PanelSlow")));
        Assert.Equal(TargetIds.Site("https://example.org/shop/"), Find(("alertname", "ShopBroken")));
        Assert.Equal("other:worker", Find(("alertname", "Two")));          // их два - какой из них, правило не сказало
        Assert.Equal("other:Ночная копия", Find(("alertname", "Backup")));
        Assert.Equal(TargetIds.Service("worker", "web", "b:2"), Find(("alertname", "TargetDown"), ("job", "worker"), ("instance", "b:2")));
        Assert.Equal(TargetIds.Service("panel", "web", "a:1"), Find(("alertname", "TargetDown"), ("job", "panel"), ("instance", "old:1"), ("server", "web")));
        Assert.Null(Find(("alertname", "TargetDown"), ("job", "worker"), ("instance", "old:1"), ("server", "web")));   // их там два
        Assert.Null(Find(("alertname", "UnitFailed"), ("job", "node_web"), ("instance", "a:9100"), ("name", "nginx.service")));
        Assert.Null(Find(("alertname", "TargetDown"), ("job", "gone"), ("instance", "x:1")));
    }

    [Fact]
    public void Same_address_on_two_servers_and_removed_instances_are_not_mixed_up()
    {
        PromSample[] targets = [Target("postgres", "localhost:9187", "a"), Target("postgres", "localhost:9187", "b"), Target("worker", "h:8002", "a")];
        var items = new AlertItems(targets, PromLayout.Default, new AlertTargets(targets), new Dictionary<string, string>());
        string? Find(string job, string instance, string server) =>
            items.Find(new Dictionary<string, string> { ["alertname"] = "TargetDown", ["job"] = job, ["instance"] = instance, ["server"] = server });

        Assert.Equal(TargetIds.Service("postgres", "b", "localhost:9187"), Find("postgres", "localhost:9187", "b"));
        Assert.Null(Find("postgres", "localhost:9187", "c"));
        Assert.Equal(TargetIds.Service("worker", "a", "h:8002"), Find("worker", "h:8002", ""));
        Assert.Null(Find("worker", "h:8002", "b"));   // такой же адрес был на другом сервере, его уже нет
        Assert.Null(Find("worker", "h:8001", "a"));   // экземпляров бывало больше одного: это сбой удалённого
    }

    [Fact]
    public void Own_service_names_win_over_known_ones()
    {
        var names = new NamesOptions { Services = new() { ["post"] = "Почта", ["postgres_main"] = "Главная база" } };
        Assert.Equal("Главная база", names.Service("postgres_main"));
        Assert.Equal("Почта", names.Service("postfix"));
        Assert.Equal("Redis", new NamesOptions().Service("redis_cache"));
        Assert.Equal("my_app", new NamesOptions().Service("my_app"));
    }
}
