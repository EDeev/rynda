using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Имена заданий, под которыми Prometheus видит цели, полученные от Rynda */
public static class OwnJobs
{
    public const string Site = "rynda_site", Port = "rynda_port", Node = "node_rynda", Database = "rynda_database";

    public static string Of(WatchKind kind) => kind switch { WatchKind.Site => Site, WatchKind.Port => Port, WatchKind.Database => Database, _ => Node };
}

/* Список записей в памяти: его читают на каждый ответ Prometheus и на каждый экран. База - источник, после правки снимок
   сбрасывается; раз в минуту перечитывается сам */
public sealed class WatchList(IServiceScopeFactory scopes, TimeProvider time)
{
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);
    (DateTimeOffset At, IReadOnlyList<Watch> Items)? snapshot;
    readonly ConcurrentDictionary<Guid, Func<WatchState>> states = new();
    readonly DateTimeOffset startedAt = time.GetUtcNow();
    long askedTicks;

    /* Почему не применился rynda.yml; null - применился или его нет */
    public string? FileProblem { get; set; }

    public async Task<IReadOnlyList<Watch>> GetAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        if (snapshot is { } s && now - s.At < Fresh) return s.Items;
        try
        {
            using var scope = scopes.CreateScope();
            var items = await scope.ServiceProvider.GetRequiredService<RyndaDb>().Watches.AsNoTracking().OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToListAsync(ct);
            snapshot = (now, items);
            foreach (var gone in states.Keys.Except(items.Select(i => i.Id)).ToList()) states.TryRemove(gone, out _);
            return items;
        }
        catch (Exception e) when (snapshot is not null && ErrorHandler.IsDatabaseDown(e))
        {
            return snapshot.Value.Items;   // база прилегла - проверки идут по последнему известному списку
        }
    }

    public void Invalidate() => snapshot = null;

    public WatchState? State(Guid id) => states.GetValueOrDefault(id)?.Invoke();
    /* Состояние складывается при чтении: причина сбоя в нём - на языке того, кто спросил */
    public void Report(Guid id, Func<WatchState> state) => states[id] = state;
    public void Forget(Guid id) => states.TryRemove(id, out _);

    /* Prometheus спросил список целей */
    public void Asked(string token)
    {
        AskedWith = token;
        Interlocked.Exchange(ref askedTicks, time.GetUtcNow().UtcTicks);
    }
    /* Отпечаток токена, с которым Prometheus приходил в последний раз: после выдачи нового прежний приход ничего не доказывает */
    public string? AskedWith { get; private set; }

    public DateTimeOffset? AskedAt => Interlocked.Read(ref askedTicks) is > 0 and var t ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    public bool? Connected
    {
        get
        {
            var now = time.GetUtcNow();
            if (AskedAt is { } at) return now - at < TimeSpan.FromMinutes(5);
            return now - startedAt < TimeSpan.FromMinutes(3) ? null : false;
        }
    }
}
