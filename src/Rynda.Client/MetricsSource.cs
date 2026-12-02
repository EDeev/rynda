using Rynda.Core;

namespace Rynda.Client;

/* Откуда данные: живые из API, сохранённые на устройстве (нет связи) или из файла снимка .rynda (#33) */
public enum DataOrigin { Live, Cache, Snapshot }

/* Данные с пометкой «откуда и от какого времени» — экран показывает «данные от …», если это не живые данные */
public sealed record Fetched<T>(T Value, DateTimeOffset At, DataOrigin Origin);

/* Источник сведений о серверах для экранов и командной строки. За интерфейсом — разные реализации: живой API,
   API с подстраховкой кешем, файл снимка; экран не знает, какая из них сейчас работает */
public interface IMetricsSource
{
    Task<Fetched<ServersResponse>> ServersAsync(CancellationToken ct = default);
    Task<Fetched<ServicesResponse>> ServicesAsync(CancellationToken ct = default);
    Task<Fetched<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default);
    Task<Fetched<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default);
}

/* Живые данные из API */
public sealed class ApiMetricsSource(ApiClient api, TimeProvider time) : IMetricsSource
{
    public async Task<Fetched<ServersResponse>> ServersAsync(CancellationToken ct = default)
    {
        var r = await api.ServersAsync(ct);
        return new(r, r.At, DataOrigin.Live);
    }

    public async Task<Fetched<ServicesResponse>> ServicesAsync(CancellationToken ct = default)
    {
        var r = await api.ServicesAsync(ct);
        return new(r, r.At, DataOrigin.Live);
    }

    public async Task<Fetched<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) =>
        new(await api.CertsAsync(ct), time.GetUtcNow(), DataOrigin.Live);

    /* Время графика — конец окна, которое запросил API (по его часам), а не часы устройства */
    public async Task<Fetched<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default)
    {
        var r = await api.SeriesAsync(server, metric, range, ct);
        return new(r, r.To ?? time.GetUtcNow(), DataOrigin.Live);
    }
}

public sealed class ConnectionChangedEventArgs(bool online, string? reason) : EventArgs
{
    public bool Online { get; } = online;
    /* Почему связи нет — словами для человека */
    public string? Reason { get; } = reason;
}

/* Живой источник с подстраховкой: удачный ответ сохраняется на устройстве; нет связи с API — отдаётся сохранённое
   (Origin = Cache) и поднимается событие ConnectionChanged, чтобы экран показал «нет связи, данные от …». Вход больше
   не действует — не подменяется кешем: человеку нужно войти, а не смотреть на старые данные как ни в чём не бывало */
public sealed class CachingMetricsSource(IMetricsSource live, ResponseCache cache) : IMetricsSource
{
    public event EventHandler<ConnectionChangedEventArgs>? ConnectionChanged;

    /* Кеш на устройстве не работает (не пишется, не читается, был испорчен) — сказать человеку: иначе он узнает об
       этом только тогда, когда связь пропадёт, а сохранённого не окажется */
    public string? CacheProblem => cache.LastError;

    /* null — ещё ни одного запроса */
    public bool? Online { get; private set; }
    public string? OfflineReason { get; private set; }

    public Task<Fetched<ServersResponse>> ServersAsync(CancellationToken ct = default) =>
        Get("servers", () => live.ServersAsync(ct), MonitoringResponseValidation.IsComplete);
    public Task<Fetched<ServicesResponse>> ServicesAsync(CancellationToken ct = default) =>
        Get("services", () => live.ServicesAsync(ct), MonitoringResponseValidation.IsComplete);
    public Task<Fetched<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) =>
        Get("certs", () => live.CertsAsync(ct), MonitoringResponseValidation.IsComplete);
    public Task<Fetched<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) =>
        Get($"series:{server}:{metric}:{range}", () => live.SeriesAsync(server, metric, range, ct));

    async Task<Fetched<T>> Get<T>(string key, Func<Task<Fetched<T>>> load, Func<T, bool>? complete = null)
    {
        try
        {
            var f = await load();
            if (complete is not null && !complete(f.Value)) throw new ApiUnavailableException(MonitoringResponseValidation.Incomplete);
            cache.Put(key, f.Value, f.At);
            SetOnline(true, null);
            return f;
        }
        catch (ApiUnavailableException e)
        {
            SetOnline(false, e.Message);
            if (cache.Get<T>(key) is { } saved && (complete is null || complete(saved.Value)))
                return new(saved.Value, saved.At, DataOrigin.Cache);
            throw;   // сохранённого нет — честно сказать, что данных нет совсем
        }
    }

    readonly Lock gate = new();

    /* Экраны грузят серверы, сервисы и графики одновременно — смена состояния и решение «было ли изменение» под
       блокировкой, событие — вне её (обработчик может долго перерисовывать) */
    void SetOnline(bool online, string? reason)
    {
        bool changed;
        lock (gate)
        {
            changed = Online != online;
            (Online, OfflineReason) = (online, reason);
        }
        if (changed) ConnectionChanged?.Invoke(this, new ConnectionChangedEventArgs(online, reason));
    }
}
