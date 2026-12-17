using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Watches;
using Rynda.Core;

namespace Rynda.Api.Metrics;

/* Как названы задания и метки в Prometheus этого человека. Запросы в PromQueries написаны под самые частые имена (метка
   server, задания node_…, blackbox_http, blackbox_ssh, prometheus); у кого названо иначе, Apply подставляет его имена.
   Серверы и сайты узнаются по самим показателям, а не по имени задания */
public sealed record PromLayout(string ServerLabel, IReadOnlyList<string> NodeJobs, IReadOnlyList<string> WebJobs,
    IReadOnlyList<string> PortJobs, string SelfJob)
{
    const string NodePattern = "node_.*", Web = "blackbox_http", Port = "blackbox_ssh", Self = "prometheus";

    public static readonly PromLayout Default = new("server", [], [Web], [Port], Self);

    public bool IsNode(string job) => job.StartsWith("node_", StringComparison.Ordinal) || NodeJobs.Contains(job, StringComparer.Ordinal);
    /* Задание с проверками снаружи: up у него - это сам проверяющий, а не цель */
    public bool IsProbe(string job) => job.StartsWith("blackbox", StringComparison.Ordinal) || job is OwnJobs.Site or OwnJobs.Port or OwnJobs.Database
        || WebJobs.Contains(job, StringComparer.Ordinal) || PortJobs.Contains(job, StringComparer.Ordinal);
    public bool IsWeb(string job) => job == OwnJobs.Site || WebJobs.Contains(job, StringComparer.Ordinal);
    public bool IsPort(string job) => IsProbe(job) && !IsWeb(job);

    /* Проверки самой Rynda попадают в запросы сразу, как только их добавили: не дожидаясь, пока их заметят в Prometheus */
    public PromLayout With(IEnumerable<WatchKind> own)
    {
        var kinds = own.ToHashSet();
        return this with
        {
            WebJobs = kinds.Contains(WatchKind.Site) && !WebJobs.Contains(OwnJobs.Site) ? [.. WebJobs, OwnJobs.Site] : WebJobs,
            PortJobs = [.. PortJobs, .. new[] { WatchKind.Port, WatchKind.Database }.Where(kinds.Contains).Select(OwnJobs.Of).Where(j => !PortJobs.Contains(j))],
        };
    }

    public string Apply(string promql)
    {
        var q = promql;
        if (NodeJobs.Count > 0) q = q.Replace($"job=~\"{NodePattern}\"", $"job=~\"{NodePattern}|{Any(NodeJobs)}\"", StringComparison.Ordinal);
        q = Jobs(q, Web, WebJobs);
        q = Jobs(q, Port, PortJobs);
        if (SelfJob != Self) q = q.Replace($"job=\"{Self}\"", $"job=\"{Escape(SelfJob)}\"", StringComparison.Ordinal);
        if (ServerLabel != "server")
            q = q.Replace("by (server)", $"by ({ServerLabel})", StringComparison.Ordinal)
                .Replace("by (job, instance, server)", ServerLabel == "instance" ? "by (job, instance)" : $"by (job, instance, {ServerLabel})", StringComparison.Ordinal);
        return q;
    }

    static string Jobs(string q, string usual, IReadOnlyList<string> jobs) => jobs is [var one] && one == usual ? q
        : q.Replace($"job=\"{usual}\"", $"job=~\"{Any(jobs.Count > 0 ? jobs : [usual])}\"", StringComparison.Ordinal);

    static string Any(IEnumerable<string> jobs) => string.Join('|', jobs.Select(j => Escape(System.Text.RegularExpressions.Regex.Escape(j))));
    /* Строка в кавычках PromQL */
    public static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /* Код сервера из меток ряда: метка server как есть, а адрес или имя узла приводится к виду кода */
    public string? ServerOf(IReadOnlyDictionary<string, string> labels)
    {
        if (!labels.TryGetValue(ServerLabel, out var raw) || raw.Length == 0) return null;
        return ServerLabel == "server" ? raw : ServerCodes.From(raw);
    }

    /* Дальше по коду сервер - всегда в метке server */
    public IReadOnlyList<PromSample> Name(IReadOnlyList<PromSample> rows) => ServerLabel == "server" ? rows : rows.Select(r =>
        ServerOf(r.Labels) is { } code ? r with { Labels = new Dictionary<string, string>(r.Labels) { ["server"] = code } } : r).ToList();
}

/* Узнаёт раскладку у самого Prometheus и помнит её десять минут. Не ответил - служит прежняя; прежней нет - ошибка
   «мониторинг недоступен»: с чужими именами половина служб и сайтов молча пропала бы из ответа */
public sealed class PromLayouts(IHttpClientFactory http, IOptions<PrometheusOptions> options, IMemoryCache cache, ILogger<PromLayouts> log, WatchList? watches = null)
{
    /* Сейчас или за неделю (по точке в час - это дёшево): сервер или проверяющий могли давно упасть */
    static string Seen(string series) => $"group by (job) ({series} or last_over_time({series}[7d:1h]))";
    internal static readonly string Nodes = Seen("node_uname_info");
    internal static readonly string NodesWithServer = Seen("""node_uname_info{server!=""}""");
    internal static readonly string WebProbes = Seen("probe_http_status_code");
    internal static readonly string AllProbes = Seen("probe_success");
    internal const string Selfs = "group by (job) (prometheus_build_info)";

    readonly Lock gate = new();
    Task<PromLayout>? asking;
    PromLayout? last;

    public async Task<PromLayout> GetAsync()
    {
        var layout = await FoundAsync();
        return watches is null ? layout : layout.With((await watches.GetAsync()).Select(w => w.Kind));
    }

    Task<PromLayout> FoundAsync()
    {
        if (cache.TryGetValue(nameof(PromLayouts), out PromLayout? known) && known is not null) return Task.FromResult(known);
        /* Один вопрос на всех, кто ждёт: иначе при молчащем Prometheus каждый ждал бы свой таймаут по очереди */
        lock (gate)
        {
            if (cache.TryGetValue(nameof(PromLayouts), out known) && known is not null) return Task.FromResult(known);
            return asking is { IsCompleted: false } ? asking : asking = LoadAsync();
        }
    }

    async Task<PromLayout> LoadAsync()
    {
        try
        {
            last = await AskAsync();
            return cache.Set(nameof(PromLayouts), last, TimeSpan.FromMinutes(10));
        }
        catch (PrometheusUnavailableException e) when (last is not null)
        {
            log.LogWarning("Имена заданий Prometheus не узнали ({Message}), служат прежние", e.Message);
            return cache.Set(nameof(PromLayouts), last, TimeSpan.FromMinutes(1));
        }
    }

    async Task<PromLayout> AskAsync()
    {
        var prom = new PrometheusClient(http.CreateClient(MetricsService.HttpClientName), options);
        var r = await Task.WhenAll(new[] { Nodes, NodesWithServer, WebProbes, AllProbes, Selfs }.Select(q => prom.QueryAsync(q, CancellationToken.None)));
        var jobs = r.Select(rows => rows.Select(x => x.Labels.GetValueOrDefault("job", "")).Where(j => j.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()).ToArray();
        /* Известные имена не забываются: цели задания могли пропасть надолго, а упавшим оно от этого быть не перестало */
        string[] Known(IReadOnlyList<string>? before, IEnumerable<string> now) =>
            (before ?? []).Union(now, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var web = Known(last?.WebJobs, jobs[2]);
        var port = Known(last?.PortJobs, jobs[3]).Except(web, StringComparer.Ordinal).ToArray();
        return new PromLayout(options.Value.ServerLabel ?? (jobs[0].Length == 0 ? last?.ServerLabel ?? "server" : jobs[1].Length > 0 ? "server" : "instance"),
            Known(last?.NodeJobs, jobs[0].Where(j => !j.StartsWith("node_", StringComparison.Ordinal))),
            web.Length > 0 ? web : PromLayout.Default.WebJobs, port.Length > 0 ? port : PromLayout.Default.PortJobs,
            jobs[4].Length == 0 ? last?.SelfJob ?? "prometheus" : jobs[4].Contains("prometheus") ? "prometheus" : jobs[4][0]);
    }
}
