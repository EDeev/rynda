using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Всё, что нужно экранам, — одним интерфейсом. Экран не знает, откуда данные: из API (ApiRyndaData, с кешем на
   устройстве) или из файлов-образцов (FixtureRyndaData — снимки экрана и тесты). Метод бросает ApiUnavailableException,
   если связи нет и сохранённого тоже нет, и SignInRequiredException, если вход больше не действует. */
public interface IRyndaData
{
    Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default);

    /* Сервисы и сайты одним ответом */
    Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default);

    Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default);

    /* Ряд графика: сервер, показатель, период */
    Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default);

    /* Обзор алертов: что горит сейчас, заглушки, сводка */
    Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default);

    /* История алертов за days суток */
    Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default);

    Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default);

    /* Заглушки (silences): действующие и недавно снятые */
    Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default);

    /* Каталог сайтов и админок: группы, ссылки, состояние */
    Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default);

    /* Инциденты за период (filter = null — по умолчанию) и карточка одного */
    Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default);
    Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default);

    /* Устройства, вошедшие в аккаунт */
    Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default);

    /* Заглушки: создать (цель node:/rule:/alert, срок в часах, причина), продлить, снять. Меняют список немедленно */
    Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default);
    Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default);
    Task RemoveSilenceAsync(Guid id, CancellationToken ct = default);

    /* Отозвать вход устройства */
    Task RevokeDeviceAsync(Guid id, CancellationToken ct = default);

    /* То, за чем следит сама Rynda (сайты, порты и серверы, добавленные человеком). У демо и снимка такого списка нет */
    Task<Reply<WatchesResponse>> WatchesAsync(CancellationToken ct = default) =>
        Task.FromException<Reply<WatchesResponse>>(new ApiException(404, "not_found", Tr("Списка добавленного здесь нет")));

    /* График проверки: time - время ответа, connections - соединения базы */
    Task<Reply<SeriesResponse>> WatchSeriesAsync(Guid id, string metric, ChartRange range, CancellationToken ct = default) =>
        Task.FromException<Reply<SeriesResponse>>(new ApiUnavailableException(Tr("Графика здесь нет")));

    /* Добавление и правка; null - менять нечего (демо, снимок) */
    IEditor? Editor => null;

    /* Сохранённые на устройстве данные: размер в байтах и очистка (false — не вышло) */
    long CacheSizeBytes { get; }
    bool ClearCache();
}
