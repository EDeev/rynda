using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Всё, что меняет список наблюдаемого. Ошибки - те же, что у остальных запросов (ApiException, ApiUnavailableException),
   и ArgumentException, если не годится сам ввод */
public interface IEditor
{
    Task<CheckResult> CheckAsync(CheckRequest request, CancellationToken ct = default);
    Task AddAsync(NewWatch request, CancellationToken ct = default);
    Task EditAsync(WatchEntry entry, EditWatch edit, CancellationToken ct = default);
    Task RemoveAsync(WatchEntry entry, CancellationToken ct = default);

    /* Ссылка каталога: item = null - новая. Каталог перечитывается перед записью: группа могла появиться с другого устройства */
    Task SaveLinkAsync(Guid id, CatalogItemEntry? item, string url, string title, string? group, CancellationToken ct = default);
    Task RemoveLinkAsync(CatalogItemEntry item, CancellationToken ct = default);

    /* Сервер, который Prometheus видит и без Rynda: дать название или скрыть из списка */
    Task RenameServerAsync(string code, string title, CancellationToken ct = default);
    Task HideServerAsync(string code, CancellationToken ct = default);

    /* С какого адреса Rynda приходит к этой цели - для команды, которая создаёт пользователя базы */
    Task<string?> SourceAsync(string target, CancellationToken ct = default);
    Task<string> ExportAsync(CancellationToken ct = default);
    Task<PrometheusInfo> PrometheusAsync(CancellationToken ct = default);

    /* Уведомления на телефон. TestPushAsync: null - ушло, иначе почему нет */
    Task<PushInfo> PushAsync(CancellationToken ct = default) => throw new ApiException(404, "not_found", Tr("Здесь этого нет"));
    Task<PushInfo> SetPushRelayAsync(bool on, CancellationToken ct = default) => throw new NotSupportedException();
    Task<string?> TestPushAsync(CancellationToken ct = default) => throw new NotSupportedException();
}

public sealed class ApiEditor(ApiClient api) : IEditor
{
    readonly LinkEditor links = new(api);

    public Task<CheckResult> CheckAsync(CheckRequest request, CancellationToken ct = default) => api.CheckAsync(request, ct);
    public Task AddAsync(NewWatch request, CancellationToken ct = default) => api.AddWatchAsync(request, ct);
    public Task EditAsync(WatchEntry entry, EditWatch edit, CancellationToken ct = default) => api.EditWatchAsync(entry.Id, edit, ct);
    public Task RemoveAsync(WatchEntry entry, CancellationToken ct = default) => api.RemoveWatchAsync(entry.Id, entry.Version, ct);

    public async Task SaveLinkAsync(Guid id, CatalogItemEntry? item, string url, string title, string? group, CancellationToken ct = default)
    {
        var catalog = await api.CatalogAsync(ct);
        if (item is null) await links.AddAsync(id, url, title, group, catalog, ct);
        else await links.EditAsync(item, url, title, group, catalog, ct);
    }

    public Task RemoveLinkAsync(CatalogItemEntry item, CancellationToken ct = default) => api.RemoveLinkAsync(item.Id, item.Version, ct);
    public Task RenameServerAsync(string code, string title, CancellationToken ct = default) => api.EditServerAsync(code, new ServerEditRequest(Title: title), ct);
    public Task HideServerAsync(string code, CancellationToken ct = default) => api.EditServerAsync(code, new ServerEditRequest(Hidden: true), ct);
    public Task<string?> SourceAsync(string target, CancellationToken ct = default) => api.SourceAsync(target, ct);
    public Task<string> ExportAsync(CancellationToken ct = default) => api.ExportAsync(ct);
    public Task<PrometheusInfo> PrometheusAsync(CancellationToken ct = default) => api.PrometheusAsync(ct);
    public Task<PushInfo> PushAsync(CancellationToken ct = default) => api.PushAsync(ct);
    public Task<PushInfo> SetPushRelayAsync(bool on, CancellationToken ct = default) => api.SetPushRelayAsync(on, ct);
    public Task<string?> TestPushAsync(CancellationToken ct = default) => api.TestPushAsync(ct);
}
