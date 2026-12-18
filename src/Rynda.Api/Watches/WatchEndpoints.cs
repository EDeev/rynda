using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Data;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Для приложения - /watches (список, проверка, добавление, правка, удаление, выгрузка). Для Prometheus - /prometheus/targets
   (HTTP service discovery, по токену) и /prometheus/probe/{id} (результат одной проверки) */
public static class WatchEndpoints
{
    public const string TargetsPath = "/rynda/api/prometheus/targets";

    public static void Map(RouteGroupBuilder api)
    {
        var watches = api.MapGroup("/watches");
        watches.MapGet("", (WatchService s, CancellationToken ct) => Run(async () => Results.Ok(await s.ReadAsync(ct))));
        watches.MapPost("/check", (CheckRequest body, WatchService s, CancellationToken ct) => Run(async () => Results.Ok(await s.CheckAsync(body, ct))));
        watches.MapPost("", (NewWatch body, WatchService s, CancellationToken ct) => Run(async () =>
            await s.AddAsync(body, ct) is var (entry, created) && created ? Results.Created($"/rynda/api/watches/{entry.Id}", entry) : Results.Ok(entry)));
        watches.MapPatch("/{id:guid}", (Guid id, EditWatch body, WatchService s, CancellationToken ct) => Run(async () => Results.Ok(await s.EditAsync(id, body, ct))));
        watches.MapDelete("/{id:guid}", (Guid id, long? version, WatchService s, CancellationToken ct) => Run(async () =>
        {
            await s.RemoveAsync(id, version ?? throw WatchException.Bad(Tr("Укажите версию записи.")), ct);
            return Results.NoContent();
        }));
        watches.MapGet("/source", (string? target, WatchService s) => Run(async () => Results.Ok(await s.SourceAsync(target))));
        watches.MapGet("/{id:guid}/series", (Guid id, string? metric, string? range, MetricsService m, WatchList list, WatchService s, CancellationToken ct) => SeriesAsync(id, metric, range, m, list, s, ct));
        watches.MapGet("/export", (WatchService s, CancellationToken ct) => Run(async () => Results.Text(await s.ExportAsync(ct), "application/yaml", Encoding.UTF8)));
        api.MapGet("/settings/prometheus", InfoAsync);

        /* Prometheus приходит без входа устройства: список целей - по своему токену, проверка - по номеру записи, который
           известен только из этого списка. Токен в цели не кладём: его увидели бы службы на чужих серверах */
        api.MapGet("/prometheus/targets", TargetsAsync).AllowAnonymous();
        api.MapGet("/prometheus/probe/{id:guid}", ProbeAsync).AllowAnonymous();
        /* Приходил ли Prometheus с этим токеном - спрашивает мастер установки */
        api.MapGet("/prometheus/seen", async (HttpContext http, PrometheusAccess access, WatchList list, CancellationToken ct) =>
            await access.AllowedAsync(http.Request.Headers.Authorization, ct) is { } token ? Results.Ok(new { connected = list.Connected == true && list.AskedWith == token }) : Results.Unauthorized()).AllowAnonymous();
    }

    static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (WatchException e) { return e.Result; }
    }

    static async Task<IResult> InfoAsync(MetricsService metrics, WatchList list, IOptions<PrometheusOptions> options, CancellationToken ct)
    {
        var url = new Uri(options.Value.Url);
        var (ok, servers, sites) = (true, 0, 0);
        try
        {
            servers = (await metrics.ServersAsync()).Items.Count(s => !s.NoData);
            sites = (await metrics.SitesAsync()).Items.Count;
        }
        catch (PrometheusUnavailableException) { ok = false; }
        return Results.Ok(new PrometheusInfo(url.Host, url.IsLoopback, ok, servers, sites, list.Connected, list.AskedAt));
    }

    /* Ряд для страницы базы: время ответа (мс) или соединения */
    static async Task<IResult> SeriesAsync(Guid id, string? metric, string? range, MetricsService metrics, WatchList list, WatchService service, CancellationToken ct)
    {
        if (!Charts.TryParse(range ?? "24h", out ChartRange r)) return Problems.BadRequest(Tr("range - 1h, 24h, 7d или 30d."));
        if ((metric ?? "time") is not ("time" or "connections")) return Problems.BadRequest(Tr("metric - time или connections."));
        if ((await list.GetAsync(ct)).FirstOrDefault(w => w.Id == id && w.Kind != WatchKind.Server) is not { } w)
        {
            if (await service.FoundAsync(id) is not { } found) return WatchException.NotFound().Result;
            /* Время ответа экспортёр не меряет: ряд пустой, приложение этот график у найденной базы не показывает */
            var points = metric == "connections" ? await metrics.FoundSeriesAsync(found, r) : null;
            var (from, to) = points is null ? (DateTimeOffset.UtcNow - Charts.Length(r), DateTimeOffset.UtcNow) : (points.From, points.To);
            return Results.Ok(new SeriesResponse(found.Title, metric ?? "time", range ?? "24h", (int)Charts.Step(r).TotalSeconds, points?.Points ?? [], from, to));
        }
        var series = await metrics.WatchSeriesAsync(OwnJobs.Of(w.Kind), w.Target, metric ?? "time", r);
        return Results.Ok(new SeriesResponse(w.Title, metric ?? "time", range ?? "24h", (int)Charts.Step(r).TotalSeconds, series.Points, series.From, series.To));
    }

    // ---------- Prometheus ----------

    sealed record TargetGroup(IReadOnlyList<string> Targets, IReadOnlyDictionary<string, string> Labels);

    static async Task<IResult> TargetsAsync(HttpContext http, PrometheusAccess access, WatchList list, PromLayouts layouts, CancellationToken ct)
    {
        if (await access.AllowedAsync(http.Request.Headers.Authorization, ct) is not { } token)
            return Problems.Of(401, "prometheus_token", Tr("Нужен токен"), Tr("Возьмите блок для prometheus.yml командой sudo rynda-setup prometheus."));
        var items = await list.GetAsync(ct);
        /* Без серверов раскладка не нужна: пустая установка отвечает, даже если сам Prometheus ещё не готов отвечать нам */
        var label = items.Any(w => w.Kind == WatchKind.Server) ? (await layouts.GetAsync()).ServerLabel : "server";
        list.Asked(token);
        var secure = http.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() is { Length: > 0 } proto ? proto == "https" : http.Request.IsHttps;
        /* Посредник может подменять Host на внутреннее имя (у владельца SPB шлёт на dorm Host: rynda-dorm), а адрес нужен тот,
           по которому пришёл Prometheus. В цепочке посредников первый адрес - тот, что видел он */
        var host = http.Request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim() is { Length: > 0 } forwarded
            ? HostString.FromUriComponent(forwarded) : http.Request.Host;
        var self = host.Port is not null ? host.Value! : $"{host.Value}:{(secure ? 443 : 80)}";
        return Results.Json(items.Select(w => Group(w, self, secure ? "https" : "http", label)), JsonSerializerOptions.Web);
    }

    static TargetGroup Group(Watch w, string self, string scheme, string serverLabel)
    {
        var labels = new Dictionary<string, string> { ["job"] = OwnJobs.Of(w.Kind), ["instance"] = w.Target };
        /* Показатели сервера - вдвое чаще: загрузка процессора считается по двум минутам, и на них должно прийтись несколько точек */
        var every = w.EverySeconds ?? (w.Kind == WatchKind.Server ? WatchOptions.DefaultEvery / 2 : WatchOptions.DefaultEvery);
        labels["__scrape_interval__"] = every.ToString(CultureInfo.InvariantCulture) + "s";
        labels["__scrape_timeout__"] = Math.Min(every, 12).ToString(CultureInfo.InvariantCulture) + "s";
        if (w.Kind == WatchKind.Server)
        {
            if (serverLabel != "instance") labels[serverLabel] = w.Server!;
            labels["__scheme__"] = "http";
            return new([w.Target], labels);
        }
        labels["__scheme__"] = scheme;
        labels["__metrics_path__"] = $"/rynda/api/prometheus/probe/{w.Id}";
        return new([self], labels);
    }

    /* Одна и та же запись не проверяется дважды подряд: второй Prometheus или частые запросы по номеру не нагружают чужой сайт */
    static readonly ConcurrentDictionary<Guid, (long Until, string Key, Task<ProbeResult> Result)> Recent = new();
    static readonly SemaphoreSlim Slots = new(64);

    static async Task<IResult> ProbeAsync(Guid id, HttpContext http, WatchList list, WatchRunner runner, TimeProvider time, CancellationToken ct)
    {
        var w = (await list.GetAsync(ct)).FirstOrDefault(x => x.Id == id && x.Kind != WatchKind.Server);
        if (w is null) return Results.NotFound();
        var limit = double.TryParse(http.Request.Headers["X-Prometheus-Scrape-Timeout-Seconds"], NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 1
            ? Math.Min(s - 0.5, Prober.Timeout.TotalSeconds) : Prober.Timeout.TotalSeconds;
        var key = $"{w.Target}|{w.Version}|{w.Status}|{w.Word}";
        var now = Environment.TickCount64;
        if (Recent.Count > 2 * WatchService.MaxWatches) Recent.Clear();
        var run = Recent.AddOrUpdate(id, _ => (now + 5000, key, Probe()), (_, old) => old.Until > now && old.Key == key ? old : (now + 5000, key, Probe()));
        var r = await run.Result.WaitAsync(ct);
        var at = time.GetUtcNow();
        list.Report(id, () => WatchService.StateOf(r, at));
        return Results.Text(Metrics(w, r), "text/plain; version=0.0.4", Encoding.UTF8);

        async Task<ProbeResult> Probe()
        {
            await Slots.WaitAsync();
            try { return await runner.RunAsync(w, TimeSpan.FromSeconds(limit)); }
            finally { Slots.Release(); }
        }
    }

    /* Имена - как у blackbox_exporter: готовые правила алертов, графики и панели работают без переделки */
    static string Metrics(Watch w, ProbeResult r)
    {
        var b = new StringBuilder();
        void Gauge(string name, double value) => b.Append("# TYPE ").Append(name).Append(" gauge\n").Append(name).Append(' ')
            .Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        Gauge("probe_success", r.Up ? 1 : 0);
        Gauge("probe_duration_seconds", r.Seconds);
        if (w.Kind == WatchKind.Site)
        {
            Gauge("probe_http_status_code", r.Status ?? 0);
            if (r.CertExpiresAt is { } cert) Gauge("probe_ssl_earliest_cert_expiry", cert.ToUnixTimeSeconds());
        }
        if (w.Kind == WatchKind.Database)
        {
            if (r.Database is { } d)
            {
                if (d.Connections is { } c) Gauge("rynda_database_connections", c);
                if (d.MaxConnections is { } m) Gauge("rynda_database_connections_max", m);
                if (d.SizeBytes is { } size) Gauge("rynda_database_size_bytes", size);
                if (d.LagSeconds is { } lag) Gauge("rynda_database_replication_lag_seconds", lag);
                if (d.Replicating is { } running) Gauge("rynda_database_replication_running", running ? 1 : 0);
            }
            /* Порог - показателем: одно правило алерта на все базы, а у каждой своя граница. 0 - не предупреждать: ряда нет */
            if ((w.DbWarnPercent ?? DatabaseOptions.DefaultWarn) is > 0 and var warn) Gauge("rynda_database_connections_warn_ratio", warn / 100.0);
        }
        return b.ToString();
    }
}

/* Токен, с которым Prometheus приходит за списком целей. В базе - только отпечаток; новый блок - новый токен */
public sealed class PrometheusAccess(IServiceScopeFactory scopes, TimeProvider time)
{
    const string Key = "prometheus.token";
    (DateTimeOffset At, string? Hash)? known;

    /* Отпечаток подошедшего токена; null - не подошёл */
    public async Task<string?> AllowedAsync(string? header, CancellationToken ct)
    {
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var now = time.GetUtcNow();
        if (known is not { } k || now - k.At > TimeSpan.FromSeconds(30))
        {
            using var scope = scopes.CreateScope();
            var value = await scope.ServiceProvider.GetRequiredService<RyndaDb>().AuthSecrets.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(ct);
            known = k = (now, value is null ? null : JsonDocument.Parse(value).RootElement.GetProperty("hash").GetString());
        }
        return k.Hash is { } hash && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), SHA256.HashData(Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim()))) ? hash : null;
    }

    /* rynda-api prometheus-config [адрес]: новый токен и готовый блок для prometheus.yml */
    public static async Task<int> PrintAsync(IServiceProvider services, string? address, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        address ??= "http://127.0.0.1:8791";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
        {
            error.WriteLine(Tr("Адрес Rynda - с http или https, так, как его видит Prometheus. Например: rynda-api prometheus-config https://rynda.example.org"));
            return 2;
        }
        var token = await NewTokenAsync(services, ct);
        output.WriteLine(Tr("# Вставьте в prometheus.yml, в раздел scrape_configs, и перечитайте настройки Prometheus.\n# Прежний такой блок, если был, уберите: его токен больше не действует."));
        output.WriteLine(Job(u.GetLeftPart(UriPartial.Authority), token));
        return 0;
    }

    /* Задание для scrape_configs. type указан явно: Prometheus старше 2.50 сам его здесь не подставляет. certificate - файл с сертификатом Rynda у Prometheus на другом сервере, если он свой, без домена */
    public static string Job(string address, string token, string? certificate = null)
    {
        var tls = certificate is null ? "" : $"\n    tls_config:\n      ca_file: {certificate}";
        return $"""
              - job_name: rynda{tls}
                http_sd_configs:
                  - url: {address}{WatchEndpoints.TargetsPath}
                    refresh_interval: 30s{tls.Replace("\n    ", "\n        ", StringComparison.Ordinal)}
                    authorization:
                      type: Bearer
                      credentials: {token}
            """;
    }

    /* Новый токен; прежний сразу перестаёт действовать */
    public static async Task<string> NewTokenAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var value = JsonSerializer.Serialize(new { hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))) });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth_secrets (key, value, updated_at) VALUES ({Key}, {value}::jsonb, now())
            ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()
            """, ct);
        return token;
    }
}
