using Rynda.Client;

namespace Rynda.Cli;

static partial class Format
{
    public static string SnapshotWhen(DateTimeOffset at, CliEnvironment env) => When(at, env);

    public static void Snapshot(TextWriter o, SnapshotManifest m, SnapshotView v, CliEnvironment env)
    {
        o.WriteLine($"Снимок состояния — {When(m.CreatedAt, env)} ({Safe(m.App)})");
        o.WriteLine($"Открыт экран: {SectionText(m.Section)}{(m.Server is null ? "" : $" · сервер {Safe(m.Server)}")} · график за {Safe(m.Range)}");
        if (v.Missing.Count > 0) o.WriteLine($"В снимке нет: {Safe(SnapshotArchive.MissingText(v.Missing))}");
        o.WriteLine($"Серверы: {v.Servers.Count(s => s.Online)} из {v.Servers.Count} в сети");
        foreach (var s in v.Servers)
        {
            var state = !s.Online ? "нет связи" : s.Healthy ? "в сети" : string.Join("; ", s.Problems.Select(Safe));
            o.WriteLine($"  {Mark(s)} {Safe(s.Id),-6} {Safe(s.Title)} — {state}");
        }
        o.WriteLine(v.ServiceCounts is { } sc ? $"Сервисы и сайты: отвечают {sc.Up} из {sc.Total}" : "Сервисы и сайты: в снимке нет");
        o.WriteLine($"Алерты: срабатывают {v.Alerts.Firing.Count} · ожидают {v.Alerts.Pending.Count} · заглушены {v.Alerts.Silenced.Count}");
        o.WriteLine(v.IncidentCounts is { } ic ? $"Инциденты: {ic.Total}, открыто {ic.Open}{(ic.Unknown > 0 ? $", не подтверждено {ic.Unknown}" : "")}" : "Инциденты: в снимке нет");
    }

    static string SectionText(string section) => section switch
    {
        "servers" => "серверы", "services" => "сервисы", "sites" => "сайты", "alerts" => "алерты", "history" => "история",
        _ => "настройки",
    };
}
