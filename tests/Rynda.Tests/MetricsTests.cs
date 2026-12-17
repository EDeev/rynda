using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Tests;

/* Prometheus для тестов: отвечает снимком настоящих ответов (Fixtures/prometheus-2026-11-11.json) на те же запросы
   PromQueries, что шлёт API; графики — синтетические точки с одним NaN; Down — «соединение отклонено» */
sealed class FakePrometheus : HttpMessageHandler
{
    static readonly Dictionary<string, string> Answers = Load();
    public bool Down { get; set; }
    /* Ответ «не того вида» вместо данных: прокси отдал {} или 403 с HTML */
    public (HttpStatusCode Status, string Body, string Type)? Weird { get; set; }
    /* Подмена отдельных ответов: запрос → пустой результат (упал экспортёр, пропал датчик) */
    public HashSet<string> Empty { get; } = [];
    /* Подмена ответа на запрос своим (новый сервер в мониторинге и т. п.) */
    public Dictionary<string, string> Override { get; } = [];
    /* Графики — пустые (у сервера нет данных за период) */
    public bool EmptyRange { get; set; }
    public List<string> Queries { get; } = [];

    /* Ответ-вектор: по ряду на сервер с заданным значением */
    public static string Vector(params (string Server, string Value)[] rows) =>
        $$$"""{"status":"success","data":{"resultType":"vector","result":[{{{string.Join(",", rows.Select(r =>
            $$"""{"metric":{"server":"{{r.Server}}"},"value":[1794394422,"{{r.Value}}"]}"""))}}}]}}""";

    /* Up как в снимке и ещё серверы */
    public static string UpWith(params string[] extra) =>
        Vector([.. new[] { "spb", "ams", "prg", "msk", "dorm" }.Concat(extra).Select(n => (n, "1"))]);

    static Dictionary<string, string> Load()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Fixtures", "prometheus-2026-11-11.json");
        var answers = JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("answers");
        return typeof(PromQueries).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && answers.TryGetProperty(f.Name, out _))
            .ToDictionary(f => (string)f.GetRawConstantValue()!, f => answers.GetProperty(f.Name).GetRawText());
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("Connection refused");
        if (Weird is { } w)
            return Task.FromResult(new HttpResponseMessage(w.Status) { Content = new StringContent(w.Body, Encoding.UTF8, w.Type) });
        var query = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
        var q = query["query"]!;
        lock (Queries) Queries.Add(q);
        /* «Видел за час» по умолчанию — то же, что сейчас (если тест не задал своё) */
        if (q == PromQueries.SeenRecently && !Override.ContainsKey(q)) q = PromQueries.Up;
        /* Prometheus по умолчанию работает давно (сутки) — история за час полна */
        if (q == PromQueries.PrometheusUptime && !Override.ContainsKey(q))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                """{"status":"success","data":{"resultType":"vector","result":[{"metric":{},"value":[1794394422,"86400"]}]}}""", Encoding.UTF8, "application/json") });
        /* Имена заданий - обычные, как в снимке */
        string[]? jobs = q == PromLayouts.Nodes || q == PromLayouts.NodesWithServer ? ["node_spb"] : q == PromLayouts.WebProbes ? ["blackbox_http"]
            : q == PromLayouts.AllProbes ? ["blackbox_http", "blackbox_ssh"] : q == PromLayouts.Selfs ? ["prometheus"] : null;
        if (jobs is not null && !Override.ContainsKey(q))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                $$$"""{"status":"success","data":{"resultType":"vector","result":[{{{string.Join(",", jobs.Select(j =>
                    $$"""{"metric":{"job":"{{j}}"},"value":[1794394422,"1"]}"""))}}}]}}""", Encoding.UTF8, "application/json") });
        string body;
        if (req.RequestUri.AbsolutePath.EndsWith("query_range"))
        {
            /* 5 точек по всему окну — от начала до конца (третья — NaN): график должен лечь от левого края до правого */
            var start = double.Parse(query["start"]!, System.Globalization.CultureInfo.InvariantCulture);
            var end = double.Parse(query["end"]!, System.Globalization.CultureInfo.InvariantCulture);
            var values = string.Join(",", Enumerable.Range(0, 5).Select(i =>
                $"[{(start + i * (end - start) / 4).ToString(System.Globalization.CultureInfo.InvariantCulture)},\"{(i == 2 ? "NaN" : (10 + i).ToString())}\"]"));
            body = EmptyRange ? """{"status":"success","data":{"resultType":"matrix","result":[]}}"""
                : $$$"""{"status":"success","data":{"resultType":"matrix","result":[{"metric":{"server":"x"},"values":[{{{values}}}]}]}}""";
        }
        else if (Override.TryGetValue(q, out var over))
            body = over;
        else if (Empty.Contains(q))
            body = """{"status":"success","data":{"resultType":"vector","result":[]}}""";
        else if (!Answers.TryGetValue(q, out body!))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            { Content = new StringContent("""{"status":"error","error":"unknown query"}""", Encoding.UTF8, "application/json") });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

public class MetricsTests
{
    const string Perm = "постоянный-пароль-2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(ApiFactory Api, HttpClient Http, FakePrometheus Prom)> Start()
    {
        var prom = new FakePrometheus();
        var api = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom));
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        return (api, http, prom);
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Servers_come_with_names_titles_and_order()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var r = await http.GetFromJsonAsync<JsonElement>("/rynda/api/servers", Ct);
        var servers = r.GetProperty("servers").EnumerateArray().ToList();
        Assert.Equal(["spb", "ams", "prg", "msk", "dorm"], servers.Select(s => s.GetProperty("id").GetString()));
        Assert.Equal("Санкт-Петербург", servers[0].GetProperty("title").GetString());
        foreach (var s in servers)
        {
            Assert.True(s.GetProperty("online").GetBoolean());
            var cpu = s.GetProperty("cpu").GetDouble();
            Assert.InRange(cpu, 0, 100);
            Assert.InRange(s.GetProperty("ram").GetDouble(), 0, 100);
            Assert.True(s.TryGetProperty("problems", out _));
        }
        /* Температура — только где есть настоящий датчик (dorm), swap у spb нет — null, а не 0 */
        Assert.Equal(JsonValueKind.Number, servers.Single(s => s.GetProperty("id").GetString() == "dorm").GetProperty("tempC").ValueKind);
        Assert.Equal(JsonValueKind.Null, servers[0].GetProperty("swap").ValueKind);
        /* Число ядер — для сравнения с нагрузкой */
        Assert.Equal(1, servers[0].GetProperty("cores").GetInt32());
        Assert.Equal(4, servers.Single(s => s.GetProperty("id").GetString() == "dorm").GetProperty("cores").GetInt32());
    }

    /* Повторные запросы в пределах 15 с — из кеша, Prometheus не дёргается заново */
    [Fact]
    public async Task Servers_are_cached_briefly()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        await http.GetAsync("/rynda/api/servers", Ct);
        var after1 = prom.Queries.Count;
        await http.GetAsync("/rynda/api/servers", Ct);
        await http.GetAsync("/rynda/api/servers/spb", Ct);
        Assert.Equal(after1, prom.Queries.Count);
    }

    [Fact]
    public async Task Series_skip_missing_points_and_validate_input()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        var r = await http.GetFromJsonAsync<Rynda.Core.SeriesResponse>("/rynda/api/servers/dorm/series?metric=ram&range=1h", Json, Ct);
        Assert.Equal(4, r!.Points.Count);   // NaN — пропуск, а не ноль на графике
        Assert.Equal(15, r.StepSeconds);
        Assert.Contains(prom.Queries, q => q.Contains("server=\"dorm\"") && q.Contains("MemAvailable"));

        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/rynda/api/servers/dorm/series?metric=gpu", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/rynda/api/servers/dorm/series?range=1y", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/rynda/api/servers/nope/series", Ct)).StatusCode);
        /* Попытка подставить PromQL в имя сервера — 404, в Prometheus такой запрос не уходит */
        Assert.Equal(HttpStatusCode.NotFound,
            (await http.GetAsync("/rynda/api/servers/" + Uri.EscapeDataString("spb\"} or vector(1) #") + "/series", Ct)).StatusCode);
        Assert.DoesNotContain(prom.Queries, q => q.Contains("vector(1)"));
    }

    [Fact]
    public async Task Services_have_names_and_ssh_but_no_addresses()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var raw = await http.GetStringAsync("/rynda/api/services", Ct);
        /* Ни одного IP (в снимке — 198.51.100.x) и порта экспортёра: карта адресов парка наружу не уходит */
        Assert.DoesNotContain("198.51.100.", raw);
        Assert.DoesNotContain(":9100", raw);
        var r = JsonDocument.Parse(raw).RootElement;
        var services = r.GetProperty("services").EnumerateArray().ToList();
        Assert.NotEmpty(services);
        Assert.DoesNotContain(services, s => s.GetProperty("job").GetString() == "blackbox_http");
        Assert.Contains(services, s => s.GetProperty("title").GetString() == "SSH · Домашний сервер");
        Assert.Contains(services, s => s.GetProperty("title").GetString() == "SSH · git.deev.su");
        Assert.Contains(services, s => s.GetProperty("title").GetString() == "PostgreSQL · Домашний сервер");
        var sites = r.GetProperty("sites").EnumerateArray().ToList();
        Assert.Equal(30, sites.Count);
        Assert.Contains(sites, s => s.GetProperty("certExpiresAt").ValueKind == JsonValueKind.String);
        /* Значения совпадают со снимком: время ответа — секунды из Prometheus × 1000 */
        var answers = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "prometheus-2026-11-11.json")))
            .RootElement.GetProperty("answers");
        var first = answers.GetProperty("SiteTime").GetProperty("data").GetProperty("result")[0];
        var url = first.GetProperty("metric").GetProperty("instance").GetString()!;
        var ms = Math.Round(double.Parse(first.GetProperty("value")[1].GetString()!, System.Globalization.CultureInfo.InvariantCulture) * 1000);
        Assert.Equal(ms, sites.Single(s => s.GetProperty("id").GetString() == url).GetProperty("responseMs").GetDouble());
        Assert.DoesNotContain(sites, s => s.GetProperty("title").GetString()!.StartsWith("http"));   // адрес — без схемы
    }

    [Fact]
    public async Task Certs_are_sorted_by_expiry()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var certs = await http.GetFromJsonAsync<List<Rynda.Core.CertInfo>>("/rynda/api/certs", Json, Ct);
        Assert.NotEmpty(certs!);
        Assert.Equal(certs!.OrderBy(c => c.ExpiresAt).Select(c => c.Url), certs.Select(c => c.Url));
    }

    /* Prometheus лёг — 502 «мониторинг недоступен», а не 500 и не «база недоступна» */
    [Fact]
    public async Task Prometheus_down_is_502()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Down = true;
        var r = await http.GetAsync("/rynda/api/servers", Ct);
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Equal("prometheus_unavailable", (await r.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    /* Сервер есть в базе, а в мониторинге его нет — в списке с «нет данных мониторинга», а не пропадает; скрытый — нигде */
    [Fact]
    public async Task Missing_server_shows_no_data_and_hidden_is_hidden()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Rynda.Api.Data.RyndaDb>();
            db.Servers.Add(new Rynda.Api.Data.Server { Name = "nl", Title = "Нидерланды", Sort = 6 });
            (await db.Servers.FindAsync(["dorm"], Ct))!.Hidden = true;
            await db.SaveChangesAsync(Ct);
        }
        var r = await http.GetFromJsonAsync<JsonElement>("/rynda/api/servers", Ct);
        var servers = r.GetProperty("servers").EnumerateArray().ToList();
        var nl = servers.Single(s => s.GetProperty("id").GetString() == "nl");
        Assert.False(nl.GetProperty("online").GetBoolean());
        Assert.Equal(["нет данных мониторинга"], nl.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.DoesNotContain(servers, s => s.GetProperty("id").GetString() == "dorm");
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/rynda/api/servers/dorm/series", Ct)).StatusCode);
        var services = (await http.GetFromJsonAsync<JsonElement>("/rynda/api/services", Ct)).GetProperty("services").EnumerateArray();
        Assert.DoesNotContain(services, s => s.GetProperty("server").GetString() == "dorm");
    }

    /* Упал экспортёр проверок SSH (результатов нет, цели есть) — SSH в списке с «нет данных проверки», а не пропадает */
    [Fact]
    public async Task Ssh_without_results_shows_no_data()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Empty.Add(PromQueries.SshUp);
        var services = (await http.GetFromJsonAsync<JsonElement>("/rynda/api/services", Ct)).GetProperty("services").EnumerateArray()
            .Where(s => s.GetProperty("job").GetString() == "blackbox_ssh").ToList();
        Assert.Equal(6, services.Count);
        Assert.All(services, s => Assert.Equal(["нет данных проверки"], s.GetProperty("problems").EnumerateArray().Select(p => p.GetString())));
    }

    /* Датчик температуры пропал (переименовали после обновления ядра) — проблема, а не «всё хорошо»: dorm перегревается */
    [Fact]
    public async Task Lost_temperature_sensor_is_a_problem()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Empty.Add(PromQueries.Temp);
        var dorm = await http.GetFromJsonAsync<JsonElement>("/rynda/api/servers/dorm", Ct);
        Assert.Contains("нет данных: температура", dorm.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        var spb = await http.GetFromJsonAsync<JsonElement>("/rynda/api/servers/spb", Ct);   // у spb датчиков нет — и не надо
        Assert.DoesNotContain(spb.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("температура"));
    }

    /* Prometheus ответил не данными (прокси отдал {} или 403 с HTML) — тоже 502, а не 500 */
    [Theory]
    [InlineData(HttpStatusCode.OK, "{}", "application/json")]
    [InlineData(HttpStatusCode.Forbidden, "<html>403 Forbidden</html>", "text/html")]
    [InlineData(HttpStatusCode.BadRequest, "{\"status\":\"error\",\"error\":\"bad_data\"}", "application/json")]
    public async Task Weird_prometheus_answers_are_502(HttpStatusCode status, string body, string type)
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Weird = (status, body, type);
        foreach (var path in new[] { "/rynda/api/servers", "/rynda/api/services", "/rynda/api/certs" })
            Assert.Equal(HttpStatusCode.BadGateway, (await http.GetAsync(path, Ct)).StatusCode);
    }

    /* С временным паролем метрики закрыты — сначала смена пароля */
    [Fact]
    public async Task Temporary_password_cannot_read_metrics()
    {
        var prom = new FakePrometheus();
        await using var api = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom));
        await api.SetPasswordAsync("временный-пароль-1", temporary: true);
        var (http, _) = await api.LoginAsync("временный-пароль-1");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/rynda/api/servers", Ct)).StatusCode);
    }

    [Fact]
    public async Task Metrics_need_sign_in()
    {
        var (api, _, _) = await Start();
        await using var lease = api;
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().GetAsync("/rynda/api/servers", Ct)).StatusCode);
    }
}

/* Пороги — те же, что у бота: что считать «плохо» */
public class ThresholdTests
{
    static ServerStatus S(double? disk = 10, double? ram = 10, double? swap = 0, double? temp = null, bool online = true) =>
        new("x", "X", online, 5, ram, disk, swap, 0.1, temp, null);

    [Fact]
    public void Healthy_server_has_no_problems() => Assert.True(S().Healthy);

    [Fact]
    public void Each_threshold_reports_in_words()
    {
        Assert.Equal(["диск 85%"], S(disk: 85).Problems);
        Assert.Equal(["память 95%"], S(ram: 95).Problems);
        Assert.Equal(["swap 60%"], S(swap: 60).Problems);
        Assert.Equal(["температура 90°C"], S(temp: 90).Problems);
        Assert.Equal(["не отвечает"], S(disk: 99, online: false).Problems);   // лежит — остальное неважно
    }

    /* Не пришёл обязательный показатель — проблема, а не «всё хорошо» (swap и температура — необязательные) */
    [Fact]
    public void Missing_metrics_are_a_problem() =>
        Assert.Equal(["нет данных: диск"], S(disk: null, swap: null).Problems);

    [Fact]
    public void Cert_warning_has_no_rounding_edge()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.True(SiteStatus.CertWarning(now.AddDays(13.96), now));   // округлилось бы до 14,0 — а это меньше 14
        Assert.False(SiteStatus.CertWarning(now.AddDays(14.01), now));
    }

    [Fact]
    public void Site_without_check_data_is_a_problem() =>
        Assert.Equal(["нет данных проверки"], new SiteStatus("u", "u", null, null, null).Problems);

    [Fact]
    public void Site_cert_warning_two_weeks_ahead()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Empty(new SiteStatus("u", "u", true, 100, now.AddDays(30)).Problems);
        Assert.Equal(["сертификат кончится через 9 дн."], new SiteStatus("u", "u", true, 100, now.AddDays(9.5)).Problems);
        Assert.Equal(["не открывается", "сертификат истёк"], new SiteStatus("u", "u", false, null, now.AddDays(-1)).Problems);
    }
}

/* Защита от PromQL-инъекции — сама проверка имени, без опоры на «такого сервера нет в списке» */
public class PromQueryTests
{
    [Theory]
    [InlineData("spb\n")]          // $ в .NET пропустил бы перевод строки — поэтому \z
    [InlineData("spb\"}")]
    [InlineData("SPB")]
    [InlineData("")]
    public void Bad_server_name_never_reaches_promql(string name) =>
        Assert.Throws<ArgumentException>(() => PromQueries.Series(ChartMetric.Cpu, name, TimeSpan.FromMinutes(5)));

    /* Окно графика — не меньше двух шагов: на месяце (шаг 2 ч) — 4 ч */
    [Fact]
    public void Month_chart_uses_window_of_two_steps() =>
        Assert.Contains("[14400s]", PromQueries.Series(ChartMetric.Cpu, "dorm", Charts.Step(ChartRange.Month)));
}
