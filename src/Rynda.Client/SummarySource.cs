using Rynda.Core;

namespace Rynda.Client;

public sealed record SummarySection<T>(Fetched<T>? Data, string? Reason);

public sealed record SummaryResponse(
    SummarySection<ServersResponse> Servers,
    SummarySection<ServicesResponse> Services,
    SummarySection<IReadOnlyList<CertInfo>> Certificates,
    SummarySection<AlertsResponse> Alerts);

public sealed class SummarySource(ApiClient api, ResponseCache cache, TimeProvider time)
{
    public async Task<SummaryResponse> ReadAsync(CancellationToken ct = default)
    {
        // Отдельный источник на чтение, чтобы причина относилась к последнему разделу этой сводки.
        // Запросы идут последовательно через один HTTP-клиент и одно хранилище кеша.
        var metrics = new CachingMetricsSource(new ApiMetricsSource(api, time), cache);
        var alerts = new AlertsSource(api, cache, time);

        var servers = await Metric(metrics.ServersAsync);
        var services = await Metric(metrics.ServicesAsync);
        var certificates = await Metric(metrics.CertsAsync);
        var overview = await Section(alerts.OverviewAsync, ct);

        return new(servers, services, certificates, overview);

        Task<SummarySection<T>> Metric<T>(Func<CancellationToken, Task<Fetched<T>>> load) =>
            Section(async token => (await load(token), metrics.OfflineReason), ct);
    }

    static async Task<SummarySection<T>> Section<T>(
        Func<CancellationToken, Task<(Fetched<T> Data, string? Reason)>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var (data, reason) = await load(ct);
            ct.ThrowIfCancellationRequested();
            return new(data, reason);
        }
        catch (Exception e) when (e is ApiUnavailableException or ApiException { Status: not (401 or 403) })
        {
            ct.ThrowIfCancellationRequested();
            return new(null, e.Message);
        }
    }
}
