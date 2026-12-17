using Rynda.Core;

namespace Rynda.Client;

public sealed record IncidentFilter(DateTimeOffset? Since = null, DateTimeOffset? Until = null,
    string? Server = null, string? Service = null, bool? Open = null);

public sealed class IncidentsSource(ApiClient api, ResponseCache cache)
{
    public string? CacheProblem => cache.LastError;

    public Task<(Fetched<IncidentsResponse> Data, string? OfflineReason)> ListAsync(IncidentFilter? filter = null,
        CancellationToken ct = default) => GetAsync(ApiClient.IncidentsPath(filter), () => api.IncidentsAsync(filter, ct),
        r => r.At, r => r.Incidents is { } incidents && incidents.All(i => i is { Id: > 0 }) && Complete(r.Coverage), ct);

    public Task<(Fetched<IncidentDetailResponse> Data, string? OfflineReason)> DetailAsync(long id, CancellationToken ct = default) =>
        GetAsync(FormattableString.Invariant($"incidents/{id}"), () => api.IncidentAsync(id, ct), r => r.At,
            r => Complete(r) && (r.Incident.Id == id || r.RequestedId == id), ct);

    public Task<(Fetched<IncidentDetailResponse> Data, string? OfflineReason)> ForEventAsync(long eventId, CancellationToken ct = default) =>
        GetAsync(FormattableString.Invariant($"incidents/by-event/{eventId}"), () => api.IncidentForEventAsync(eventId, ct),
            r => r.At, r => Complete(r) && r.Timeline.Any(item => item.Id == eventId), ct);

    async Task<(Fetched<T> Data, string? OfflineReason)> GetAsync<T>(string key, Func<Task<T>> load,
        Func<T, DateTimeOffset> timestamp, Func<T, bool> complete, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var request = cache.BeginIncidentRead(key);
            var data = await LoadCompleteAsync();
            if (request is { } ticket && cache.PutIncident(key, data.Value, data.At, ticket) == CacheWrite.NeedsRefresh
                && cache.BeginIncidentRead(key, ticket.CacheId) is { } refresh)
            {
                try
                {
                    data = await LoadCompleteAsync();
                    if (cache.PutIncident(key, data.Value, data.At, refresh, confirmed: true) == CacheWrite.NeedsRefresh)
                        cache.IncidentRefreshFailed(Tr("другой запрос сохранил снимок во время повторного чтения"));
                }
                catch (ApiUnavailableException e)
                {
                    ct.ThrowIfCancellationRequested();
                    cache.IncidentRefreshFailed(Tr($"не удалось подтвердить снимок повторным запросом: {e.Message}"));
                }
            }
            return (data, null);
        }
        catch (ApiUnavailableException e)
        {
            ct.ThrowIfCancellationRequested();
            if (cache.Get<T>(key) is { } saved && complete(saved.Value))
                return (new(saved.Value, saved.At, DataOrigin.Cache), e.Message);
            throw;
        }

        async Task<Fetched<T>> LoadCompleteAsync()
        {
            ct.ThrowIfCancellationRequested();
            var value = await load();
            ct.ThrowIfCancellationRequested();
            if (!complete(value)) throw new ApiUnavailableException(MonitoringResponseValidation.Incomplete);
            return new(value, timestamp(value), DataOrigin.Live);
        }
    }

    static bool Complete(IncidentCoverage? coverage) => coverage?.Gaps is { } gaps && gaps.All(g => g is not null);

    static bool Complete(IncidentDetailResponse response) => response.NextCursor is null && response.Incident is { Id: > 0 }
        && response.Timeline is { } timeline && timeline.All(e => e is not null) && Complete(response.Coverage);
}
