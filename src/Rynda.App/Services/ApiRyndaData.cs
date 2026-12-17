using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Данные из API с подстраховкой кешем на устройстве (SQLite, ResponseCache) — те же источники Rynda.Client, что у
   командной строки: удачный ответ сохраняется, нет связи — отдаётся сохранённый с пометкой Cache и причиной. */
public sealed class ApiRyndaData : IRyndaData
{
    readonly ApiClient api;
    readonly ResponseCache cache;
    readonly TimeProvider time;
    readonly CachingMetricsSource metrics;
    readonly AlertsSource alerts;
    readonly CatalogSource catalog;
    readonly IncidentsSource incidents;

    public ApiRyndaData(ApiClient api, ResponseCache cache, TimeProvider? time = null)
    {
        this.api = api;
        this.cache = cache;
        this.time = time ?? TimeProvider.System;
        metrics = new CachingMetricsSource(new ApiMetricsSource(api, this.time), cache);
        alerts = new AlertsSource(api, cache, this.time);
        catalog = new CatalogSource(api, cache, this.time);
        incidents = new IncidentsSource(api, cache);
    }

    /* Кеш на устройстве не работает — об этом стоит сказать человеку заранее */
    public string? CacheProblem => cache.LastError;

    /* Выход из аккаунта и «Очистить» в настройках: сохранённые сведения удаляются */
    public bool ClearCache() => cache.Clear();
    public long CacheSizeBytes => cache.SizeBytes();

    public async Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default)
    {
        try { await api.CreateSilenceAsync(request, ct); }
        finally { alerts.InvalidateSilences(); }
    }

    public async Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default)
    {
        try { await api.ExtendSilenceAsync(id, new ExtendSilenceRequest(hours, reason), ct); }
        finally { alerts.InvalidateSilences(); }
    }

    public async Task RemoveSilenceAsync(Guid id, CancellationToken ct = default)
    {
        try { await api.RemoveSilenceAsync(id, ct); }
        finally { alerts.InvalidateSilences(); }
    }

    public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => api.RevokeDeviceAsync(id, ct);

    /* У метрик причина офлайна хранится в источнике (последний запрос); берём её сразу после ответа */
    async Task<Reply<T>> Metric<T>(Func<Task<Fetched<T>>> load)
    {
        var f = await load();
        return new(f, f.Origin == DataOrigin.Live ? null : metrics.OfflineReason);
    }

    static Reply<T> Pair<T>((Fetched<T> Data, string? OfflineReason) r) =>
        new(r.Data, r.Data.Origin == DataOrigin.Live ? null : r.OfflineReason);

    public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) => Metric(() => metrics.ServersAsync(ct));
    public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => Metric(() => metrics.ServicesAsync(ct));
    public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => Metric(() => metrics.CertsAsync(ct));
    public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) =>
        Metric(() => metrics.SeriesAsync(server, metric, range, ct));

    public async Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => Pair(await alerts.OverviewAsync(ct));
    public async Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => Pair(await alerts.HistoryAsync(days, ct));
    public async Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => Pair(await alerts.RulesAsync(ct));
    public async Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => Pair(await alerts.SilencesAsync(ct));
    public async Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => Pair(await catalog.ReadAsync(ct));
    public async Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) =>
        Pair(await incidents.ListAsync(filter, ct));
    public async Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) =>
        Pair(await incidents.DetailAsync(id, ct));

    /* Устройства и добавленное своего источника не имеют: сохраняем так же, как остальное */
    public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => SavedAsync("devices", api.DevicesAsync, ct);
    public Task<Reply<WatchesResponse>> WatchesAsync(CancellationToken ct = default) => SavedAsync("watches", api.WatchesAsync, ct);

    public Task<Reply<SeriesResponse>> WatchSeriesAsync(Guid id, string metric, ChartRange range, CancellationToken ct = default) =>
        SavedAsync($"watch:{id}:{metric}:{ApiClient.Name(range)}", c => api.WatchSeriesAsync(id, metric, range, c), ct);

    public IEditor? Editor => editor ??= new ApiEditor(api);
    ApiEditor? editor;

    async Task<Reply<T>> SavedAsync<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct) where T : class
    {
        try
        {
            var value = await load(ct);
            var at = time.GetUtcNow();
            cache.Put(key, value, at);
            return new(value, at);
        }
        catch (ApiUnavailableException e)
        {
            if (cache.Get<T>(key) is { } saved) return new(saved.Value, saved.At, DataOrigin.Cache, e.Message);
            throw;
        }
    }
}
