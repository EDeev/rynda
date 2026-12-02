using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Services;

/* Всё, что нужно экранам сервисов за один заход: рассчитанная доступность, серверы (названия групп), описания правил
   алертов. Live = false — часть данных из сохранённой копии (At — самое раннее время). Серверы и правила не обязательны:
   нет их — группы подписаны кодами, правила — именами */
public sealed record UptimeSnapshot(UptimeReport Report, IReadOnlyList<ServerStatus> Servers,
    IReadOnlyDictionary<string, string> RuleDescriptions, IReadOnlyDictionary<string, string> RuleSeverities,
    bool Live, DateTimeOffset At)
{
    public static async Task<UptimeSnapshot> LoadAsync(IRyndaData data, CancellationToken ct)
    {
        var services = data.ServicesAsync(ct);
        var history = data.AlertHistoryAsync(Uptime.WindowDays, ct);
        var servers = Optional(data.ServersAsync(ct));
        var rules = Optional(data.AlertRulesAsync(ct));
        var s = await services;
        var h = await history;
        var sv = await servers;
        var r = await rules;
        var silent = sv?.Value.Servers.Where(x => !x.Online).Select(x => x.Id).ToList();
        var report = Uptime.Compute(s.Value, h.Value, silent);
        return new UptimeSnapshot(report, sv?.Value.Servers ?? [],
            r?.Value.Rules.ToDictionary(x => x.Name, x => x.Description) ?? [],
            r?.Value.Rules.ToDictionary(x => x.Name, x => x.Severity) ?? [],
            s.IsLive && h.IsLive, s.At < h.At ? s.At : h.At);
    }

    static async Task<Reply<T>?> Optional<T>(Task<Reply<T>> task)
    {
        try { return await task; }
        catch (ApiUnavailableException) { return null; }
    }
}
