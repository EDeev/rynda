using System.Globalization;
using Rynda.Core;

namespace Rynda.Client;

/* Последний удачный ответ на каждый запрос. Менять заглушки можно только через API. */
public sealed class AlertsSource(ApiClient api, ResponseCache cache, TimeProvider time)
{
    const string OverviewKey = "alerts";
    const string SilencesKey = "alerts:silences";

    public Task<(Fetched<AlertsResponse> Data, string? OfflineReason)> OverviewAsync(CancellationToken ct = default) =>
        GetAsync(OverviewKey, () => api.AlertsAsync(ct), r => r.At, MonitoringResponseValidation.IsComplete);

    public Task<(Fetched<AlertHistoryResponse> Data, string? OfflineReason)> HistoryAsync(int days, CancellationToken ct = default) =>
        GetAsync($"alerts:history:{days.ToString(CultureInfo.InvariantCulture)}", () => api.AlertHistoryAsync(days, ct), r => r.To);

    public Task<(Fetched<AlertRulesResponse> Data, string? OfflineReason)> RulesAsync(CancellationToken ct = default) =>
        GetAsync("alerts:rules", () => api.AlertRulesAsync(ct), r => r.At);

    public Task<(Fetched<IReadOnlyList<AlertSilence>> Data, string? OfflineReason)> SilencesAsync(CancellationToken ct = default) =>
        GetAsync(SilencesKey, () => api.SilencesAsync(ct), _ => time.GetUtcNow());

    public void InvalidateSilences()
    {
        cache.Forget(OverviewKey);
        cache.Forget(SilencesKey);
    }

    async Task<(Fetched<T> Data, string? OfflineReason)> GetAsync<T>(string key, Func<Task<T>> load,
        Func<T, DateTimeOffset> getTimestamp, Func<T, bool>? complete = null)
    {
        try
        {
            var response = await load();
            if (complete is not null && !complete(response)) throw new ApiUnavailableException(MonitoringResponseValidation.Incomplete);
            var at = getTimestamp(response);
            cache.Put(key, response, at);
            return (new(response, at, DataOrigin.Live), null);
        }
        catch (ApiUnavailableException e)
        {
            if (cache.Get<T>(key) is { } saved && (complete is null || complete(saved.Value)))
                return (new(saved.Value, saved.At, DataOrigin.Cache), e.Message);
            throw;
        }
    }
}
