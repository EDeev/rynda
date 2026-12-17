using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Источник данных экранов с переключателем «демо» и «снимок»: обычно — API (с кешем на устройстве), в демо-режиме —
   данные, встроенные в приложение, в режиме снимка — файл .rynda. Посмотреть приложение без пароля может кто угодно (сайт, преподаватель); данные API в демо
   и в снимке не запрашиваются и с ними не смешиваются. */
public sealed class SwitchableRyndaData(IRyndaData live, Func<IRyndaData> demoFactory) : IRyndaData
{
    IRyndaData? demo;

    public bool IsDemo { get; set; }

    /* Открытый снимок .rynda: пока задан, читаем его (важнее демо); null — снимка нет */
    public IRyndaData? Snapshot { get; set; }

    /* Откуда читают экраны прямо сейчас: снимок, демо или API */
    public IRyndaData Current => Snapshot ?? (IsDemo ? demo ??= demoFactory() : live);

    public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) => Current.ServersAsync(ct);
    public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => Current.ServicesAsync(ct);
    public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => Current.CertsAsync(ct);

    public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) =>
        Current.SeriesAsync(server, metric, range, ct);

    public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => Current.AlertsAsync(ct);
    public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => Current.AlertHistoryAsync(days, ct);
    public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => Current.AlertRulesAsync(ct);
    public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => Current.SilencesAsync(ct);
    public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => Current.CatalogAsync(ct);

    public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) =>
        Current.IncidentsAsync(filter, ct);

    public Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) => Current.IncidentAsync(id, ct);
    public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => Current.DevicesAsync(ct);
    public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default) => Current.CreateSilenceAsync(request, ct);

    public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default) =>
        Current.ExtendSilenceAsync(id, hours, reason, ct);

    public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default) => Current.RemoveSilenceAsync(id, ct);
    public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => Current.RevokeDeviceAsync(id, ct);
    public Task<Reply<WatchesResponse>> WatchesAsync(CancellationToken ct = default) => Current.WatchesAsync(ct);
    public Task<Reply<SeriesResponse>> WatchSeriesAsync(Guid id, string metric, ChartRange range, CancellationToken ct = default) => Current.WatchSeriesAsync(id, metric, range, ct);
    public IEditor? Editor => Current.Editor;
    public long CacheSizeBytes => Current.CacheSizeBytes;
    public bool ClearCache() => Current.ClearCache();
}
