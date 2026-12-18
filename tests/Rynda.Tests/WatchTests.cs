using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Data;
using Rynda.Api.Metrics;
using Rynda.Api.Watches;
using Rynda.Config;
using Rynda.Core;

namespace Rynda.Tests;

/* Адреса так, как их набирает человек */
public class WatchTargetTests
{
    [Theory]
    [InlineData("example.org", "https://example.org/")]
    [InlineData(" HTTP://Example.org:8080/Shop ", "http://example.org:8080/Shop")]
    [InlineData("example.org/путь", "https://example.org/%D0%BF%D1%83%D1%82%D1%8C")]
    [InlineData("192.168.1.5", "https://192.168.1.5/")]
    public void Site(string typed, string target) => Assert.Equal(target, WatchTargets.Normalize(WatchKind.Site, typed));

    [Theory]
    [InlineData("192.168.1.5:22", "192.168.1.5:22")]
    [InlineData("Mail.Example.org:993", "mail.example.org:993")]
    [InlineData("ssh://host:2222/", "host:2222")]
    [InlineData("[FE80::1]:22", "[fe80::1]:22")]
    public void Port(string typed, string target) => Assert.Equal(target, WatchTargets.Normalize(WatchKind.Port, typed));

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10:9100")]
    [InlineData("home.lan:9200", "home.lan:9200")]
    [InlineData("fe80::1", "[fe80::1]:9100")]
    public void Server(string typed, string target) => Assert.Equal(target, WatchTargets.Normalize(WatchKind.Server, typed));

    [Theory]
    [InlineData(WatchKind.Site, "")]
    [InlineData(WatchKind.Site, "мой сайт")]
    [InlineData(WatchKind.Site, "ftp://example.org")]
    [InlineData(WatchKind.Site, "https://user:secret@example.org")]
    [InlineData(WatchKind.Site, "user:secret@example.org")]
    [InlineData(WatchKind.Site, "example.org/?token=secret")]
    [InlineData(WatchKind.Site, "example.org/#secret")]
    [InlineData(WatchKind.Port, "192.168.1.5")]
    [InlineData(WatchKind.Port, "192.168.1.5:0")]
    [InlineData(WatchKind.Port, "192.168.1.5:70000")]
    [InlineData(WatchKind.Port, "host:22\"} or up")]
    [InlineData(WatchKind.Server, "[fe80::1")]
    [InlineData(WatchKind.Server, "-")]
    public void Bad_address_is_refused_in_words(WatchKind kind, string typed)
    {
        var e = Assert.Throws<ArgumentException>(() => WatchTargets.Normalize(kind, typed));
        Assert.DoesNotContain("secret", e.Message);
        Assert.Matches("[а-я]", e.Message);
    }

    [Fact]
    public void Options_are_checked()
    {
        Assert.Equal(new WatchOptions(), WatchTargets.Options(WatchKind.Site, new WatchOptions(null, " ", 60)));
        Assert.Throws<ArgumentException>(() => WatchTargets.Options(WatchKind.Port, new WatchOptions(200)));
        Assert.Throws<ArgumentException>(() => WatchTargets.Options(WatchKind.Site, new WatchOptions(42)));
        Assert.Throws<ArgumentException>(() => WatchTargets.Options(WatchKind.Site, new WatchOptions(EverySeconds: 600)));
    }
}

public class RyndaFileTests
{
    const string Sample = """
        sites:
          - url: example.org
            name: Мой сайт
            status: 200
            word: Привет
            every: 2m
          - url: https://blog.example.org
        ports:
          - address: 192.168.1.5:22
            name: SSH дома
            every: 30s
        servers:
          - address: 192.168.1.10
            name: Дом
            code: home
        links:
          - url: hosting.example.com
            name: Хостинг
            group: Провайдеры
        """;

    [Fact]
    public void Reads_every_section()
    {
        var c = RyndaFile.Parse(Sample);
        Assert.Equal(new FileWatch(WatchKind.Site, "https://example.org/", "Мой сайт", new WatchOptions(200, "Привет", 120), null), c.Watches[0]);
        Assert.Equal("blog.example.org", c.Watches[1].Title);
        Assert.Equal(new FileWatch(WatchKind.Port, "192.168.1.5:22", "SSH дома", new WatchOptions(EverySeconds: 30), null), c.Watches[2]);
        Assert.Equal(("192.168.1.10:9100", "home"), (c.Watches[3].Target, c.Watches[3].Server));
        Assert.Equal(new FileLink("https://hosting.example.com", "Хостинг", "Провайдеры"), Assert.Single(c.Links));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# только пояснение")]
    [InlineData("sites:\nports: []\n")]
    public void Empty_file_is_fine(string text) => Assert.Empty(RyndaFile.Parse(text).Watches);

    /* Пустой первый документ - не просьба убрать всё, что описано во втором */
    [Theory]
    [InlineData("---\n---\nsites:\n  - url: https://example.org\n")]
    [InlineData("null\n---\nsites:\n  - url: example.org\n")]
    public void Second_document_is_an_error(string text) => Assert.Throws<RyndaFileException>(() => RyndaFile.Parse(text));

    [Fact]
    public void Written_file_reads_back_the_same()
    {
        var c = RyndaFile.Parse(Sample);
        var tricky = c with { Links = [.. c.Links, new FileLink("https://x.example/", "да: \"нет\" \\ # yes", "1.0")] };
        var back = RyndaFile.Parse(RyndaFile.Write(tricky));
        Assert.Equal(tricky.Watches, back.Watches);
        Assert.Equal(tricky.Links, back.Links);
        Assert.Empty(RyndaFile.Parse(RyndaFile.Write(new([], []))).Watches);
    }

    [Fact]
    public void All_mistakes_are_named_with_lines()
    {
        var e = Assert.Throws<RyndaFileException>(() => RyndaFile.Parse("""
            sites:
              - url: example.org
                statsu: 200
              - name: Без адреса
              - url: https://example.org
              - url: example.org
            pages: []
            ports:
              - address: 192.168.1.5
            """));
        Assert.Equal(5, e.Problems.Count);
        Assert.Contains("Строка 2: поле \"statsu\" незнакомо", e.Problems[0]);
        Assert.Contains("Строка 4: у записи нет поля url", e.Problems[1]);
        Assert.Contains("уже есть в строке 5", e.Problems[2]);
        Assert.Contains("\"pages\" незнаком", e.Problems[3]);
        Assert.Contains("Не хватает порта", e.Problems[4]);
        Assert.Contains("Строка", Assert.Throws<RyndaFileException>(() => RyndaFile.Parse("sites:\n  - url: a\n bad")).Message);
    }
}

/* Небольшой веб-сервер и порт на своём компьютере: проверка идёт по настоящей сети, но не наружу */
sealed class LocalSite : IDisposable
{
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly Func<string, string> answer;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public int Hits;

    public LocalSite(Func<string, string> answer)
    {
        this.answer = answer;
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        });
    }

    async Task ServeAsync(TcpClient client)
    {
        using var c = client;
        try
        {
            var s = c.GetStream();
            var buffer = new byte[8192];
            var n = await s.ReadAsync(buffer);
            if (n == 0) return;
            Interlocked.Increment(ref Hits);
            var path = Encoding.ASCII.GetString(buffer, 0, n).Split(' ') is [_, var p, ..] ? p : "";
            await s.WriteAsync(Encoding.UTF8.GetBytes(answer(path)));
        }
        catch (IOException) { }
    }

    public static string Page(int status, string body, string type = "text/html; charset=utf-8", string extra = "") =>
        $"HTTP/1.1 {status} X\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n{extra}\r\n{body}";

    public void Dispose() => listener.Stop();
}

public class ProberTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    sealed class Names(Func<string, IPAddress[]> answer) : IResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(answer(host));
    }
    static readonly Prober Probe = new(new Names(h => h.EndsWith(".test", StringComparison.Ordinal) ? [IPAddress.Loopback] : throw new SocketException((int)SocketError.HostNotFound)));
    static Task<ProbeResult> Site(string url, WatchOptions? o = null, double seconds = 10) => Probe.RunAsync(WatchKind.Site, url, o ?? new(), TimeSpan.FromSeconds(seconds), Ct);

    [Fact]
    public async Task Page_title_status_and_word()
    {
        using var site = new LocalSite(p => p switch
        {
            "/" => LocalSite.Page(200, "<html><head><title> Мой &amp;\n сайт </title></head>Привет, мир</html>"),
            "/old" => LocalSite.Page(301, "", extra: "Location: /\r\n"),
            "/loop" => LocalSite.Page(302, "", extra: "Location: /loop\r\n"),
            "/login" => LocalSite.Page(401, "нужен вход"),
            _ => LocalSite.Page(500, "ошибка"),
        });
        var at = $"http://shop.test:{site.Port}";

        var ok = await Site(at + "/", new WatchOptions(Word: "привет"));
        Assert.True(ok.Up);
        Assert.Equal(("Мой & сайт", 200), (ok.PageTitle, ok.Status));
        Assert.True((await Site(at + "/old")).Up);

        var word = await Site(at + "/", new WatchOptions(Word: "Магазин"));
        Assert.Equal((false, ProbeFailure.Word), (word.Up, word.Failure));
        var broken = await Site(at + "/x");
        Assert.Equal((false, ProbeFailure.Status, 500), (broken.Up, broken.Failure, broken.Status));
        Assert.Contains("500", broken.Problem);
        Assert.False((await Site(at + "/login")).Up);
        Assert.True((await Site(at + "/login", new WatchOptions(401))).Up);
        Assert.False((await Site(at + "/", new WatchOptions(401))).Up);
        Assert.False((await Site(at + "/loop")).Up);
    }

    [Fact]
    public async Task Old_encoding_is_understood()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var body = Encoding.GetEncoding(1251).GetBytes("<title>Привет</title>");
        using var listener = new HttpListener();
        var port = Free();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            var c = await listener.GetContextAsync();
            c.Response.ContentType = "text/html; charset=windows-1251";
            c.Response.OutputStream.Write(body);
            c.Response.Close();
        }, Ct);
        Assert.Equal("Привет", (await Site($"http://127.0.0.1:{port}/")).PageTitle);
        await serve;
    }

    static int Free()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task Every_failure_says_where_it_broke()
    {
        var dns = await Site("https://nowhere.example/");
        Assert.Equal(ProbeFailure.Dns, dns.Failure);
        Assert.Contains("не найден", dns.Problem);

        var closed = await Probe.RunAsync(WatchKind.Port, $"127.0.0.1:{Free()}", new(), ct: Ct);
        Assert.Equal(ProbeFailure.Connect, closed.Failure);
        Assert.Contains("закрыт", closed.Problem);

        using var plain = new LocalSite(_ => LocalSite.Page(200, "ok"));
        Assert.Equal(ProbeFailure.Tls, (await Site($"https://shop.test:{plain.Port}/")).Failure);
        using var junk = new LocalSite(_ => "SSH-2.0-OpenSSH\r\n");
        Assert.Equal(ProbeFailure.Http, (await Site($"http://shop.test:{junk.Port}/")).Failure);

        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var slow = await Site($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/", seconds: 1);
        silent.Stop();
        Assert.False(slow.Up);
        Assert.Contains("нет ответа за 1 с", slow.Problem);
        Assert.InRange(slow.Seconds, 0.8, 5);
    }

    [Fact]
    public async Task Open_port_is_up()
    {
        using var site = new LocalSite(_ => "");
        Assert.True((await Probe.RunAsync(WatchKind.Port, $"db.test:{site.Port}", new(), ct: Ct)).Up);
    }

    [Fact]
    public async Task Node_exporter_is_recognised()
    {
        const string metrics = """
            node_cpu_seconds_total{cpu="0",mode="idle"} 100
            node_cpu_seconds_total{cpu="1",mode="idle"} 100
            node_filesystem_size_bytes{device="/dev/sda1",fstype="ext4",mountpoint="/"} 1.28849018880e+11
            node_memory_MemTotal_bytes 8.589934592e+09
            node_uname_info{domainname="(none)",machine="x86_64",nodename="home",release="6.8",sysname="Linux",version="#1"} 1

            """;
        using var node = new LocalSite(p => p == "/metrics" ? LocalSite.Page(200, metrics, "text/plain") : LocalSite.Page(404, ""));
        var r = await Probe.RunAsync(WatchKind.Server, $"127.0.0.1:{node.Port}", new(), ct: Ct);
        Assert.Equal((true, "home", "2 ядра, 8 ГБ памяти, диск 120 ГБ"), (r.Up, r.NodeName, r.Hardware));

        var off = await Probe.RunAsync(WatchKind.Server, $"127.0.0.1:{Free()}", new(), ct: Ct);
        Assert.Contains("sudo ufw allow from 127.0.0.1 to any port", off.Hint);

        using var other = new LocalSite(_ => LocalSite.Page(200, "<html>роутер</html>"));
        Assert.Equal(ProbeFailure.NotNode, (await Probe.RunAsync(WatchKind.Server, $"127.0.0.1:{other.Port}", new(), ct: Ct)).Failure);
    }
}

/* Добавление через настоящий API с базой; Prometheus - подставной */
public class WatchApiTests
{
    const string Perm = "постоянный-пароль-2";
    const string Path_ = "/rynda/api/watches";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    static async Task<(ApiFactory Api, HttpClient Http, FakePrometheus Prom)> Start(Dictionary<string, string>? settings = null)
    {
        var prom = new FakePrometheus();
        var api = await ApiFactory.StartAsync(settings ?? new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom), empty: true);
        await api.SetPasswordAsync(Perm, temporary: false);
        return (api, (await api.LoginAsync(Perm)).Client, prom);
    }

    static async Task<T> Read<T>(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.True(r.StatusCode == status, $"{r.StatusCode}: {await r.Content.ReadAsStringAsync(Ct)}");
        return (await r.Content.ReadFromJsonAsync<T>(Json, Ct))!;
    }

    static Task<WatchesResponse> List(HttpClient http) => http.GetFromJsonAsync<WatchesResponse>(Path_, Json, Ct)!;

    static async Task<string> Token(ApiFactory api)
    {
        var o = new StringWriter();
        Assert.Equal(0, await PrometheusAccess.PrintAsync(api.Services, "https://rynda.test", o, TextWriter.Null, Ct));
        Assert.Contains("https://rynda.test/rynda/api/prometheus/targets", o.ToString());
        return o.ToString().Split("credentials: ")[1].Trim();
    }

    static async Task<JsonElement> Targets(ApiFactory api, string token, bool proxied = false, string? forwardedHost = null)
    {
        using var r = new HttpRequestMessage(HttpMethod.Get, "/rynda/api/prometheus/targets");
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (proxied) r.Headers.Add("X-Forwarded-Proto", "https");
        if (forwardedHost is not null) r.Headers.Add("X-Forwarded-Host", forwardedHost);
        return await Read<JsonElement>(await api.Anonymous().SendAsync(r, Ct));
    }

    [Fact]
    public async Task Site_goes_from_check_to_prometheus_and_away()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        using var site = new LocalSite(_ => LocalSite.Page(200, "<title>Магазин</title>"));

        var check = await Read<CheckResult>(await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Site, $"127.0.0.1:{site.Port}"), Json, Ct));
        Assert.True(check.Ok);
        Assert.Equal(($"http://127.0.0.1:{site.Port}/", "Магазин"), (check.Target, check.Title));   // https не ответил - нашёлся по http
        Assert.Contains(check.Steps, s => s.State == StepState.Warn);

        var body = new NewWatch(Guid.NewGuid(), WatchKind.Site, check.Target, check.Title);
        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, body, Json, Ct), HttpStatusCode.Created);
        Assert.Equal(added.Id, (await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, body, Json, Ct))).Id);   // повтор после обрыва
        var twice = await Read<JsonElement>(await http.PostAsJsonAsync(Path_, body with { Id = null }, Json, Ct), HttpStatusCode.Conflict);
        Assert.Equal("watch_exists", twice.GetProperty("code").GetString());

        var token = await Token(api);
        using (var bad = new HttpRequestMessage(HttpMethod.Get, "/rynda/api/prometheus/targets") { Headers = { Authorization = new("Bearer", "чужой") } })
            Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().SendAsync(bad, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().GetAsync("/rynda/api/prometheus/targets", Ct)).StatusCode);
        var group = Assert.Single((await Targets(api, token, proxied: true)).EnumerateArray());
        var labels = group.GetProperty("labels");
        Assert.Equal(("rynda_site", check.Target, "https", "60s"), (labels.GetProperty("job").GetString(), labels.GetProperty("instance").GetString(),
            labels.GetProperty("__scheme__").GetString(), labels.GetProperty("__scrape_interval__").GetString()));
        Assert.EndsWith(":443", group.GetProperty("targets")[0].GetString());
        Assert.DoesNotContain(token, group.GetRawText());
        /* Посредник подменил Host на внутреннее имя: адрес берётся из X-Forwarded-Host, из цепочки - первый */
        async Task<string?> Via(string forwarded) => (await Targets(api, token, proxied: true, forwardedHost: forwarded))[0].GetProperty("targets")[0].GetString();
        Assert.Equal("panel.example:443", await Via("panel.example"));
        Assert.Equal("panel.example:8443", await Via("panel.example:8443"));
        Assert.Equal("panel.example:443", await Via("panel.example, rynda-dorm"));

        var metrics = await api.Anonymous().GetStringAsync(labels.GetProperty("__metrics_path__").GetString(), Ct);
        Assert.Contains("probe_success 1\n", metrics);
        Assert.Contains("probe_http_status_code 200\n", metrics);
        var hits = site.Hits;
        await api.Anonymous().GetStringAsync(labels.GetProperty("__metrics_path__").GetString(), Ct);
        Assert.Equal(hits, site.Hits);   // два запроса подряд - одна проверка

        var list = await List(http);
        Assert.True(list.Connected);
        /* Мастеру важно, что Prometheus пришёл с этим токеном, а не когда-то с прежним */
        async Task<bool> Seen()
        {
            using var r = new HttpRequestMessage(HttpMethod.Get, "/rynda/api/prometheus/seen") { Headers = { Authorization = new("Bearer", token) } };
            return (await Read<JsonElement>(await api.Anonymous().SendAsync(r, Ct))).GetProperty("connected").GetBoolean();
        }
        Assert.True(await Seen());
        api.Services.GetRequiredService<WatchList>().Asked("прежний");
        Assert.False(await Seen());
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().GetAsync("/rynda/api/prometheus/seen", Ct)).StatusCode);
        Assert.True(Assert.Single(list.Items).State!.Up);

        var edited = await Read<WatchEntry>(await http.PatchAsJsonAsync($"{Path_}/{added.Id}", new EditWatch(added.Version, "Лавка", Options: new WatchOptions(Word: "нет такого")), Json, Ct));
        Assert.Equal(("Лавка", 2), (edited.Title, edited.Version));
        Assert.Contains("probe_success 0\n", await api.Anonymous().GetStringAsync($"/rynda/api/prometheus/probe/{added.Id}", Ct));
        Assert.Contains("нет слова", Assert.Single((await List(http)).Items).State!.Problem);
        /* Проверил Prometheus, а причину каждый читает на своём языке */
        using (var english = new HttpRequestMessage(HttpMethod.Get, Path_) { Headers = { { "Accept-Language", "en" } } })
            Assert.Contains("the page has no word", Assert.Single((await Read<WatchesResponse>(await http.SendAsync(english, Ct))).Items).State!.Problem);
        await Read<JsonElement>(await http.PatchAsJsonAsync($"{Path_}/{added.Id}", new EditWatch(added.Version, "Старое"), Json, Ct), HttpStatusCode.Conflict);

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{Path_}/{added.Id}?version=2", Ct)).StatusCode);
        Assert.Empty((await Targets(api, token)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await api.Anonymous().GetAsync($"/rynda/api/prometheus/probe/{added.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Only_a_signed_in_device_can_add_or_check()
    {
        var (api, _, _) = await Start();
        await using var lease = api;
        var http = api.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(Path_, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Port, "127.0.0.1:1"), Json, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Port, "127.0.0.1:1", null), Json, Ct)).StatusCode);
    }

    [Fact]
    public async Task Added_server_is_listed_at_once_and_removed_for_good()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Server, "192.168.1.10", "Дом", Server: "home"), Json, Ct), HttpStatusCode.Created);
        async Task<ServerStatus?> Home() => (await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Servers.FirstOrDefault(s => s.Id == "home");
        var home = (await Home())!;
        Assert.True(home.Waiting);
        Assert.Empty(home.Problems);
        Assert.Equal("Дом", home.Title);
        /* Первый опрос прошёл до запуска node_exporter: это ещё ожидание, а не сбой */
        prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("home", "0"));
        Assert.True((await Home())!.Waiting);

        var labels = (await Targets(api, await Token(api)))[0].GetProperty("labels");
        Assert.Equal(("node_rynda", "home"), (labels.GetProperty("job").GetString(), labels.GetProperty("server").GetString()));

        prom.Override[PromQueries.Up] = FakePrometheus.UpWith("home");
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{Path_}/{added.Id}?version=1", Ct)).StatusCode);
        Assert.Null(await Home());   // Prometheus ещё видит его, а в списке его уже нет
    }

    [Fact]
    public async Task File_is_applied_locked_and_taken_back()
    {
        var file = System.IO.Path.GetTempFileName();
        var (api, http, _) = await Start(new() { ["Config:Path"] = file });
        await using var lease = api;
        var sync = new RyndaFileSync(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<WatchList>(),
            Microsoft.Extensions.Options.Options.Create(new ConfigFileOptions { Path = file }), Microsoft.Extensions.Logging.Abstractions.NullLogger<RyndaFileSync>.Instance);

        var own = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Port, "127.0.0.1:1", "Из приложения"), Json, Ct), HttpStatusCode.Created);
        await File.WriteAllTextAsync(file, "sites:\n  - url: http://127.0.0.1:1\n    name: Из файла\nservers:\n  - address: 10.0.0.9\n    name: Склад\n    code: depot\nlinks:\n  - url: https://hosting.example.com\n", Ct);
        await sync.SyncAsync(Ct);
        var list = await List(http);
        Assert.Equal(3, list.Items.Count);
        var managed = list.Items.Single(i => i.Kind == WatchKind.Site);
        Assert.True(managed.Managed);
        foreach (var r in new[] { await http.DeleteAsync($"{Path_}/{managed.Id}?version={managed.Version}", Ct), await http.PatchAsJsonAsync($"{Path_}/{managed.Id}", new EditWatch(managed.Version, "x"), Json, Ct) })
            Assert.Equal("managed_by_file", (await Read<JsonElement>(r, HttpStatusCode.Conflict)).GetProperty("code").GetString());
        var link = (await http.GetFromJsonAsync<CatalogResponse>("/rynda/api/catalog", Json, Ct))!;
        Assert.True(Assert.Single(link.Items).Managed);
        Assert.Equal("Ссылки", Assert.Single(link.Groups).Title);
        Assert.Equal(HttpStatusCode.Conflict, (await http.DeleteAsync($"/rynda/api/catalog/items/{link.Items[0].Id}?version={link.Items[0].Version}", Ct)).StatusCode);

        var exported = await http.GetStringAsync(Path_ + "/export", Ct);
        Assert.Equal(3, RyndaFile.Parse(exported).Watches.Count);
        Assert.Single(RyndaFile.Parse(exported).Links);

        /* Служба перешла на английский: ссылка без группы остаётся в той же группе */
        L.UseHere("en");
        try
        {
            await File.AppendAllTextAsync(file, "# ещё раз\n", Ct);
            await sync.SyncAsync(Ct);
        }
        finally { L.UseHere(null); }
        link = (await http.GetFromJsonAsync<CatalogResponse>("/rynda/api/catalog", Json, Ct))!;
        Assert.Equal((link.Groups[0].Id, "Ссылки"), (Assert.Single(link.Items).GroupId, Assert.Single(link.Groups).Title));

        await File.WriteAllTextAsync(file, "sites:\n  - ulr: x\n", Ct);   // ошибка: прежнее остаётся, причина видна
        await sync.SyncAsync(Ct);
        list = await List(http);
        Assert.Equal(3, list.Items.Count);
        Assert.Contains("ulr", list.FileProblem);

        /* Файл описал и то, что добавили в приложении: запись стала общей, но своей быть не перестала */
        await File.WriteAllTextAsync(file, "ports:\n  - address: 127.0.0.1:1\n    name: Общая\nlinks:\n  - url: https://hosting.example.com\n", Ct);
        await sync.SyncAsync(Ct);
        list = await List(http);
        Assert.Equal(("Общая", true), (Assert.Single(list.Items).Title, list.Items[0].Managed));

        File.Delete(file);
        await sync.SyncAsync(Ct);
        Assert.True(Assert.Single((await List(http)).Items).Managed);   // пропал на миг - ещё ничего не убираем
        await sync.SyncAsync(Ct);
        list = await List(http);
        Assert.Equal((own.Id, false), (Assert.Single(list.Items).Id, list.Items[0].Managed));
        Assert.Null(list.FileProblem);
        Assert.DoesNotContain((await http.GetFromJsonAsync<ServersResponse>("/rynda/api/servers", Json, Ct))!.Servers, s => s.Id == "depot");
        Assert.Empty((await http.GetFromJsonAsync<CatalogResponse>("/rynda/api/catalog", Json, Ct))!.Items);
    }

    static RyndaFileSync Sync(ApiFactory api, string file) => new(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<WatchList>(),
        Microsoft.Extensions.Options.Options.Create(new ConfigFileOptions { Path = file }), Microsoft.Extensions.Logging.Abstractions.NullLogger<RyndaFileSync>.Instance);

    /* Сервер в файле переехал на другой адрес или получил другой код - это правка, а не конфликт */
    [Fact]
    public async Task Server_in_the_file_can_move_and_is_not_renamed_around_it()
    {
        var file = System.IO.Path.GetTempFileName();
        var (api, http, _) = await Start(new() { ["Config:Path"] = "/нет/такого" });
        await using var lease = api;
        var sync = Sync(api, file);
        async Task<WatchEntry> Apply(string address, string code)
        {
            await File.WriteAllTextAsync(file, $"servers:\n  - address: {address}\n    name: Склад\n    code: {code}\n", Ct);
            await sync.SyncAsync(Ct);
            var list = await List(http);
            Assert.Null(list.FileProblem);
            return Assert.Single(list.Items);
        }
        async Task<string[]> Codes() => (await http.GetFromJsonAsync<ServerListResponse>("/rynda/api/settings/servers", Json, Ct))!.Servers.Select(s => s.Name).Where(n => n is "depot" or "store").ToArray();

        Assert.Equal(("10.0.0.1:9100", "depot"), (await Apply("10.0.0.1", "depot")) is var a ? (a.Target, a.Server) : default);
        Assert.Equal(("10.0.0.2:9100", "depot"), (await Apply("10.0.0.2", "depot")) is var b ? (b.Target, b.Server) : default);
        Assert.Equal(("10.0.0.2:9100", "store"), (await Apply("10.0.0.2", "store")) is var c ? (c.Target, c.Server) : default);
        Assert.Equal(["store"], await Codes());

        /* Старый путь правки списка серверов файл не обходит */
        foreach (var body in new object[] { new { title = "Подмена" }, new { hidden = true } })
            Assert.Equal(HttpStatusCode.Conflict, (await http.PatchAsJsonAsync("/rynda/api/settings/servers/store", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.DeleteAsync("/rynda/api/settings/servers/store", Ct)).StatusCode);
        File.Delete(file);
    }

    /* Серверы из приложения описали в файле, там они поменялись адресами, потом файл убрали: оба остаются у человека */
    [Fact]
    public async Task Servers_from_the_app_survive_a_swap_in_the_file()
    {
        var file = System.IO.Path.GetTempFileName();
        var (api, http, _) = await Start(new() { ["Config:Path"] = "/нет/такого" });
        await using var lease = api;
        var sync = Sync(api, file);
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Server, "10.0.0.1", "Первый", Server: "one"), Json, Ct), HttpStatusCode.Created);
        async Task Apply(string one, string two)
        {
            await File.WriteAllTextAsync(file, $"servers:\n  - address: {one}\n    name: Первый\n    code: one\n  - address: {two}\n    name: Второй\n    code: two\n", Ct);
            await sync.SyncAsync(Ct);
            Assert.Null((await List(http)).FileProblem);
        }
        await Apply("10.0.0.1", "10.0.0.2");
        await Apply("10.0.0.2", "10.0.0.1");
        Assert.Equal(["one=10.0.0.2:9100", "two=10.0.0.1:9100"], (await List(http)).Items.Select(i => $"{i.Server}={i.Target}").Order());

        /* Тот же файл ещё раз ничего не меняет */
        using (var scope = api.Services.CreateScope())
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<WatchService>().ApplyAsync(RyndaFile.Parse(await File.ReadAllTextAsync(file, Ct)), Ct));

        File.Delete(file);
        await sync.SyncAsync(Ct);
        await sync.SyncAsync(Ct);
        var left = Assert.Single((await List(http)).Items);
        Assert.Equal(("one", "10.0.0.2:9100", false), (left.Server, left.Target, left.Managed));   // второй был только в файле
    }

    [Fact]
    public async Task Title_is_shared_with_the_server_list()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Server, "10.0.0.1", "Дом", Server: "home"), Json, Ct), HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.OK, (await http.PatchAsJsonAsync("/rynda/api/settings/servers/home", new { title = "Дача" }, Ct)).StatusCode);
        Assert.Equal("Дача", Assert.Single((await List(http)).Items).Title);
    }

    /* Ответ на добавление потерялся, в форме успели поправить настройки: сохраняется последнее, второй записи нет */
    [Fact]
    public async Task Repeated_add_saves_the_latest_form()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var first = new NewWatch(Guid.NewGuid(), WatchKind.Site, "http://127.0.0.1:1/", "Сайт");
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, first, Json, Ct), HttpStatusCode.Created);
        var again = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, first with { Options = new WatchOptions(Word: "Корзина") }, Json, Ct));
        Assert.Equal("Корзина", again.Options.Word);
        Assert.Single((await List(http)).Items);
    }

    /* Там, где серверы различаются по адресу, новый адрес - новый код: старая карточка не остаётся пустой */
    [Fact]
    public async Task Moved_server_takes_its_card_along_when_the_code_is_the_address()
    {
        var (api, http, prom) = await Start(new() { ["Prometheus:ServerLabel"] = "instance" });
        await using var lease = api;
        prom.Override["min by (instance) (up{job=~\"node_.*\"})"] = """{"status":"success","data":{"resultType":"vector","result":[]}}""";
        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Server, "10.0.0.1", "Дом"), Json, Ct), HttpStatusCode.Created);
        Assert.Equal("10.0.0.1", added.Server);
        var moved = await Read<WatchEntry>(await http.PatchAsJsonAsync($"{Path_}/{added.Id}", new EditWatch(1, Target: "10.0.0.2"), Json, Ct));
        Assert.Equal("10.0.0.2", moved.Server);
        await using var conn = new Npgsql.NpgsqlConnection(api.Connection);
        await conn.OpenAsync(Ct);
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT string_agg(name || '=' || title, ',') FROM servers", conn);
        Assert.Equal("10.0.0.2=Дом", await cmd.ExecuteScalarAsync(Ct));
    }

    /* Prometheus перестал приходить - вчерашнее "открывается" больше не показывается */
    [Fact]
    public async Task Old_state_is_not_shown_as_current()
    {
        var (api, http, _) = await Start();
        await using var lease = api;
        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Port, "127.0.0.1:1", "Порт"), Json, Ct), HttpStatusCode.Created);
        var list = api.Services.GetRequiredService<WatchList>();
        await Task.Delay(500, Ct);   // первая проверка после добавления уже записала свой итог
        list.Report(added.Id, () => new WatchState(true, 5, null, DateTimeOffset.UtcNow.AddMinutes(-20)));
        Assert.Null(Assert.Single((await List(http)).Items).State);
        list.Report(added.Id, () => new WatchState(true, 5, null, DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.NotNull(Assert.Single((await List(http)).Items).State);
    }

    /* Название, данное человеком, видно в "Сервисах и сайтах"; запросы к Prometheus сразу включают свои задания */
    [Fact]
    public async Task Names_and_jobs_reach_the_services_screen()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Site, "http://127.0.0.1:1", "Лавка"), Json, Ct), HttpStatusCode.Created);
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Port, "127.0.0.1:2", "База склада"), Json, Ct), HttpStatusCode.Created);
        /* Тот же адрес ещё и как база: две записи, два показателя, два номера */
        await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(null, WatchKind.Database, "127.0.0.1:2", "Склад", Database: new(DatabaseType.Redis)), Json, Ct), HttpStatusCode.Created);
        const string web = "\"blackbox_http|rynda_site\"", port = "\"blackbox_ssh|rynda_port|rynda_database\"";
        string One(string job, string instance, string value) => Many((job, instance, value));
        string Many(params (string Job, string Instance, string Value)[] rows) => """{"status":"success","data":{"resultType":"vector","result":["""
            + string.Join(',', rows.Select(x => $$$"""{"metric":{"job":"{{{x.Job}}}","instance":"{{{x.Instance}}}"},"value":[0,"{{{x.Value}}}"]}""")) + "]}}";
        prom.Override[$"up{{job=~{web}}}"] = One("rynda_site", "http://127.0.0.1:1/", "1");
        prom.Override[$"min by (instance) (probe_success{{job=~{web}}})"] = One("rynda_site", "http://127.0.0.1:1/", "0");
        prom.Override[$"max by (instance) (probe_duration_seconds{{job=~{web}}})"] = One("rynda_site", "http://127.0.0.1:1/", "1");
        prom.Override[$"up{{job=~{port}}}"] = Many(("rynda_port", "127.0.0.1:2", "1"), ("rynda_database", "127.0.0.1:2", "1"), ("blackbox_ssh", "127.0.0.1:2", "1"));
        prom.Override[$"min by (job, instance, server) (probe_success{{job=~{port}}})"] = Many(("rynda_port", "127.0.0.1:2", "0"), ("rynda_database", "127.0.0.1:2", "1"));
        var all = (await http.GetFromJsonAsync<ServicesResponse>("/rynda/api/services", Json, Ct))!;
        var lavka = all.Sites.Single(s => s.Title == "Лавка");
        Assert.False(lavka.Up);
        Assert.Contains(all.Services, s => s.Title.StartsWith("База склада", StringComparison.Ordinal) && s.Up == false);
        Assert.Contains(all.Services, s => s.Title.StartsWith("Склад", StringComparison.Ordinal) && s.Up == true);
        Assert.Contains(all.Services, s => s.Title.StartsWith("Порт", StringComparison.Ordinal) || s.Title.StartsWith("SSH", StringComparison.Ordinal) && s.Up == null);
        Assert.Equal(all.Services.Count, all.Services.Select(s => s.Id).Distinct().Count());
    }

    // ---------- базы из Prometheus ----------

    const string PgLabels = "\"job\":\"postgresql_dorm\",\"instance\":\"10.0.0.8:9187\",\"server\":\"dorm\"";

    static string Rows(params (string Labels, string Value)[] rows) =>
        $$$"""{"status":"success","data":{"resultType":"vector","result":[{{{string.Join(",", rows.Select(r =>
            $$"""{"metric":{{{r.Labels}}},"value":[1794394422,"{{r.Value}}"]}"""))}}}]}}""";

    /* Prometheus, в котором есть postgres_exporter на dorm. up - отвечает ли экспортёр базе (null - ряда нет, экспортёр упал) */
    static void Exporter(FakePrometheus prom, string? up)
    {
        string One(string value) => Rows((PgLabels, value));
        prom.Override["group by (job, instance, server) (last_over_time(pg_up[1d]))"] = One("1");
        prom.Empty.Add("group by (job, instance, server) (last_over_time(mysql_up[1d]))");
        prom.Empty.Add("group by (job, instance, server) (last_over_time(redis_up[1d]))");
        if (up is null) prom.Empty.Add("max by (job, instance, server) (pg_up)");
        else prom.Override["max by (job, instance, server) (pg_up)"] = One(up);
        prom.Override["sum by (job, instance, server) (pg_stat_database_numbackends)"] = One("30");
        prom.Override["max by (job, instance, server) (pg_settings_max_connections)"] = One("100");
        prom.Override["sum by (job, instance, server) (pg_database_size_bytes)"] = One("1181116006");
        prom.Override["max by (job, instance, server) (pg_replication_lag_seconds)"] = One("0");
        prom.Override["max by (job, instance, server) (pg_replication_is_replica)"] = One("0");
        prom.Override["group by (job, instance, server, short_version) (pg_static)"] = Rows((PgLabels + ",\"short_version\":\"18.6.0\"", "1"));
    }

    [Fact]
    public async Task Database_found_in_prometheus_is_listed_for_viewing_with_its_chart()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        Exporter(prom, up: "1");

        var db = Assert.Single((await List(http)).Items, w => w.Found);
        Assert.Equal((WatchKind.Database, "10.0.0.8:9187", null, true, MetricsService.FoundId("postgresql_dorm", "10.0.0.8:9187", "dorm")),
            (db.Kind, db.Target, db.Server, db.Managed, db.Id));   // код сервера не отдаём: по нему приложение ищет запись сервера
        Assert.StartsWith("PostgreSQL · ", db.Title);
        Assert.Equal(DatabaseType.PostgreSql, db.Database!.Type);
        Assert.True(db.State!.Up);
        Assert.Null(db.State.Ms);   // время ответа экспортёр не меряет
        Assert.Equal(new DatabaseState(30, 100, 1181116006, null, "PostgreSQL 18.6"), db.State.Database);   // не реплика - отставания нет

        var chart = await Read<SeriesResponse>(await http.GetAsync($"{Path_}/{db.Id}/series?metric=connections&range=1h", Ct));
        Assert.NotEmpty(chart.Points);
        Assert.Contains(prom.Queries, q => q.Contains("pg_stat_database_numbackends{job=\"postgresql_dorm\",instance=\"10.0.0.8:9187\",server=\"dorm\"}", StringComparison.Ordinal));
        Assert.Empty((await Read<SeriesResponse>(await http.GetAsync($"{Path_}/{db.Id}/series?metric=time&range=1h", Ct))).Points);

        /* Правка и удаление - отказ словами, а не "уже убрали с другого устройства" */
        var removed = await Read<JsonElement>(await http.DeleteAsync($"{Path_}/{db.Id}?version=0", Ct), HttpStatusCode.Conflict);
        Assert.Equal("found_in_prometheus", removed.GetProperty("code").GetString());
        var edited = await Read<JsonElement>(await http.PatchAsJsonAsync($"{Path_}/{db.Id}", new EditWatch(0, Title: "Своя"), Json, Ct), HttpStatusCode.Conflict);
        Assert.Equal("found_in_prometheus", edited.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Same_exporter_address_on_two_servers_gives_two_databases()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        Exporter(prom, up: "1");
        /* Задание и адрес одинаковые, различается только сервер; третий ряд - совсем без метки сервера */
        var spbLabels = PgLabels.Replace("\"server\":\"dorm\"", "\"server\":\"spb\"");
        var bare = PgLabels.Replace(",\"server\":\"dorm\"", "");
        string Three(string dorm, string spb, string none) => Rows((bare, none), (PgLabels, dorm), (spbLabels, spb));
        prom.Override["group by (job, instance, server) (last_over_time(pg_up[1d]))"] = Three("1", "1", "1");
        prom.Override["max by (job, instance, server) (pg_up)"] = Three("1", "0", "1");
        prom.Override["sum by (job, instance, server) (pg_stat_database_numbackends)"] = Three("10", "90", "50");
        prom.Override["group by (job, instance, server, short_version) (pg_static)"] = Rows(
            (bare + ",\"short_version\":\"15.2.0\"", "1"), (PgLabels + ",\"short_version\":\"18.6.0\"", "1"), (spbLabels + ",\"short_version\":\"17.1.0\"", "1"));

        var found = (await List(http)).Items.Where(w => w.Found).OrderBy(w => w.State!.Database!.Connections).ToList();
        Assert.Equal(3, found.Select(w => w.Id).Distinct().Count());
        Assert.Equal((true, 10, "PostgreSQL 18.6"), (found[0].State!.Up, found[0].State!.Database!.Connections, found[0].State!.Database!.Version));
        Assert.Equal((true, 50, "PostgreSQL 15.2"), (found[1].State!.Up, found[1].State!.Database!.Connections, found[1].State!.Database!.Version));
        Assert.Equal((false, 90, "PostgreSQL 17.1"), (found[2].State!.Up, found[2].State!.Database!.Connections, found[2].State!.Database!.Version));

        await http.GetAsync($"{Path_}/{found[0].Id}/series?metric=connections&range=1h", Ct);
        Assert.Contains(prom.Queries, q => q.Contains("instance=\"10.0.0.8:9187\",server=\"dorm\"}", StringComparison.Ordinal));
        await http.GetAsync($"{Path_}/{found[1].Id}/series?metric=connections&range=1h", Ct);
        Assert.Contains(prom.Queries, q => q.Contains("instance=\"10.0.0.8:9187\",server=\"\"}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Found_database_stays_listed_when_its_exporter_falls()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        Exporter(prom, up: null);
        var db = Assert.Single((await List(http)).Items, w => w.Found);
        Assert.False(db.State!.Up);
        Assert.Contains("postgresql_dorm", db.State.Problem);
    }

    [Fact]
    public async Task Watches_are_listed_when_prometheus_does_not_answer_about_databases()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Watches.Add(new Watch { Id = Guid.NewGuid(), Kind = WatchKind.Port, Title = "SSH", Target = "10.0.0.8:22", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var metrics = api.Services.GetRequiredService<MetricsService>();
        metrics.Invalidate();
        Exporter(prom, up: "1");
        Assert.Contains((await List(http)).Items, w => w.Found && w.State is not null);

        /* Prometheus сломался: добавленное на месте, найденная база не пропала, но и состояния у неё нет */
        prom.Override["group by (job, instance, server) (last_over_time(pg_up[1d]))"] = """{"status":"error","error":"boom"}""";
        metrics.Invalidate();
        var items = (await List(http)).Items;
        Assert.Contains(items, w => w.Kind == WatchKind.Port && w.Title == "SSH");
        var stale = Assert.Single(items, w => w.Found);
        Assert.Null(stale.State);

        /* Сервер скрыли, пока Prometheus молчит: из запасного списка его база тоже уходит, и графика у неё нет */
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            db.Servers.Add(new Server { Name = "dorm", Title = "Общежитие", Hidden = true });
            await db.SaveChangesAsync(Ct);
        }
        metrics.Invalidate();
        Assert.DoesNotContain((await List(http)).Items, w => w.Found);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{Path_}/{stale.Id}/series?metric=connections&range=1h", Ct)).StatusCode);
    }

    [Fact]
    public async Task Without_any_answer_from_prometheus_only_added_watches_are_listed()
    {
        var (api, http, prom) = await Start();
        await using var lease = api;
        prom.Override["group by (job, instance, server) (last_over_time(pg_up[1d]))"] = """{"status":"error","error":"boom"}""";
        Assert.DoesNotContain((await List(http)).Items, w => w.Found);
    }
}
