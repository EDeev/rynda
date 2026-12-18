using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Data;
using Rynda.Api.Watches;
using Rynda.Core;

namespace Rynda.Api.Metrics;

/* Запросы PromQL под обычные имена заданий и меток; другие имена подставляет PromLayout.
   Сервер везде — по метке server, а не по instance с адресом. Каждый запрос сводит ряды к одному на сервер
   (или на адрес сайта) прямо в PromQL: два задания на один сервер не дают «случайного» значения, а для доступности
   берётся худшее (min) — живой ряд не перекроет упавший */
public static partial class PromQueries
{
    const string RootFs = """mountpoint="/",fstype!~"tmpfs|overlay|squashfs" """;

    public const string Up = """min by (server) (up{job=~"node_.*"})""";
    public const string Cpu = """100 - (avg by (server) (rate(node_cpu_seconds_total{mode="idle"}[2m])) * 100)""";
    public const string Ram = """avg by (server) ((1 - node_memory_MemAvailable_bytes / node_memory_MemTotal_bytes) * 100)""";
    public const string Disk = "(1 - avg by (server)(node_filesystem_avail_bytes{" + RootFs + "}) / avg by (server)(node_filesystem_size_bytes{" + RootFs + "})) * 100";
    public const string Load = "max by (server) (node_load1)";
    public const string Boot = "max by (server) (node_boot_time_seconds)";
    /* Число ядер — по счётчику простоя на каждое ядро; с ним сравнивают нагрузку */
    public const string Cores = """count by (server) (node_cpu_seconds_total{mode="idle"})""";
    public const string Swap = """avg by (server) ((node_memory_SwapTotal_bytes > bool 0) * (1 - node_memory_SwapFree_bytes / (node_memory_SwapTotal_bytes > 0)) * 100)""";
    /* Процессор и видеокарта: у AMD датчик на шине PCI, у Intel - coretemp. Остальное не берём: acpitz на части машин всегда
       показывает одно число (заглушка ACPI), а диск и Wi-Fi греются по-своему */
    const string TempChips = """chip=~"pci.*|platform_coretemp.*|[0-9a-f]{4}:.*" """;
    public const string Temp = "max by (server) (node_hwmon_temp_celsius{" + TempChips + "})";
    /* Был ли такой датчик за последние сутки — чтобы отличить «датчика нет» от «датчик пропал» */
    public const string TempSensors = "count by (server) (last_over_time(node_hwmon_temp_celsius{" + TempChips + "}[1d]))";
    /* Адреса агентов мониторинга — только чтобы привязать проверки SSH к серверам; наружу не уходят */
    public const string NodeTargets = """up{job=~"node_.*"}""";

    public const string AllUp = "up";
    /* Проверки SSH — с меткой server, если она задана в Prometheus; и по up проверки (упал экспортёр — «нет данных») */
    public const string SshUp = """min by (job, instance, server) (probe_success{job="blackbox_ssh"})""";
    public const string SshTargets = """up{job="blackbox_ssh"}""";
    /* Сайты — и по up проверки (упал экспортёр — сайт виден с «нет данных», а не пропадает), и по probe_success */
    public const string SiteTargets = """up{job="blackbox_http"}""";
    public const string SiteUp = """min by (instance) (probe_success{job="blackbox_http"})""";
    public const string SiteTime = """max by (instance) (probe_duration_seconds{job="blackbox_http"})""";
    /* 0 — проба без TLS, это не «истёк в 1970-м» */
    public const string CertExpiry = "min by (instance) (probe_ssl_earliest_cert_expiry > 0)";

    /* Видел ли мониторинг сервер за последний час — для «убрать»: удалить запись можно, только если сервера нет ни
       сейчас, ни в истории за час. Мгновенный up после перезапуска Prometheus неполон (цели появляются по мере
       опросов), а история переживает перезапуск */
    public const string SeenRecently = """max by (server) (max_over_time(up{job=~"node_.*"}[1h]))""";
    public const string UpLastMonth = """max by (server) (last_over_time(up{job=~"node_.*"}[30d]))""";
    /* Сколько секунд работает сам Prometheus: история за час полна, только если он работает дольше часа (после
       переустановки без сохранённой истории или простоя дольше часа окно пустое или неполное) */
    public const string PrometheusUptime = """time() - max(process_start_time_seconds{job="prometheus"})""";

    public static string Series(ChartMetric m, string server, TimeSpan step)
    {
        if (!ServerCodes.IsValid(server)) throw new ArgumentException(Tr("Неверное имя сервера"), nameof(server));
        var s = $"server=\"{server}\"";
        /* Окно — не меньше двух шагов: на месяце точка раз в 2 часа — это среднее за 4 часа, а не мгновенное значение,
           иначе пики между точками терялись бы */
        var w = $"{Math.Max(120, (int)step.TotalSeconds * 2)}s";
        return m switch
        {
            ChartMetric.Cpu => $"100 - (avg by (server) (rate(node_cpu_seconds_total{{mode=\"idle\",{s}}}[{w}])) * 100)",
            ChartMetric.Ram => $"avg by (server) (avg_over_time(((1 - node_memory_MemAvailable_bytes{{{s}}} / node_memory_MemTotal_bytes{{{s}}}) * 100)[{w}:]))",
            ChartMetric.Disk => $"(1 - avg by (server)(node_filesystem_avail_bytes{{{RootFs},{s}}}) / avg by (server)(node_filesystem_size_bytes{{{RootFs},{s}}})) * 100",
            _ => $"max by (server) (max_over_time(node_load1{{{s}}}[{w}]))",
        };
    }
}

/* Данные и момент, когда они получены от Prometheus: «данные от …» в приложении — по этому времени, а не по времени
   ответа API (ответ мог прийти из кеша) */
public sealed record Snapshot<T>(DateTimeOffset At, T Items);

/* Шлюз к Prometheus: собирает статусы серверов, сервисов и сайтов. Ответы кешируются (15 с, графики — 60 с):
   десяток открытых экранов не превращается в десяток одинаковых запросов к Prometheus, а одновременные промахи кеша
   склеиваются в один запрос. Загрузка не зависит от отмены запроса того клиента, кто её начал, — её ждут и другие */
public sealed partial class MetricsService(IHttpClientFactory http, IOptions<PrometheusOptions> options, IServiceScopeFactory scopes,
    IMemoryCache cache, TimeProvider time, PromLayouts layouts, IOptions<NamesOptions> names, ILogger<MetricsService> log, WatchList watches)
{
    public const string HttpClientName = "prometheus";
    static readonly TimeSpan Short = TimeSpan.FromSeconds(15), Chart = TimeSpan.FromSeconds(60);

    PrometheusClient Prom() => new(http.CreateClient(HttpClientName), options);

    /* Ответы на запросы под раскладку этого Prometheus; сервер - в метке server, как бы она ни называлась */
    async Task<IReadOnlyList<PromSample>[]> AskAsync(params string[] queries)
    {
        var (prom, layout) = (Prom(), await layouts.GetAsync());
        var rows = await Task.WhenAll(queries.Select(q => prom.QueryAsync(layout.Apply(q), CancellationToken.None)));
        return rows.Select(layout.Name).ToArray();
    }

    async Task<T> Cached<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        key += "|" + Language;   // в ответах есть слова: "Порт", "Агент мониторинга"
        var lazy = cache.GetOrCreate(key, e =>
        {
            e.AbsoluteExpirationRelativeToNow = ttl;
            return new Lazy<Task<T>>(load, LazyThreadSafetyMode.ExecutionAndPublication);
        })!;
        try { return await lazy.Value; }
        catch
        {
            /* Ошибка не кешируется: следующий запрос попробует снова. Удаляем только свою запись — не свежую чужую */
            if (cache.TryGetValue(key, out var current) && ReferenceEquals(current, lazy)) cache.Remove(key);
            throw;
        }
    }

    async Task<List<Server>> KnownServersAsync()
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RyndaDb>().Servers.AsNoTracking().ToListAsync();
    }

    /* Снимок серверов и имена всех серверов, которые сейчас видит Prometheus (и скрытых тоже) — для списка правки */
    sealed record ServersData(Snapshot<IReadOnlyList<ServerStatus>> Snapshot, IReadOnlySet<string> Monitored, int Hidden);

    public async Task<Snapshot<IReadOnlyList<ServerStatus>>> ServersAsync() => (await Cached("servers", Short, LoadServersAsync)).Snapshot;

    /* Снимок и число скрытых — из одного опроса (два обращения к кешу могли бы попасть в разные) */
    public async Task<(Snapshot<IReadOnlyList<ServerStatus>> Snapshot, int Hidden)> ServersWithHiddenAsync()
    {
        var d = await Cached("servers", Short, LoadServersAsync);
        return (d.Snapshot, d.Hidden);
    }

    /* Какие серверы видит Prometheus — для GET /settings/servers («в мониторинге» / «нет») */
    public async Task<IReadOnlySet<string>> MonitoredAsync() => (await Cached("servers", Short, LoadServersAsync)).Monitored;

    /* Серверы, которые мониторинг видел за последний час (не кешируется: нужен свежий ответ для решения «удалить») */
    /* null — история за час неполна (Prometheus работает меньше часа или не сказал, сколько): решать по ней нельзя */
    public async Task<IReadOnlySet<string>?> SeenRecentlyAsync()
    {
        var r = await AskAsync(PromQueries.PrometheusUptime, PromQueries.SeenRecently);
        if (r[0].FirstOrDefault()?.Value is not > 3600) return null;
        return r[1].Where(x => x.Labels.ContainsKey("server")).Select(x => x.Labels["server"]).ToHashSet();
    }

    /* Список серверов поменяли (название, порядок, скрыт) — следующий запрос соберёт его заново, а не через 15 с */
    public void Invalidate()
    {
        foreach (var key in new[] { "servers", "services", "sites", "found-databases" })
            foreach (var language in new[] { Russian, English }) cache.Remove($"{key}|{language}");
        watches.Invalidate();
    }

    /* Сервер только что убрали: ещё минуту-другую Prometheus его помнит, и без этой отметки он сам вернулся бы в список */
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> removed = new();
    public void Forget(string code) { removed[code] = time.GetUtcNow() + TimeSpan.FromMinutes(6); Invalidate(); }
    public void Expect(string code) { removed.TryRemove(code, out _); Invalidate(); }
    bool IsRemoved(string code) => removed.TryGetValue(code, out var until) && until > time.GetUtcNow();

    /* Задание, в котором Prometheus уже опрашивает этот адрес (кроме целей самой Rynda); null - такого нет */
    public async Task<string?> JobOfAsync(string target) => (await Prom().QueryAsync(PromQueries.AllUp, CancellationToken.None))
        .Where(x => x.Labels.GetValueOrDefault("instance") == target && x.Labels.GetValueOrDefault("job") != OwnJobs.Node)
        .Select(x => x.Labels.GetValueOrDefault("job")).FirstOrDefault();

    /* Сколько серверов добавлять из мониторинга за раз и всего: ошибка в метках Prometheus (метка server с IP или
       случайным значением) не должна завалить список сотней «серверов» */
    public const int MaxAutoAdd = 5, MaxServers = 50;

    /* О сервере, который не попадает в список, журнал говорит один раз, а не каждые 15 с */
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> warned = new();

    async Task<ServersData> LoadServersAsync()
    {
        string[] queries = [PromQueries.Up, PromQueries.Cpu, PromQueries.Ram, PromQueries.Disk, PromQueries.Load,
            PromQueries.Boot, PromQueries.Swap, PromQueries.Temp, PromQueries.TempSensors, PromQueries.Cores];
        var results = await AskAsync(queries);
        var at = time.GetUtcNow();
        /* Обычно на сервер один ряд. Несколько (две цели с одним адресом и разными портами) - берётся худший: упавшая цель
           не прячется за живой */
        Dictionary<string, double?> ByServer(int i)
        {
            var rows = results[i].Where(r => r.Labels.ContainsKey("server")).ToList();
            if (rows.Count < results[i].Count) log.LogWarning("Ряды без метки server в запросе {Query} — пропущены", queries[i]);
            return rows.GroupBy(r => r.Labels["server"]).ToDictionary(g => g.Key, g => queries[i] == PromQueries.Up ? g.Min(r => r.Value) : g.Max(r => r.Value));
        }
        foreach (var i in Enumerable.Range(0, results.Length)) results[i] = results[i].Where(r => !IsRemoved(r.Labels.GetValueOrDefault("server", ""))).ToList();
        var (up, cpu, ram, disk, load, boot, swap, temp, sensors) = (ByServer(0), ByServer(1), ByServer(2), ByServer(3), ByServer(4),
            ByServer(5), ByServer(6), ByServer(7), ByServer(8));
        var cores = ByServer(9);

        /* Сервер есть в мониторинге, а в списке нет — добавить в конец списка (без названия: «задайте название»).
           Скрытый в список не возвращается: запись о нём есть */
        var known = await KnownServersAsync();
        var fresh = up.Keys.Where(n => known.All(k => k.Name != n) && ServerCodes.IsValid(n)).Order(StringComparer.Ordinal)
            .Take(Math.Max(0, Math.Min(MaxAutoAdd, MaxServers - known.Count))).ToList();
        var addFailed = fresh.Count > 0 && !await AddServersAsync(fresh);
        if (fresh.Count > 0 && !addFailed) known = await KnownServersAsync();

        /* Есть в мониторинге, но не в списке — почему, словами: такой сервер нельзя назвать или скрыть, об этом нужно
           сказать, а не показывать его как обычный */
        string? NotListed(string name)
        {
            if (known.Any(k => k.Name == name)) return null;
            string why;
            if (!ServerCodes.IsValid(name))
                why = Tr($"код в мониторинге не подходит для списка (метка server — строчные латинские буквы, цифры, точка, _ и -, до {ServerCodes.MaxLength} знаков): назвать или скрыть сервер нельзя, исправьте метку в Prometheus");
            else if (known.Count >= MaxServers)
                why = Tr($"в списке уже {MaxServers} серверов вместе со скрытыми — удалите записи серверов, которых больше нет в мониторинге, тогда этот добавится сам");
            else if (addFailed)
                return Tr("не записался в список (база не ответила) — повторится при следующем опросе");
            else
                return Tr("добавится в список при следующем опросе");
            /* В журнал — имя без управляющих символов и не длиннее 64 знаков; запоминаем не больше 200 имён */
            if (warned.Count < 200 && warned.TryAdd(name, 0))
                log.LogWarning("Сервер {Server} есть в мониторинге, но не попал в список: {Why}", ForLog(name), why);
            return why;
        }

        /* Серверы — все известные (не скрытые) и все, что видит Prometheus: известный, но пропавший из мониторинга,
           остаётся в списке с «нет данных мониторинга», а не исчезает молча */
        var hidden = known.Where(k => k.Hidden).Select(k => k.Name).ToHashSet();
        /* Только что добавленный сервер ждёт первых данных, пока не ответил: первый опрос node_exporter нередко идёт до его запуска */
        var justAdded = (await watches.GetAsync()).Where(w => w.Server is not null && at - w.CreatedAt < TimeSpan.FromMinutes(5)).Select(w => w.Server!).ToHashSet();
        var names = up.Keys.Concat(known.Where(k => !k.Hidden).Select(k => k.Name)).Where(n => !hidden.Contains(n)).Distinct();
        var list = names.Select(name =>
        {
            var k = known.FirstOrDefault(x => x.Name == name);
            var seen = up.TryGetValue(name, out var u);
            return (Sort: k?.Sort ?? int.MaxValue, Status: new ServerStatus(name, k?.Title ?? name, seen && u == 1,
                cpu.GetValueOrDefault(name), ram.GetValueOrDefault(name), disk.GetValueOrDefault(name),
                swap.GetValueOrDefault(name), load.GetValueOrDefault(name), temp.GetValueOrDefault(name),
                FromUnix(boot.GetValueOrDefault(name)), NoData: !seen, HasTempSensor: sensors.GetValueOrDefault(name) > 0,
                NeedsTitle: k?.NeedsTitle ?? false, NotListed: NotListed(name),
                Cores: cores.GetValueOrDefault(name) is double c and > 0 ? (int)c : null, Waiting: !(seen && u == 1) && justAdded.Contains(name)));
        }).OrderBy(x => x.Sort).ThenBy(x => x.Status.Id, StringComparer.Ordinal).Select(x => x.Status).ToList();
        return new ServersData(new Snapshot<IReadOnlyList<ServerStatus>>(at, list), up.Keys.ToHashSet(), hidden.Count);
    }

    /* Добавление — INSERT … ON CONFLICT: два одновременных запроса не добавят сервер дважды. Не вышло (база
       недоступна) — список всё равно показывается, сервер добавится при следующем опросе */
    async Task<bool> AddServersAsync(IReadOnlyList<string> names)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            foreach (var n in names)
                if (await db.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT INTO servers (name, title, sort, hidden, needs_title) SELECT {n}, {n}, COALESCE(MAX(sort), 0) + 1, false, true FROM servers ON CONFLICT (name) DO NOTHING") > 0)
                    log.LogInformation("Сервер {Server} появился в мониторинге — добавлен в список, нужно название", n);
            return true;
        }
        catch (System.Data.Common.DbException e)
        {
            log.LogWarning(e, "Не удалось добавить новые серверы {Servers} в список", string.Join(", ", names));
            return false;
        }
    }

    /* Ряд графика и окно, которое запрошено у Prometheus (по часам API) */
    public sealed record Series(IReadOnlyList<ChartPoint> Points, DateTimeOffset From, DateTimeOffset To);

    public async Task<Series?> SeriesAsync(string server, ChartMetric metric, ChartRange range)
    {
        if (!ServerCodes.IsValid(server) || (await ServersAsync()).Items.All(s => s.Id != server)) return null;
        return await Cached($"series:{server}:{metric}:{range}", Chart, async () =>
        {
            /* Целые секунды — как уходит в Prometheus (start/end): первая точка ряда не окажется раньше окна */
            var to = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
            var from = to - Charts.Length(range);
            var step = Charts.Step(range);
            var layout = await layouts.GetAsync();
            var query = PromQueries.Series(metric, server, step);
            if (layout.ServerLabel != "server")
            {
                /* Код сервера получен из метки (адреса) - в запросе нужно её настоящее значение. Сервера уже нет среди целей -
                   значение берётся из прошлого: сохранённая история о нём осталась */
                async Task<string?> RawAsync(string q) => (await Prom().QueryAsync(layout.Apply(q), CancellationToken.None))
                    .Where(x => layout.ServerOf(x.Labels) == server).Select(x => x.Labels[layout.ServerLabel]).FirstOrDefault();
                var raw = await RawAsync(PromQueries.Up) ?? await RawAsync(PromQueries.UpLastMonth);
                if (raw is null) return new Series([], from, to);
                query = query.Replace($"server=\"{server}\"", $"{layout.ServerLabel}=\"{PromLayout.Escape(raw)}\"", StringComparison.Ordinal);
            }
            var series = await Prom().QueryRangeAsync(layout.Apply(query), from, to, step, CancellationToken.None);
            return new Series(series.FirstOrDefault()?.Points.Where(p => p.Value is not null)
                .Select(p => new ChartPoint(p.At, p.Value!.Value)).ToList() ?? [], from, to);
        });
    }

    /* Ряд проверки самой Rynda: время ответа в миллисекундах или занятые соединения базы */
    public Task<Series> WatchSeriesAsync(string job, string instance, string metric, ChartRange range) => Cached($"watch:{job}:{instance}:{metric}:{range}", Chart, async () =>
    {
        var to = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
        var from = to - Charts.Length(range);
        var step = Charts.Step(range);
        var labels = $"{{job=\"{job}\",instance=\"{PromLayout.Escape(instance)}\"}}";
        var window = $"[{Math.Max(120, (int)step.TotalSeconds)}s]";
        /* Время - только удачных проверок: у неудачной это срок ожидания, а не скорость */
        var query = metric == "connections" ? $"max(max_over_time(rynda_database_connections{labels}{window}))"
            : $"max(avg_over_time((probe_duration_seconds{labels} and probe_success{labels} == 1){window[..^1]}:])) * 1000";
        var series = await Prom().QueryRangeAsync(query, from, to, step, CancellationToken.None);
        return new Series(series.FirstOrDefault()?.Points.Where(p => p.Value is not null).Select(p => new ChartPoint(p.At, p.Value!.Value)).ToList() ?? [], from, to);
    });

    /* Сервисы — цели Prometheus (кроме проверок blackbox — у них up означает сам экспортёр) и проверки SSH серверов.
       Скрытые серверы не показываются и здесь */
    public Task<Snapshot<IReadOnlyList<ServiceStatus>>> ServicesAsync() => Cached("services", Short, async () =>
    {
        var layout = await layouts.GetAsync();
        var r = await AskAsync(PromQueries.AllUp, PromQueries.SshUp, PromQueries.NodeTargets, PromQueries.SshTargets);
        var at = time.GetUtcNow();
        var known = await KnownServersAsync();
        var hidden = known.Where(k => k.Hidden).Select(k => k.Name).ToHashSet();
        string? Title(string? server) => server is null ? null : known.FirstOrDefault(k => k.Name == server)?.Title ?? server;

        /* Название, которое дал человек, важнее общего «SSH» или «Порт» */
        var own = (await watches.GetAsync()).Where(w => w.Kind is WatchKind.Port or WatchKind.Database).ToDictionary(w => (OwnJobs.Of(w.Kind), w.Target), w => w.Title);

        /* Хост агента мониторинга → сервер: по нему проверка SSH (у неё метки server нет) узнаёт свой сервер */
        var hostToServer = r[2].Where(x => x.Labels.ContainsKey("server") && x.Labels.ContainsKey("instance"))
            .GroupBy(x => Host(x.Labels["instance"])).ToDictionary(g => g.Key, g => g.First().Labels["server"]);

        var services = r[0]
            .Where(x => !layout.IsProbe(x.Labels.GetValueOrDefault("job", "")))
            .Select(x =>
            {
                var job = x.Labels.GetValueOrDefault("job", "?");
                var server = x.Labels.GetValueOrDefault("server");
                return new ServiceStatus(TargetIds.Service(job, server, x.Labels.GetValueOrDefault("instance", "")),
                    Join(names.Value.Service(job), Title(server)), job, server, x.Value == 1);
            })
            .Concat(SshProbes().Select(p =>
            {
                /* Сервер — из метки server проверки (если задана в Prometheus), иначе — по хосту агента мониторинга */
                var server = p.Server ?? hostToServer.GetValueOrDefault(Host(p.Instance));
                /* Имя хоста (не IP) показать можно — это публичное имя; IP — нет */
                var where = Title(server) ?? (IsIp(Host(p.Instance)) ? null : Host(p.Instance));
                return new ServiceStatus(TargetIds.Port(p.Job, server, p.Instance), own.TryGetValue((p.Job, p.Instance), out var named) ? Join(named, Title(server)) : Join(TargetIds.PortTitle(p.Job, p.Instance), where), p.Job, server, p.Up);
            }))
            .Where(s => s.Server is null || !hidden.Contains(s.Server))
            .OrderBy(s => s.Healthy).ThenBy(s => s.Title).ThenBy(s => s.Id).ToList();
        return new Snapshot<IReadOnlyList<ServiceStatus>>(at, services);

        /* Проверки SSH: по up проверки (есть цель) и по probe_success (есть результат); цель без результата — «нет данных».
           Один адрес в двух заданиях (порт и база) - это две проверки */
        IEnumerable<(string Job, string Instance, string? Server, bool? Up)> SshProbes()
        {
            static (string Job, string Instance) Key(PromSample x) => (x.Labels.GetValueOrDefault("job", "blackbox_ssh"), x.Labels["instance"]);
            var results = r[1].Where(x => x.Labels.ContainsKey("instance"))
                .GroupBy(Key).ToDictionary(g => g.Key, g => (Server: g.First().Labels.GetValueOrDefault("server"), Value: g.Min(x => x.Value)));
            var targets = r[3].Where(x => x.Labels.ContainsKey("instance")).GroupBy(Key).ToDictionary(g => g.Key, g => g.First().Labels.GetValueOrDefault("server"));
            foreach (var key in targets.Keys.Union(results.Keys))
            {
                var has = results.TryGetValue(key, out var res);
                yield return (key.Job, key.Instance, (has ? res.Server : null) ?? targets.GetValueOrDefault(key), has && res.Value is { } v ? v == 1 : null);
            }
        }
    });

    public Task<Snapshot<IReadOnlyList<SiteStatus>>> SitesAsync() => Cached("sites", Short, async () =>
    {
        var r = await AskAsync(PromQueries.SiteTargets, PromQueries.SiteUp, PromQueries.SiteTime, PromQueries.CertExpiry);
        var at = time.GetUtcNow();
        static Dictionary<string, double?> ByUrl(IReadOnlyList<PromSample> s) => s
            .Where(x => x.Labels.ContainsKey("instance")).GroupBy(x => x.Labels["instance"]).ToDictionary(g => g.Key, g => g.Min(x => x.Value));
        var (targets, up, seconds, cert) = (ByUrl(r[0]), ByUrl(r[1]), ByUrl(r[2]), ByUrl(r[3]));
        var own = (await watches.GetAsync()).Where(w => w.Kind == WatchKind.Site).ToDictionary(w => w.Target, w => w.Title);
        var sites = targets.Keys.Union(up.Keys).Select(url =>
        {
            bool? isUp = up.TryGetValue(url, out var u) && u is not null ? u == 1 : null;
            /* Время ответа — только у открывшегося сайта: у упавшего это время до таймаута, а не скорость */
            var ms = isUp == true && seconds.GetValueOrDefault(url) is { } sec ? Math.Round(sec * 1000) : (double?)null;
            return new SiteStatus(TargetIds.Site(url), own.GetValueOrDefault(url) ?? Pretty(url), isUp, ms, FromUnix(cert.GetValueOrDefault(url)));
        }).OrderBy(s => s.Healthy).ThenBy(s => s.Title).ToList();
        return new Snapshot<IReadOnlyList<SiteStatus>>(at, sites);
    });

    /* Сертификаты всех проверок blackbox — по сроку, ближайшие первыми */
    public Task<Snapshot<IReadOnlyList<(string Url, DateTimeOffset ExpiresAt)>>> CertsAsync() => Cached("certs", Short, async () =>
    {
        var r = await Prom().QueryAsync(PromQueries.CertExpiry, CancellationToken.None);
        var list = r.Where(x => x.Labels.ContainsKey("instance") && FromUnix(x.Value) is not null)
            .Select(x => (TargetIds.Site(x.Labels["instance"]), FromUnix(x.Value)!.Value)).OrderBy(x => x.Item2).ToList();
        return new Snapshot<IReadOnlyList<(string, DateTimeOffset)>>(time.GetUtcNow(), list);
    });

    static string ForLog(string s)
    {
        var clean = string.Concat(s.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator ? '?' : c));
        return clean.Length > 64 ? clean[..64] + "…" : clean;
    }

    /* Время из Prometheus (секунды Unix); мусорное значение — «нет», а не исключение на весь ответ */
    static DateTimeOffset? FromUnix(double? s) =>
        s is { } v && v > 0 && v < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)v) : null;

    static string Host(string instance)
    {
        var h = instance.Contains("://") && Uri.TryCreate(instance, UriKind.Absolute, out var u) ? u.Host : instance;
        var colon = h.LastIndexOf(':');
        return colon > 0 && !h.EndsWith(']') ? h[..colon] : h;
    }

    static bool IsIp(string host) => System.Net.IPAddress.TryParse(host, out _);

    static string Join(string what, string? where) => where is null ? what : $"{what} · {where}";

    /* https://example.org/ → example.org; https://example.org/shop/ → example.org/shop */
    static string Pretty(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host + u.AbsolutePath).TrimEnd('/') : url;
}

/* Понятные названия служб по имени задания Prometheus. Свои задаются в настройках: Names__Services__<начало имени>=Название.
   Нет нигде — показывается имя задания как есть */
public sealed class NamesOptions
{
    static (string Prefix, string Title)[] Known =>
    [
        ("node", Tr("Агент мониторинга")), ("caddy", Tr("Веб-сервер Caddy")), ("nginx", Tr("Веб-сервер nginx")), ("traefik", "Traefik"),
        ("postgres", "PostgreSQL"), ("mysql", "MySQL"), ("mariadb", "MariaDB"), ("redis", "Redis"), ("mongodb", "MongoDB"),
        ("rynda", "Rynda"), ("prometheus", "Prometheus"), ("alertmanager", "Alertmanager"), ("grafana", "Grafana"),
        ("remnawave", Tr("VPN-панель Remnawave")), ("wg-easy", "WireGuard"),
    ];

    public Dictionary<string, string> Services { get; set; } = [];

    /* Своё название важнее известного, длинное начало - важнее короткого */
    public string Service(string job) =>
        Services.Where(x => job.StartsWith(x.Key, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.Key.Length).Select(x => x.Value).FirstOrDefault()
        ?? Known.Where(x => job.StartsWith(x.Prefix, StringComparison.Ordinal)).Select(x => x.Title).FirstOrDefault() ?? job;
}

/* Номера служб и сайтов для приложения. По ним же событие оповещения находит свою строку в списке */
public static class TargetIds
{
    /* С кодом адреса: два экземпляра одного задания на одном сервере не склеятся */
    public static string Service(string job, string? server, string instance) => $"{job}/{server ?? "-"}/{Code(instance)}";
    /* Проверка снаружи: порт или база. Имя задания входит в код, чтобы один адрес в двух заданиях дал два номера; у blackbox_ssh код
       прежний - по нему приложения 1.x помнят историю */
    public static string Port(string job, string? server, string instance) =>
        $"{(job == OwnJobs.Database ? "db" : "ssh")}/{server ?? "-"}/{Code(job is "blackbox_ssh" or OwnJobs.Database ? instance : job + "|" + instance)}";

    /* Адрес проверки — без логина в адресе и без ?… (там мог бы оказаться токен) */
    public static string Site(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped) : url;

    public static bool IsSsh(string job, string instance) =>
        job.Contains("ssh", StringComparison.OrdinalIgnoreCase) || instance.EndsWith(":22", StringComparison.Ordinal);
    public static string PortTitle(string job, string instance) => IsSsh(job, instance) ? "SSH" : Tr("Порт");

    /* Короткий стабильный код вместо адреса — различать цели можно, увидеть адрес нельзя */
    static string Code(string instance) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(instance)))[..8];
}
