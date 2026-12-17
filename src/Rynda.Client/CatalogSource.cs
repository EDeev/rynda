using Rynda.Core;

namespace Rynda.Client;

public sealed class CatalogSource(ApiClient api, ResponseCache cache, TimeProvider time)
{
    const string Key = "catalog:full";

    public async Task<(Fetched<CatalogResponse> Data, string? OfflineReason)> ReadAsync(CancellationToken ct = default)
    {
        try
        {
            var request = cache.BeginCatalogRead(Key);
            var catalog = await api.CatalogAsync(ct);
            var at = time.GetUtcNow();
            if (request is { } ticket && cache.PutCatalog(Key, catalog, at, ticket) == CacheWrite.NeedsRefresh &&
                cache.BeginCatalogRead(Key, ticket.CacheId) is { } refresh)
            {
                try
                {
                    catalog = await api.CatalogAsync(ct);
                    at = time.GetUtcNow();
                    if (cache.PutCatalog(Key, catalog, at, refresh) == CacheWrite.NeedsRefresh)
                        cache.CatalogRefreshFailed(Tr("другой запрос сохранил снимок во время повторного чтения"));
                }
                catch (ApiUnavailableException e)
                {
                    cache.CatalogRefreshFailed(Tr($"не удалось подтвердить снимок повторным запросом: {e.Message}"));
                }
            }
            return (new(catalog, at, DataOrigin.Live), null);
        }
        catch (ApiUnavailableException e)
        {
            if (cache.Get<CatalogResponse>(Key) is { } saved) return (new(saved.Value, saved.At, DataOrigin.Cache), e.Message);
            throw;
        }
    }
}
