using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Catalog;

internal static class CatalogStatusRegistration
{
    internal static IServiceCollection AddCatalogStatus(this IServiceCollection services)
    {
        services.AddSingleton<CatalogStatusService>();
        services.AddHttpClient(CatalogStatusService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(6))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
        return services;
    }
}

internal sealed partial class CatalogStatusService(
    IHttpClientFactory clients, IOptions<PrometheusOptions> options, IMemoryCache cache)
{
    internal const string HttpClientName = "catalog-http";
    const string BlackboxQuery = "probe_success";
    readonly object cacheLock = new();

    /* Вид проверки ссылки: bb - проверка blackbox из Prometheus; prom - отвечает ли задание Prometheus, выражение только вида
       up{job="имя"}; http - запрос к самой ссылке. Произвольное выражение и чужой адрес не принимаются */
    internal static bool IsAllowed(string url, string kind, string target) => kind switch
    {
        "prom" => JobQuery().IsMatch(target),
        "http" => target == url && CatalogInputs.IsUrl(url),
        _ => false
    };

    [System.Text.RegularExpressions.GeneratedRegex("""^up\{job="[A-Za-z0-9_.:/-]{1,100}"\}\z""")]
    private static partial System.Text.RegularExpressions.Regex JobQuery();

    internal async Task<IReadOnlyDictionary<Guid, CatalogStatus>> ReadAsync(
        IEnumerable<(Guid Id, string CurrentUrl, string? CheckKind, string? CheckTarget)> entries,
        CancellationToken ct)
    {
        var resolved = await Task.WhenAll(entries.Select(async entry =>
            (entry.Id, Status: await ReadStatusAsync(entry.CurrentUrl, entry.CheckKind, entry.CheckTarget, ct))));
        return resolved.ToDictionary(entry => entry.Id, entry => entry.Status);
    }

    async Task<CatalogStatus> ReadStatusAsync(string url, string? kind, string? target, CancellationToken ct)
    {
        if (kind == "bb" && target is not null)
        {
            var probes = await CachedAsync(kind, ReadBlackboxAsync, ct);
            return probes.GetValueOrDefault(target, CatalogStatus.Unknown);
        }

        return kind switch
        {
            "prom" when target is not null && IsAllowed(url, kind, target) => await CachedAsync(target, () => ReadNamedAsync(target), ct),
            "http" when target is not null && IsAllowed(url, kind, target) => await CachedAsync(target, () => ReadHttpAsync(target), ct),
            _ => CatalogStatus.Unknown
        };
    }

    Task<T> CachedAsync<T>(string kind, Func<Task<T>> read, CancellationToken ct)
    {
        var key = (nameof(CatalogStatusService), kind);
        Lazy<Task<T>> result;
        lock (cacheLock)
        {
            result = cache.GetOrCreate(key, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
                return new Lazy<Task<T>>(read);
            })!;
        }

        // Упавшее чтение не держим в кеше 30 секунд: следующий запрос попробует снова.
        var task = result.Value;
        task.ContinueWith(_ =>
        {
            lock (cacheLock)
                if (cache.TryGetValue(key, out Lazy<Task<T>>? current) && ReferenceEquals(current, result)) cache.Remove(key);
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task.WaitAsync(ct);
    }

    async Task<Dictionary<string, CatalogStatus>> ReadBlackboxAsync()
    {
        var rows = await QueryAsync(BlackboxQuery);
        if (rows is null) return [];
        return rows.Where(row => row.Labels.ContainsKey("instance"))
            .GroupBy(row => row.Labels["instance"], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, ReadSamples, StringComparer.Ordinal);
    }

    async Task<CatalogStatus> ReadNamedAsync(string query)
    {
        var rows = await QueryAsync(query);
        if (rows is null) return CatalogStatus.Unknown;
        // Пустой успешный ответ значит, что такого задания больше нет: это остановка, а не «неизвестно».
        return rows.Count == 0 ? CatalogStatus.Down : ReadSamples(rows);
    }

    static CatalogStatus ReadSamples(IEnumerable<PromSample> rows)
    {
        // Если цель попала в несколько заданий, рабочий ряд не скрывает ряд с подтверждённым сбоем.
        var status = CatalogStatus.Unknown;
        foreach (var row in rows)
        {
            if (row.Value == 0) return CatalogStatus.Down;
            if (row.Value == 1) status = CatalogStatus.Ok;
        }

        return status;
    }

    async Task<IReadOnlyList<PromSample>?> QueryAsync(string query)
    {
        using var client = clients.CreateClient(MetricsService.HttpClientName);
        var prometheus = new PrometheusClient(client, options);
        try
        {
            return await prometheus.QueryAsync(query, CancellationToken.None);
        }
        catch (PrometheusUnavailableException)
        {
            return null;
        }
    }

    async Task<CatalogStatus> ReadHttpAsync(string url)
    {
        using var client = clients.CreateClient(HttpClientName);
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            // Отказ в доступе означает, что сайт отвечает. Переадресации не выполняются: запрос остаётся на адресе ссылки.
            return (int)response.StatusCode < 500 ? CatalogStatus.Ok : CatalogStatus.Down;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            return CatalogStatus.Down;
        }
    }
}
