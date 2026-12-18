using System.Text.Json;
using Rynda.Core;

namespace Rynda.Client;

/* Что нужно собрать в снимок: каждая часть — ответ источника и причина, если связи не было. Окно берёт их из IRyndaData,
   командная строка — из своих источников; сборка одна на обоих */
public sealed record SnapshotSources(
    Func<CancellationToken, Task<(Fetched<ServersResponse> Data, string? Reason)>> Servers,
    Func<CancellationToken, Task<(Fetched<AlertsResponse> Data, string? Reason)>> Alerts,
    Func<CancellationToken, Task<(Fetched<ServicesResponse> Data, string? Reason)>> Services,
    Func<CancellationToken, Task<(Fetched<IReadOnlyList<CertInfo>> Data, string? Reason)>> Certs,
    Func<CancellationToken, Task<(Fetched<CatalogResponse> Data, string? Reason)>> Catalog,
    Func<CancellationToken, Task<(Fetched<AlertHistoryResponse> Data, string? Reason)>> AlertHistory,
    Func<CancellationToken, Task<(Fetched<AlertRulesResponse> Data, string? Reason)>> AlertRules,
    Func<CancellationToken, Task<(Fetched<IncidentsResponse> Data, string? Reason)>> Incidents,
    Func<string, ChartMetric, ChartRange, CancellationToken, Task<Fetched<SeriesResponse>>> Series)
{
    /* То, за чем следит сама Rynda, и графики баз; сервер старше 2.0 этого не знает - тогда null */
    public Func<CancellationToken, Task<(Fetched<WatchesResponse> Data, string? Reason)>>? Watches { get; init; }
    public Func<Guid, string, ChartRange, CancellationToken, Task<Fetched<SeriesResponse>>>? WatchSeries { get; init; }
}

/* Собирает файлы снимка в формате docs/design/karman/data и пишет архив .rynda */
public sealed class SnapshotBuilder(SnapshotManifest baseManifest)
{
    static readonly JsonSerializerOptions Json = new(ApiClient.Json)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly ChartMetric[] Metrics = [ChartMetric.Cpu, ChartMetric.Ram, ChartMetric.Disk, ChartMetric.Load];

    readonly Dictionary<string, string> entries = [];
    readonly Dictionary<(string Server, ChartMetric Metric), Fetched<SeriesResponse>> series = [];
    (Fetched<ServersResponse> Data, string? Reason)? servers;
    (Fetched<AlertsResponse> Data, string? Reason)? alerts;

    readonly List<SnapshotMissing> missing = [];

    /* Манифест с перечнем того, что не загрузилось (null — всё на месте) */
    public SnapshotManifest Manifest => baseManifest with { Missing = missing.Count == 0 ? null : missing.ToList() };

    public IReadOnlyList<SnapshotMissing> Missing => missing;

    public void AddMissing(string part, string reason) => missing.Add(new SnapshotMissing(part, reason));

    /* Откуда обязательные части: свежие из API или сохранённые на устройстве (null — части ещё нет) */
    public DataOrigin? ServersOrigin => servers?.Data.Origin;
    public DataOrigin? AlertsOrigin => alerts?.Data.Origin;

    public void Servers(Fetched<ServersResponse> data, string? reason) => servers = (data, reason);
    public void Alerts(Fetched<AlertsResponse> data, string? reason) => alerts = (data, reason);
    public void Services(Fetched<ServicesResponse> data, string? reason) => Put("services", data, reason);
    public void Certs(Fetched<IReadOnlyList<CertInfo>> data, string? reason) => Put("certs", data, reason);
    public void Catalog(Fetched<CatalogResponse> data, string? reason) => Put("catalog", data, reason);
    public void AlertHistory(Fetched<AlertHistoryResponse> data, string? reason) => Put("alerts-history", data, reason);
    public void AlertRules(Fetched<AlertRulesResponse> data, string? reason) => Put("alerts-rules", data, reason);
    public void Incidents(Fetched<IncidentsResponse> data, string? reason) => Put("incidents", data, reason);
    /* Имена пользователей баз в снимок не попадают: файлом делятся, а они никому не нужны. Номера записей - новые: по настоящему
       сервер без входа отвечает Prometheus, как дела у цели */
    public void Watches(Fetched<WatchesResponse> data, string? reason) => Put("watches", data with
    {
        Value = data.Value with { Items = data.Value.Items.Select(w => w with { Id = Masked(w.Id), Database = w.Database is { } d ? d with { User = null, Name = null } : null }).ToList(), FileProblem = null },
    }, reason);
    public void WatchSeries(Guid id, string metric, Fetched<SeriesResponse> data) => Put($"watch-{Masked(id)}-{metric}", data, null);
    readonly Dictionary<Guid, Guid> masked = [];
    Guid Masked(Guid id) => masked.TryGetValue(id, out var other) ? other : masked[id] = Guid.NewGuid();
    public void Series(string server, ChartMetric metric, Fetched<SeriesResponse> data) => series[(server, metric)] = data;

    void Put<T>(string name, Fetched<T> data, string? reason) => entries[name] = Serialize(Wrap(data, reason));

    static object Wrap<T>(Fetched<T> f, string? reason) => new
    {
        origin = f.Origin.ToString().ToLowerInvariant(), at = f.At, offlineReason = f.Origin == DataOrigin.Live ? null : reason, data = f.Value,
    };

    static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    /* Файлы данных целиком — без манифеста (его пишет SnapshotArchive) */
    public IReadOnlyDictionary<string, string> Build()
    {
        if (servers is not { } s || alerts is not { } a)
            throw new InvalidOperationException(Tr("В снимок нужны хотя бы серверы и алерты"));
        var result = new Dictionary<string, string>(entries)
        {
            ["summary"] = Serialize(new { status = "live", at = baseManifest.CreatedAt, servers = Wrap(s.Data, s.Reason), alerts = Wrap(a.Data, a.Reason) }),
        };
        /* Файл на каждый сервер: ряд, который не загрузился, остаётся пустым — экран покажет «нет данных», а не упадёт */
        foreach (var server in s.Data.Value.Servers.Where(x => ServerCodes.IsValid(x.Id)))
        {
            var rows = Metrics.ToDictionary(ApiClient.Name, m =>
            {
                series.TryGetValue((server.Id, m), out var f);
                var at = f?.At ?? baseManifest.CreatedAt;
                return new
                {
                    origin = (f?.Origin ?? DataOrigin.Live).ToString().ToLowerInvariant(), at,
                    from = f?.Value.From ?? at, to = f?.Value.To ?? at, points = f?.Value.Points ?? [],
                };
            });
            result["server-" + server.Id] = Serialize(new
            {
                origin = "live", at = s.Data.At, offlineReason = (string?)null,
                data = new { server, range = baseManifest.Range, series = rows },
            });
        }
        return result;
    }

    public void Write(Stream output) => SnapshotArchive.Write(output, Manifest, Build());
}

/* Общая часть сборки снимка: что запросить и как пережить сбой отдельной части */
public static class SnapshotCollector
{
    public const int HistoryDays = 30;

    /* Серверы и алерты обязательны: нет ответа — ошибка уходит вызывающему (вход, связь). Остальное — что получится.
       server — какой сервер был открыт (null — список); range — период графиков */
    public static async Task<SnapshotBuilder> CollectAsync(SnapshotSources src, string section, string? server, ChartRange range,
        string app, DateTimeOffset now, CancellationToken ct = default)
    {
        var manifest = new SnapshotManifest(SnapshotArchive.FormatVersion, now, app, section, server, ApiClient.Name(range));
        var builder = new SnapshotBuilder(manifest);

        var servers = await src.Servers(ct);
        builder.Servers(servers.Data, servers.Reason);
        if (server is not null && servers.Data.Value.Servers.All(x => x.Id != server))
            throw new SnapshotException(Tr($"Сервера «{server}» нет среди показываемых."));
        var alerts = await src.Alerts(ct);
        builder.Alerts(alerts.Data, alerts.Reason);

        await Optional("services", async () => { var r = await src.Services(ct); builder.Services(r.Data, r.Reason); });
        await Optional("certs", async () => { var r = await src.Certs(ct); builder.Certs(r.Data, r.Reason); });
        await Optional("catalog", async () => { var r = await src.Catalog(ct); builder.Catalog(r.Data, r.Reason); });
        await Optional("alerts-history", async () => { var r = await src.AlertHistory(ct); builder.AlertHistory(r.Data, r.Reason); });
        await Optional("alerts-rules", async () => { var r = await src.AlertRules(ct); builder.AlertRules(r.Data, r.Reason); });
        await Optional("incidents", async () => { var r = await src.Incidents(ct); builder.Incidents(r.Data, r.Reason); });

        if (src.Watches is { } load)
        {
            IReadOnlyList<WatchEntry> bases = [];
            /* Сервер старше 2.0 отвечает, что такого адреса нет: это не пропажа, а отсутствие раздела */
            await Optional("watches", async () =>
            {
                try
                {
                    var r = await load(ct);
                    builder.Watches(r.Data, r.Reason);
                    bases = r.Data.Value.Items.Where(w => w.Kind == WatchKind.Database).ToList();
                }
                catch (ApiException e) when (e.Status == 404) { }
            });
            if (src.WatchSeries is { } one)
                foreach (var w in bases)
                foreach (var metric in w.Found ? ["connections"] : new[] { "time", "connections" })
                    await Optional($"watch:{w.Title}", async () => builder.WatchSeries(w.Id, metric, await one(w.Id, metric, range, ct)));
        }

        foreach (var s in servers.Data.Value.Servers.Where(x => ServerCodes.IsValid(x.Id)))
        {
            foreach (var metric in new[] { ChartMetric.Cpu, ChartMetric.Ram, ChartMetric.Disk, ChartMetric.Load })
                await Optional($"series:{s.Id}:{ApiClient.Name(metric)}", async () => builder.Series(s.Id, metric, await src.Series(s.Id, metric, range, ct)));
        }
        return builder;

        /* Часть не пришла — снимок без неё, но это записывается в манифест; выход и отмена не глотаются */
        async Task Optional(string part, Func<Task> load)
        {
            try { await load(); }
            catch (Exception e) when (e is ApiUnavailableException or TokenStoreException
                                          or ApiException and not (SignInRequiredException or PasswordChangeRequiredException))
            {
                builder.AddMissing(part, e.Message);
            }
        }
    }
}
