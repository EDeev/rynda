using System.CommandLine;
using System.Text.Json;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

public static partial class CliApp
{
    static void AddSnapshotCommands(RootCommand root, Option<bool> json, TextWriter o, TextWriter e,
        CliEnvironment env, Func<ParseResult, Session> open)
    {
        var saveFile = new Argument<string>(Tr("файл")) { Description = Tr($"Куда сохранить снимок, расширение {SnapshotArchive.Extension}") };
        saveFile.Validators.Add(r =>
        {
            if (r.Tokens.Count == 1 && !r.Tokens[0].Value.EndsWith(SnapshotArchive.Extension, StringComparison.OrdinalIgnoreCase))
                r.AddError(Tr($"Файл снимка должен иметь расширение {SnapshotArchive.Extension}."));
        });
        var server = new Option<string?>("--server") { Description = Tr("Код сервера, который будет открыт при открытии снимка в окне") };
        server.Validators.Add(r =>
        {
            if (!ServerCodes.IsValid(r.GetValue(server))) r.AddError(Tr("Укажите код сервера строчными латинскими буквами и цифрами. Допустимы _ и -."));
        });
        var range = new Option<string>("--range") { Description = Tr("Период графиков в снимке: 1h, 24h, 7d или 30d"), DefaultValueFactory = _ => "24h" };
        range.AcceptOnlyFromAmong(SnapshotArchive.Ranges.ToArray());
        var save = new Command("save", Tr("Сохранить снимок состояния в файл: серверы, сервисы, алерты, инциденты, графики")) { saveFile, server, range };

        var showFile = new Argument<string>(Tr("файл")) { Description = Tr($"Файл снимка {SnapshotArchive.Extension}") };
        var show = new Command("show", Tr("Показать снимок из файла: без сети и без входа")) { showFile };

        var snapshot = new Command("snapshot", Tr("Снимок состояния: сохранить данные в файл .rynda и посмотреть сохранённый")) { save, show };
        root.Subcommands.Add(snapshot);

        save.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = open(p);
            var path = p.GetValue(saveFile)!;
            Charts.TryParse(p.GetValue(range), out ChartRange rr);
            var alerts = new AlertsSource(s.Api, s.Cache, env.Time);
            var catalog = new CatalogSource(s.Api, s.Cache, env.Time);
            var incidents = new IncidentsSource(s.Api, s.Cache);

            /* Причина «нет связи» у метрик хранится в источнике и относится к последнему запросу — берём сразу после ответа */
            Func<CancellationToken, Task<(Fetched<T>, string?)>> Metric<T>(Func<CancellationToken, Task<Fetched<T>>> load) => async token =>
            {
                var f = await load(token);
                return (f, f.Origin == DataOrigin.Live ? null : s.Source.OfflineReason);
            };
            Func<CancellationToken, Task<(Fetched<T> Data, string? Reason)>> Pair<T>(Func<CancellationToken, Task<(Fetched<T> Data, string? OfflineReason)>> load) => async token =>
            {
                var r = await load(token);
                return (r.Data, r.OfflineReason);
            };
            var sources = new SnapshotSources(
                Metric(s.Source.ServersAsync), Pair(alerts.OverviewAsync), Metric(s.Source.ServicesAsync), Metric(s.Source.CertsAsync),
                Pair(catalog.ReadAsync), Pair(token => alerts.HistoryAsync(SnapshotCollector.HistoryDays, token)), Pair(alerts.RulesAsync),
                Pair(token => incidents.ListAsync(null, token)),
                (code, metric, period, token) => s.Source.SeriesAsync(code, metric, period, token))
            {
                Watches = async token => (new Fetched<WatchesResponse>(await s.Api.WatchesAsync(token), env.Time.GetUtcNow(), DataOrigin.Live), null),
                WatchSeries = async (id, metric, period, token) => new Fetched<SeriesResponse>(await s.Api.WatchSeriesAsync(id, metric, period, token), env.Time.GetUtcNow(), DataOrigin.Live),
            };

            var builder = await SnapshotCollector.CollectAsync(sources, "servers", p.GetValue(server), rr, $"{AppInfo.Name} {AppInfo.Version}",
                env.Time.GetUtcNow(), ct);
            WriteSnapshotFile(path, builder);
            Warn(e, s);

            var live = builder.ServersOrigin == DataOrigin.Live && builder.AlertsOrigin == DataOrigin.Live;
            if (p.GetValue(json))
                o.WriteLine(JsonSerializer.Serialize(new
                {
                    file = Path.GetFullPath(path), createdAt = builder.Manifest.CreatedAt, origin = live ? "live" : "cache",
                    missing = builder.Missing,
                }, Compact));
            else
            {
                o.WriteLine(Tr($"Снимок сохранён: {Format.Safe(path)} — {Format.SnapshotWhen(builder.Manifest.CreatedAt, env)}"));
                if (!live) o.WriteLine(Tr("Нет связи с API: в снимок попали сохранённые на устройстве данные, не свежие."));
                if (builder.Missing.Count > 0) e.WriteLine(Tr($"Внимание: снимок сохранён без: {Format.Safe(SnapshotArchive.MissingText(builder.Missing))}."));
            }
            /* 5 — как у остальных команд: данные не свежие */
            return live ? Ok : Stale;
        }));

        show.SetAction((p, ct) => Guard(e, changes: false, () =>
        {
            var path = p.GetValue(showFile)!;
            if (!File.Exists(path)) { e.WriteLine(Tr($"Файл не найден: {Format.Safe(path)}")); return Task.FromResult(Failed); }
            SnapshotContents contents;
            using (var input = File.OpenRead(path)) contents = SnapshotArchive.Read(input);
            var view = SnapshotView.From(contents);
            if (p.GetValue(json)) o.WriteLine(JsonSerializer.Serialize(view.ToJson(), Pretty));
            else Format.Snapshot(o, contents.Manifest, view, env);
            return Task.FromResult(Ok);
        }));
    }

    /* Сначала во временный файл рядом (уникальное имя, только новый), потом атомарно на место: сорвалась запись — прежний файл цел */
    static void WriteSnapshotFile(string path, SnapshotBuilder builder) => SnapshotArchive.WriteFileAtomic(path, builder.Write);
}

/* Что показывает «snapshot show»: итоги из файлов снимка. Файла нет или он не разобрался — часть пропускается */
sealed record SnapshotView(IReadOnlyList<SnapshotMissing> Missing, IReadOnlyList<ServerStatus> Servers, ServicesResponse? Services, AlertsResponse Alerts, IncidentsResponse? Incidents)
{
    static readonly JsonSerializerOptions Web = ApiClient.Json;

    public static SnapshotView From(SnapshotContents c)
    {
        using var summary = JsonDocument.Parse(c.Entry("summary")!);
        var root = summary.RootElement;
        var servers = Read<ServersResponse>(root.GetProperty("servers").GetProperty("data"));
        var alerts = Read<AlertsResponse>(root.GetProperty("alerts").GetProperty("data"));
        return new(c.Manifest.Missing ?? [], servers.Servers, Optional<ServicesResponse>(c, "services"), alerts, Optional<IncidentsResponse>(c, "incidents"));
    }

    static T Read<T>(JsonElement e)
    {
        try { return e.Deserialize<T>(Web) ?? throw new SnapshotException(Tr("Снимок повреждён: пустые данные.")); }
        catch (JsonException x) { throw new SnapshotException(Tr("Снимок повреждён: данные не читаются."), x); }
    }

    static T? Optional<T>(SnapshotContents c, string name) where T : class
    {
        if (c.Entry(name) is not { } text) return null;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("data", out var data) ? Read<T>(data) : null;
    }

    public (int Up, int Total)? ServiceCounts => Services is null ? null
        : (Services.Services.Count(x => x.Up == true) + Services.Sites.Count(x => x.Up == true), Services.Services.Count + Services.Sites.Count);

    /* Как в «Истории» окна: open — идёт, resolved — восстановление подтверждено, остальное — не подтверждено */
    public (int Total, int Open, int Unknown)? IncidentCounts => Incidents is null ? null
        : (Incidents.Incidents.Count, Incidents.Incidents.Count(i => i.State == "open"),
            Incidents.Incidents.Count(i => i.State is not ("open" or "resolved")));

    public object ToJson() => new
    {
        missing = Missing,
        servers = Servers.Select(s => new { id = s.Id, title = s.Title, online = s.Online, healthy = s.Healthy, problems = s.Problems }),
        services = ServiceCounts is { } sc ? new { up = sc.Up, total = sc.Total } : null,
        alerts = new { firing = Alerts.Firing.Count, pending = Alerts.Pending.Count, silenced = Alerts.Silenced.Count },
        incidents = IncidentCounts is { } ic ? new { total = ic.Total, open = ic.Open, unknown = ic.Unknown } : null,
    };
}
