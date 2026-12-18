using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Rynda.Core;

namespace Rynda.Api.Metrics;

/* База, которую Rynda нашла в Prometheus по экспортёру: вид, задание и адрес экспортёра, сервер, название и состояние.
   ServerMatch - отбор по метке сервера так, как она названа в Prometheus (",server=\"dorm\""): у двух серверов может быть
   экспортёр с одинаковыми заданием и адресом (localhost:9187), и их ряды не должны смешиваться */
public sealed record FoundDatabase(Guid Id, DatabaseType Type, string Job, string Instance, string? Server, string Title, WatchState? State,
    string ServerMatch = "");

/* Показатели экспортёров баз, сведённые к одному виду. Имена - как у самых распространённых экспортёров: postgres_exporter,
   mysqld_exporter и redis_exporter. $SEL - место для отбора по заданию и адресу (для графика одной базы), в списке пусто */
static class ExporterQueries
{
    public const string Sel = "$SEL";
    const string By = "by (job, instance, server)";

    /* Version - ряд, у которого версия в метке; IsReplica - у PostgreSQL отставание есть и у главной базы, оно там всегда 0 */
    public sealed record Kind(DatabaseType Type, string Up, string Connections, string Max, string? Size, string? Lag, string? Replicating,
        string VersionMetric, string VersionLabel, string? IsReplica = null);

    public static readonly Kind[] All =
    [
        new(DatabaseType.PostgreSql, "pg_up", $"sum {By} (pg_stat_database_numbackends{Sel})", $"max {By} (pg_settings_max_connections{Sel})",
            $"sum {By} (pg_database_size_bytes{Sel})", $"max {By} (pg_replication_lag_seconds{Sel})", null, "pg_static", "short_version",
            $"max {By} (pg_replication_is_replica{Sel})"),
        /* Отставание и потоки репликации у mysqld_exporter есть только у реплики */
        new(DatabaseType.MySql, "mysql_up", $"max {By} (mysql_global_status_threads_connected{Sel})", $"max {By} (mysql_global_variables_max_connections{Sel})",
            null, $"max {By} (mysql_slave_status_seconds_behind_master{Sel})",
            $"min {By} (mysql_slave_status_slave_io_running{Sel} * mysql_slave_status_slave_sql_running{Sel})", "mysql_version_info", "version"),
        /* Связь с главной (master_link_up) - тоже только у реплики. Размер у Redis - занятая память */
        new(DatabaseType.Redis, "redis_up", $"max {By} (redis_connected_clients{Sel})", $"max {By} (redis_config_maxclients{Sel})",
            $"max {By} (redis_memory_used_bytes{Sel})", null, $"min {By} (redis_master_link_up{Sel})", "redis_instance_info", "redis_version"),
    ];

    public static string For(string query, string? job = null, string? instance = null, string serverMatch = "") => query.Replace(Sel,
        job is null ? "" : $"{{job=\"{PromLayout.Escape(job)}\",instance=\"{PromLayout.Escape(instance!)}\"{serverMatch}}}", StringComparison.Ordinal);
}

public sealed partial class MetricsService
{
    /* Базы, найденные по экспортёрам. Экспортёр был за последние сутки - база видна, даже если он сейчас упал: пропасть
       из списка в момент сбоя она не должна. Базы скрытых серверов не показываются, как и их службы */
    public Task<Snapshot<IReadOnlyList<FoundDatabase>>> FoundDatabasesAsync() => Cached("found-databases", Short, async () =>
        lastFound = await LoadFoundAsync());

    /* Последний удачный список: Prometheus не ответил или отвечает медленно - базы не пропадают, только без состояния */
    volatile Snapshot<IReadOnlyList<FoundDatabase>>? lastFound;
    public Snapshot<IReadOnlyList<FoundDatabase>>? LastFound => lastFound;

    async Task<Snapshot<IReadOnlyList<FoundDatabase>>> LoadFoundAsync()
    {
        var at = time.GetUtcNow();
        var kinds = ExporterQueries.All;
        var layout = await layouts.GetAsync();
        var seen = await AskAsync(kinds.Select(k => $"group by (job, instance, server) (last_over_time({k.Up}[1d]))").ToArray());
        var known = await KnownServersAsync();
        var hidden = known.Where(k => k.Hidden).Select(k => k.Name).ToHashSet();
        /* Виды баз - параллельно: ответ /watches ждёт этот список */
        var parts = await Task.WhenAll(kinds.Zip(seen).Select(async pair =>
        {
            var (k, rows) = pair;
            var found = new List<FoundDatabase>();
            var bases = rows.Where(r => r.Labels.ContainsKey("job") && r.Labels.ContainsKey("instance") && !(r.Labels.TryGetValue("server", out var s) && hidden.Contains(s))).ToList();
            if (bases.Count == 0) return found;
            string Q(string query) => ExporterQueries.For(query);
            var names = new[] { $"max by (job, instance, server) ({k.Up})", Q(k.Connections), Q(k.Max), k.Size is null ? null : Q(k.Size), k.Lag is null ? null : Q(k.Lag),
                k.Replicating is null ? null : Q(k.Replicating), k.IsReplica is null ? null : Q(k.IsReplica),
                $"group by (job, instance, {(layout.ServerLabel == "instance" ? "" : layout.ServerLabel + ", ")}{k.VersionLabel}) ({k.VersionMetric})" };
            var asked = await AskAsync(names.Where(q => q is not null).Select(q => q!).ToArray());
            var answers = new Dictionary<string, IReadOnlyList<PromSample>>();
            var n = 0;
            foreach (var q in names) if (q is not null) answers[q] = asked[n++];
            /* Ряд той же базы: задание, адрес и сервер. Нет метки сервера - это тоже сервер, пустой: такой ряд не подходит базе dorm */
            bool Same(PromSample x, string job, string instance, string? server) => x.Labels.GetValueOrDefault("job") == job
                && x.Labels.GetValueOrDefault("instance") == instance && x.Labels.GetValueOrDefault("server", "") == (server ?? "");
            double? Value(string? query, string job, string instance, string? server) => query is not null && answers.TryGetValue(query, out var a)
                ? a.FirstOrDefault(x => Same(x, job, instance, server))?.Value : null;
            string? Label(string query, string label, string job, string instance, string? server) => answers[query]
                .FirstOrDefault(x => Same(x, job, instance, server))?.Labels.GetValueOrDefault(label);

            foreach (var row in bases)
            {
                var (job, instance) = (row.Labels["job"], row.Labels["instance"]);
                var server = row.Labels.GetValueOrDefault("server") is { Length: > 0 } code ? code : null;
                var up = Value(names[0], job, instance, server);
                var replica = k.IsReplica is null || Value(Q(k.IsReplica), job, instance, server) == 1;
                var replicating = Value(k.Replicating is null ? null : Q(k.Replicating), job, instance, server);
                var version = Label(names[^1]!, k.VersionLabel, job, instance, server) is { Length: > 0 } v ? DatabaseKind.Of(k.Type).Short + " " + ShortVersion(v) : null;
                var state = new DatabaseState(Int(Value(Q(k.Connections), job, instance, server)), Int(Value(Q(k.Max), job, instance, server)),
                    Value(k.Size is null ? null : Q(k.Size), job, instance, server) is { } size ? (long)size : null,
                    replica ? Value(k.Lag is null ? null : Q(k.Lag), job, instance, server) : null, version, Replicating: replicating is null ? null : replicating == 1);
                var problem = up switch
                {
                    1 => null,
                    null => Tr($"Экспортёр {job} не отвечает Prometheus, состояние базы неизвестно."),
                    _ => Tr($"Экспортёр {job} работает, но не может подключиться к базе."),
                };
                var where = server is null ? Host(instance) : known.FirstOrDefault(s => s.Name == server)?.Title ?? server;
                /* Для графика - та же метка сервера, что в Prometheus, а у базы без неё - отбор рядов без метки: иначе в график попали бы
                   соседи с тем же адресом. При метке instance адрес и так свой */
                var match = layout.ServerLabel == "instance" ? ""
                    : $",{layout.ServerLabel}=\"{PromLayout.Escape(row.Labels.GetValueOrDefault(layout.ServerLabel, ""))}\"";
                found.Add(new(FoundId(job, instance, server), k.Type, job, instance, server, Join(DatabaseKind.Of(k.Type).Short, where),
                    new WatchState(up == 1, null, problem, at, state), match));
            }
            return found;
        }));
        return new Snapshot<IReadOnlyList<FoundDatabase>>(at, parts.SelectMany(p => p).ToList());
    }

    /* Занятые соединения найденной базы за период: так же, как у баз, которые проверяет сама Rynda */
    public Task<Series> FoundSeriesAsync(FoundDatabase d, ChartRange range) => Cached($"found:{d.Id}:{range}", Chart, async () =>
    {
        var to = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
        var from = to - Charts.Length(range);
        var step = Charts.Step(range);
        var window = $"{Math.Max(120, (int)step.TotalSeconds)}s";
        var kind = ExporterQueries.All.First(k => k.Type == d.Type);
        var query = $"max(max_over_time(({ExporterQueries.For(kind.Connections, d.Job, d.Instance, d.ServerMatch)})[{window}:]))";
        var series = await Prom().QueryRangeAsync((await layouts.GetAsync()).Apply(query), from, to, step, CancellationToken.None);
        return new Series(series.FirstOrDefault()?.Points.Where(p => p.Value is not null).Select(p => new ChartPoint(p.At, p.Value!.Value)).ToList() ?? [], from, to);
    });

    /* Номер записи постоянный: из задания и адреса экспортёра. Приложение по нему открывает страницу и просит график */
    public static Guid FoundId(string job, string instance, string? server) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("rynda-found-database\n" + job + "\n" + instance + "\n" + server)).AsSpan(0, 16));

    static int? Int(double? v) => v is { } d && !double.IsNaN(d) && d is >= 0 and <= int.MaxValue ? (int)d : null;

    /* postgres_exporter пишет 18.6.0 - показываем 18.6, как сама Rynda */
    static string ShortVersion(string v) => v.Split('.') is [var a, var b, "0"] ? $"{a}.{b}" : v;
}
