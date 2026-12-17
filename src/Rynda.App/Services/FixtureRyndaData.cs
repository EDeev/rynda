using System.Text.Json;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Что показывает образец данных — три состояния макета docs/design/karman */
public enum FixtureState
{
    /* Всё в порядке */
    Ok,
    /* Сбой: сингапурский сервер не отвечает, у dorm диск 91 %, два активных алерта */
    Bad,
    /* Нет связи: всё из кеша «от ЧЧ:ММ» */
    Offline,
}

/* Данные из папки с JSON-файлами — для снимков экрана и тестов, без сети. Формат — как в docs/design/karman/data
   (настоящие ответы API, каждый в обёртке {origin, at, offlineReason, data}): summary.json, services.json, certs.json,
   catalog.json, alerts-history.json, alerts-rules.json, incidents.json, server-<код>.json. Время ответа — из файла
   (поле at), поэтому снимки одинаковы при каждом запуске. */
public sealed class FixtureRyndaData(string directory, FixtureState state = FixtureState.Ok) : IRyndaData
{
    static string OfflineText => Tr("Нет связи с API");
    static readonly JsonSerializerOptions Json = ApiClient.Json;
    readonly Dictionary<string, JsonElement> files = [];
    Func<string, string?>? load;
    bool snapshot;
    IReadOnlyDictionary<string, string> missing = new Dictionary<string, string>();   // чего нет в снимке: часть → причина

    /* Образцы не из папки, а откуда скажут (демо-режим: ресурсы внутри приложения); load(имя) → текст JSON или null */
    public FixtureRyndaData(Func<string, string?> load, FixtureState state = FixtureState.Ok) : this("", state) => this.load = load;

    /* Снимок .rynda: как демо, но ответы сохраняют своё происхождение (живое или из кеша) и время, период графика — один,
       сохранённый, а отбор инцидентов по часам устройства не применяется (снимок месячной давности не должен быть пустым) */
    public static FixtureRyndaData FromSnapshot(Func<string, string?> load, IReadOnlyList<SnapshotMissing>? missing = null) =>
        new(load) { snapshot = true, missing = (missing ?? []).GroupBy(m => m.Part).ToDictionary(g => g.Key, g => g.First().Reason) };

    /* Демо-режим: данные из папки Demo, встроенные в приложение. Серверы и сайты вымышленные */
    public static FixtureRyndaData Demo() => new(DemoFile);

    public static string? DemoFile(string name)
    {
        using var stream = typeof(FixtureRyndaData).Assembly.GetManifestResourceStream($"demo/{name}.json");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return IsEnglish ? Translated(System.Text.Json.Nodes.JsonNode.Parse(text)!)!.ToJsonString() : text;
    }

    /* Демо на английском: названия в тех же данных */
    static System.Text.Json.Nodes.JsonNode? Translated(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Translated(p.Value)))),
        System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray([.. a.Select(Translated)]),
        System.Text.Json.Nodes.JsonValue v when v.TryGetValue<string>(out var s) => Sample(s),
        _ => node?.DeepClone(),
    };

    public FixtureState State => state;

    /* Для снимков экрана и проверок: добавленное человеком и то, что отвечает на правку. В демо и снимке их нет */
    public WatchesResponse? Watched { get; init; }
    public IEditor? Editor { get; init; }

    /* Пустая установка: ни серверов, ни ссылок */
    public bool IsEmptyInstall { get; init; }

    /* Список добавленного - из файла watches (демо, снимок); нет файла - его нет и у источника */
    public Task<Reply<WatchesResponse>> WatchesAsync(CancellationToken ct = default)
    {
        if (Watched is { } w) return Task.FromResult(new Reply<WatchesResponse>(w, Read("summary").GetProperty("at").GetDateTimeOffset()));
        try { return Task.FromResult(Wrap("watches", Parse<WatchesResponse>)); }
        /* Старый снимок про этот список не знает - как и сервер старше 2.0; если же он не загрузился при сборке, причина записана */
        catch (ApiUnavailableException e)
        {
            return Task.FromException<Reply<WatchesResponse>>(missing.ContainsKey("watches") ? e : new ApiException(404, "not_found", Tr("В этом снимке списка добавленного нет")));
        }
    }

    public Task<Reply<SeriesResponse>> WatchSeriesAsync(Guid id, string metric, ChartRange range, CancellationToken ct = default)
    {
        try
        {
            /* Образец содержит сутки; для других периодов отдаётся он же, а снимок за чужой период ничего не выдумывает */
            var r = Wrap($"watch-{id}-{metric}", e => Parse<SeriesResponse>(e) is var one && snapshot ? one : one with { Range = ApiClient.Name(range) });
            if (r.Value.Range != ApiClient.Name(range)) throw new ApiUnavailableException(Tr($"В снимке нет данных за этот период: сохранён период {r.Value.Range}"));
            return Task.FromResult(r);
        }
        catch (ApiUnavailableException e) { return Task.FromException<Reply<SeriesResponse>>(e); }
    }

    JsonElement Read(string name)
    {
        lock (files)
        {
            if (!files.TryGetValue(name, out var doc))
            {
                string? text;
                if (load is not null) text = load(name);
                else
                {
                    var path = Path.Combine(directory, name + ".json");
                    text = File.Exists(path) ? File.ReadAllText(path) : null;
                }
                if (text is null)
                    throw new ApiUnavailableException(missing.TryGetValue(name, out var reason)
                        ? Tr($"В снимке нет этой части: {reason}") : Tr($"В образцах нет файла {name}.json"));
                files[name] = doc = JsonDocument.Parse(text).RootElement.Clone();
            }
            return doc;
        }
    }

    /* Ответ из файла: значение берётся из data (или из переданного разбора), время — из at */
    Reply<T> Wrap<T>(string file, Func<JsonElement, T> parse, Func<T, T>? patch = null, string? section = null)
    {
        var root = Read(file);
        if (section is not null) root = root.GetProperty(section);
        var value = parse(root.GetProperty("data"));
        if (state == FixtureState.Bad && patch is not null) value = patch(value);
        return Answer(root, value);
    }

    /* Ответ с временем из файла. Образцы — «живые» (в состоянии Offline — из кеша); снимок — как был сохранён */
    Reply<T> Answer<T>(JsonElement root, T value)
    {
        var at = root.GetProperty("at").GetDateTimeOffset();
        if (snapshot)
        {
            var origin = root.TryGetProperty("origin", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString() switch { "cache" => DataOrigin.Cache, "snapshot" => DataOrigin.Snapshot, _ => DataOrigin.Live }
                : DataOrigin.Live;
            var reason = root.TryGetProperty("offlineReason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return origin == DataOrigin.Live ? new Reply<T>(value, at) : new Reply<T>(value, at, origin, reason ?? OfflineText);
        }
        return state == FixtureState.Offline
            ? new Reply<T>(value, at, DataOrigin.Cache, OfflineText)
            : new Reply<T>(value, at);
    }

    static T Parse<T>(JsonElement e) => e.Deserialize<T>(Json)!;

    public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default)
    {
        // Сводка содержит и серверы, и всё остальное: берём из неё серверы
        var root = Read("summary").GetProperty("servers");
        var value = Parse<ServersResponse>(root.GetProperty("data"));
        if (state == FixtureState.Bad) value = value with { Servers = value.Servers.Select(BadServer).ToList() };
        if (IsEmptyInstall) value = value with { Servers = [] };
        return Task.FromResult(Answer(root, value));
    }

    /* «Сбой» макета: sgp молчит, у dorm диск 91 % */
    static ServerStatus BadServer(ServerStatus s) => s.Id switch
    {
        "sgp" => s with { Online = false, Cpu = null, Ram = null, Disk = null, Swap = null, Load1 = null, TempC = null },
        "dorm" => s with { Disk = 91 },
        _ => s,
    };

    public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) =>
        Task.FromResult(Wrap("services", Parse<ServicesResponse>, r => r with
        {
            Services = r.Services.Select(x => x.Server == "sgp" ? x with { Up = false } : x).ToList(),
        }));

    public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) =>
        Task.FromResult(Wrap("certs", Parse<IReadOnlyList<CertInfo>>));

    public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default)
    {
        if (!ServerCodes.IsValid(server)) throw new ArgumentException(Tr("Неверный код сервера"), nameof(server));
        var name = ApiClient.Name(metric);
        var root = Read("server-" + server);
        /* Снимок хранит ряды одного периода; за другой — честно «нет данных», а не те же точки под другой подписью */
        if (snapshot && root.GetProperty("data").GetProperty("range").GetString() is { } saved && saved != ApiClient.Name(range))
            throw new ApiUnavailableException(Tr($"В снимке нет данных за этот период: сохранён период {saved}"));
        /* Ряд, который не загрузился при сохранении, лежит пустым: это «нет данных», а не пустой ответ — и при пересохранении
           он снова попадёт в перечень недостающего */
        if (snapshot && missing.ContainsKey($"series:{server}:{name}"))
            throw new ApiUnavailableException(Tr("В снимке нет этого графика"));
        var series = root.GetProperty("data").GetProperty("series").GetProperty(name);
        var points = Parse<List<ChartPoint>>(series.GetProperty("points"));
        // Образец содержит ряды за сутки; для других периодов отдаётся он же
        var response = new SeriesResponse(server, name, ApiClient.Name(range), (int)Charts.Step(range).TotalSeconds, points,
            series.GetProperty("from").GetDateTimeOffset(), series.GetProperty("to").GetDateTimeOffset());
        if (state == FixtureState.Bad && server == "sgp")
            response = response with { Points = points.Take(points.Count / 3).ToList() };
        if (snapshot) return Task.FromResult(Answer(series, response));
        var at = response.To ?? DateTimeOffset.UtcNow;
        return Task.FromResult(state == FixtureState.Offline
            ? new Reply<SeriesResponse>(response, at, DataOrigin.Cache, OfflineText)
            : new Reply<SeriesResponse>(response, at));
    }

    public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) =>
        Task.FromResult(Wrap("summary", Parse<AlertsResponse>, BadAlerts, "alerts"));

    /* Два активных алерта «сбоя»: sgp не отвечает, диск на dorm */
    static AlertsResponse BadAlerts(AlertsResponse a)
    {
        var since = a.At.AddMinutes(-35);
        var labels = new Dictionary<string, string>();
        AlertStatus[] firing =
        [
            new("TargetDown", "critical", "sgp:9100", labels, Tr("Сервер sgp не отвечает"), since, null),
            new("DiskUsageHigh", "warning", "dorm:9100", labels, Tr("Диск на dorm заполнен на 91 %"), a.At.AddHours(-2), 600),
        ];
        return a with { Firing = firing };
    }

    public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) =>
        Task.FromResult(Wrap("alerts-history", Parse<AlertHistoryResponse>, BadHistory));

    /* «Сбой» в истории: SSH и агент мониторинга sgp молчат с 23:27 по Москве и до сих пор */
    static AlertHistoryResponse BadHistory(AlertHistoryResponse h)
    {
        var start = new DateTimeOffset(2026, 12, 1, 20, 27, 0, TimeSpan.Zero);
        AlertHistoryEvent[] open =
        [
            new("BlackboxProbeFailed", "sgp:31415 (SSH)", "critical", start, h.To, true),
            new("TargetDown", "sgp:9100", "critical", start, h.To, true),
        ];
        return h with { Events = [.. open, .. h.Events] };
    }

    public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) =>
        Task.FromResult(Wrap("alerts-rules", Parse<AlertRulesResponse>));

    /* Изменения заглушек и устройств живут только в памяти образца: экран видит результат, файлы не трогаем */
    readonly List<AlertSilence> addedSilences = [];
    readonly HashSet<string> removedSilences = [];
    readonly HashSet<Guid> revokedDevices = [];
    bool cacheCleared;

    public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) =>
        Task.FromResult(Wrap<IReadOnlyList<AlertSilence>>("summary", e =>
        {
            var all = Parse<List<AlertSilence>>(e.GetProperty("silences")).Concat(addedSilences);
            return all.Where(x => !removedSilences.Contains(x.Id)).ToList();
        }, null, "alerts"));

    public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default)
    {
        var at = Read("summary").GetProperty("at").GetDateTimeOffset();
        var (kind, value) = request.Target.Split(':', 2) is [var k, var v] ? (k, v) : (request.Target, "");
        List<SilenceMatcher> matchers = kind switch
        {
            "node" => [new("server", value, false, true)],
            "rule" => [new("alertname", value, false, true)],
            _ => request.Labels?.Select(p => new SilenceMatcher(p.Key, p.Value, false, true)).ToList() ?? [],
        };
        addedSilences.Add(new(Guid.NewGuid().ToString("D"), matchers, request.Reason, "Rynda", at, at.AddHours(request.Hours), "active"));
        return Task.CompletedTask;
    }

    public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default)
    {
        var key = id.ToString("D");
        var i = addedSilences.FindIndex(x => x.Id == key);
        if (i >= 0) addedSilences[i] = addedSilences[i] with { EndsAt = addedSilences[i].EndsAt.AddHours(hours) };
        return Task.CompletedTask;
    }

    public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default)
    {
        removedSilences.Add(id.ToString("D"));
        return Task.CompletedTask;
    }

    public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default)
    {
        revokedDevices.Add(id);
        return Task.CompletedTask;
    }

    public long CacheSizeBytes => cacheCleared ? 0 : 2_400_000;

    public bool ClearCache()
    {
        cacheCleared = true;
        return true;
    }

    public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default)
    {
        var reply = Wrap("catalog", Parse<CatalogResponse>);
        if (IsEmptyInstall) return Task.FromResult(reply with { Data = reply.Data with { Value = new CatalogResponse(0, [], []) } });
        if (!snapshot) return Task.FromResult(reply);
        /* Адреса из файла чужие: API пускает в каталог только http и https, и снимок не должен открывать ничего другого */
        var safe = reply.Value.Items.Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https").ToList();
        return Task.FromResult(reply with { Data = reply.Data with { Value = reply.Value with { Items = safe } } });
    }

    public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default)
    {
        var reply = Wrap("incidents", Parse<IncidentsResponse>, r =>
        {
            var open = new IncidentSummary(19, Tr("Сингапур не отвечает: нет данных от узла и агента мониторинга"), "sgp", "node_sgp",
                r.At.AddMinutes(-35), null, "open", null, 0);
            var disk = new IncidentSummary(18, Tr("Диск заполнен на 91 %: осталось около 9 % на /srv"), "dorm", "node_dorm",
                r.At.AddHours(-1).AddMinutes(-26), null, "open", null, 0);
            return r with { Incidents = [open, disk, .. r.Incidents] };
        });
        var list = reply.Value.Incidents.AsEnumerable();
        if (filter is not null)
        {
            /* Встроенные данные (демо и снимок) — на своём времени: часы устройства не отбирают из них инциденты */
            if (load is null && filter.Since is { } since) list = list.Where(i => i.StartedAt >= since);
            if (load is null && filter.Until is { } until) list = list.Where(i => i.StartedAt <= until);
            if (filter.Server is { Length: > 0 } s) list = list.Where(i => i.Server == s);
            if (filter.Service is { Length: > 0 } sv) list = list.Where(i => i.Service == sv);
            if (filter.Open is { } o) list = list.Where(i => (i.ResolvedAt is null) == o);
        }
        return Task.FromResult(reply with { Data = reply.Data with { Value = reply.Value with { Incidents = list.ToList() } } });
    }

    public async Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default)
    {
        var all = await IncidentsAsync(null, ct);
        var item = all.Value.Incidents.FirstOrDefault(i => i.Id == id)
            ?? throw new ApiException(404, "not_found", Tr("Такого инцидента нет"));
        // В образцах нет подробностей — собираем короткую хронику из самой записи
        List<IncidentTimelineEvent> timeline =
        [
            new(id * 10, "firing", item.Service ?? "Alert", "critical", item.Title, item.StartedAt, item.StartedAt),
        ];
        if (item.ResolvedAt is { } resolved)
            timeline.Add(new(id * 10 + 1, "resolved", item.Service ?? "Alert", null, item.Title, resolved, resolved));
        var detail = new IncidentDetailResponse(all.At, item, timeline, all.Value.Coverage, id);
        return new Reply<IncidentDetailResponse>(detail, all.At, all.Origin, all.OfflineReason);
    }

    public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default)
    {
        var at = Read("summary").GetProperty("at").GetDateTimeOffset();
        IReadOnlyList<DeviceInfo> list =
        [
            new(Guid.Parse("00000000-0000-0000-0000-000000000001"), Tr("Рабочий ноутбук"), "desktop", at.AddDays(-20), at, true),
            new(Guid.Parse("00000000-0000-0000-0000-000000000002"), Tr("Телефон"), "android", at.AddDays(-9), at.AddHours(-3), false),
            new(Guid.Parse("00000000-0000-0000-0000-000000000003"), Tr("Командная строка"), "cli", at.AddDays(-30), at.AddDays(-2), false),
        ];
        list = list.Where(d => !revokedDevices.Contains(d.Id)).ToList();
        return Task.FromResult(state == FixtureState.Offline
            ? new Reply<IReadOnlyList<DeviceInfo>>(list, at, DataOrigin.Cache, OfflineText)
            : new Reply<IReadOnlyList<DeviceInfo>>(list, at));
    }
}
