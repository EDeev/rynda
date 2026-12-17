using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Summary(TextWriter o, SummaryResponse summary, DateTimeOffset at, CliEnvironment env)
    {
        o.WriteLine(Tr($"Сводка Rynda · {TimeZoneInfo.ConvertTime(at, env.Zone):HH:mm}"));
        Write(Tr("Серверы"), summary.Servers, ServerOverview);
        Write(Tr("Сервисы"), summary.Services, ServiceOverview);
        Write(Tr("Сертификаты"), summary.Certificates, certs => CertificateOverview(certs, at));
        Write(Tr("Алерты"), summary.Alerts, AlertOverview);

        void Write<T>(string title, SummarySection<T> section, Func<T, string> format)
        {
            var description = section.Data is { } data ? format(data.Value) : Tr($"нет данных · {Safe(section.Reason)}");
            if (section.Data is { Origin: DataOrigin.Cache } saved) description += Tr($" · из кеша, {When(saved.At, env)}");
            else if (section.Data is { Origin: DataOrigin.Live } current &&
                current.At.UtcTicks / TimeSpan.TicksPerMinute != at.UtcTicks / TimeSpan.TicksPerMinute)
                description += Tr($" · данные от {When(current.At, env)}");
            o.WriteLine($"{title,-14}{description}");
        }
    }

    static string ServerOverview(ServersResponse response)
    {
        if (response.Servers.Count == 0) return response.Hidden > 0 ? Tr("все серверы скрыты") : Tr("мониторинг не прислал серверы");
        var available = response.Servers.Count(x => x.Online && !x.NoData);
        return WithDetails(Tr($"{available} из {response.Servers.Count} в сети"), response.Servers
            .OrderBy(s => !s.Online && !s.NoData && !s.Waiting).Select(Detail).OfType<string>());

        static string? Detail(ServerStatus server)
        {
            var id = Safe(server.Id);
            if (server.Waiting) return Tr($"{id}: ждём первых данных");
            if (server.NoData) return Tr($"{id}: нет данных мониторинга");
            if (!server.Online) return Tr($"{id}: нет связи");
            var missing = Thresholds.MissingServerMetrics(server);
            return missing.Count > 0 ? Tr($"{id}: нет данных ({string.Join(", ", missing)})") : null;
        }
    }

    static string ServiceOverview(ServicesResponse response)
    {
        var targets = response.Services.Select(s => (s.Title, s.Up)).Concat(response.Sites.Select(s => (s.Title, s.Up))).ToArray();
        if (targets.Length == 0) return Tr("мониторинг не прислал сервисы и сайты");
        var down = targets.Where(x => x.Up == false).Select(x => Safe(x.Title)).ToArray();
        var unknown = targets.Where(x => x.Up is null).Select(x => Safe(x.Title)).ToArray();
        var lines = new List<string>();
        if (down.Length > 0) lines.Add(WithDetails(Tr($"{down.Length} не {(down.Length == 1 ? Tr("отвечает") : Tr("отвечают"))}"), down));
        if (unknown.Length > 0) lines.Add(WithDetails(Tr($"нет данных проверки для {unknown.Length}"), unknown));
        return lines.Count == 0 ? Tr("все отвечают") : string.Join(" · ", lines);
    }

    static string CertificateOverview(IReadOnlyList<CertInfo> certs, DateTimeOffset at)
    {
        if (certs.Count == 0) return Tr("мониторинг не прислал сертификаты");
        var byExpiry = certs.OrderBy(c => c.ExpiresAt).ToArray();
        var expired = byExpiry.Where(c => c.ExpiresAt <= at).ToArray();
        var soon = byExpiry.Where(c => c.ExpiresAt > at && SiteStatus.CertWarning(c.ExpiresAt, at)).ToArray();
        var lines = new List<string>();
        if (expired.Length > 0)
            lines.Add(WithDetails($"{expired.Length} {(expired.Length == 1 ? Tr("истёк") : Tr("истекли"))}", expired.Select(c => Host(c.Url))));
        if (soon.Length > 0)
            lines.Add(WithDetails(Tr($"{soon.Length} {(soon.Length == 1 ? Tr("истекает") : Tr("истекают"))} за {Thresholds.CertDays} дней"),
                soon.Select(c => $"{Host(c.Url)} ({DaysLeft(c.ExpiresAt)})")));
        return lines.Count == 0 ? Tr($"нет истекающих за {Thresholds.CertDays} дней") : string.Join(" · ", lines);

        string DaysLeft(DateTimeOffset ends) => (ends - at).TotalDays is < 1 ? Tr("меньше суток") : Tr($"{(int)(ends - at).TotalDays} дн.");
        static string Host(string url) => Safe(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : url);
    }

    static string AlertOverview(AlertsResponse response) =>
        $"{response.Firing.Count} {(response.Firing.Count == 1 ? Tr("активен") : Tr("активны"))} · "
        + $"{response.Pending.Count} {(response.Pending.Count == 1 ? Tr("ожидает") : Tr("ожидают"))} · "
        + $"{response.Silenced.Count} {(response.Silenced.Count == 1 ? Tr("заглушён") : Tr("заглушены"))}";

    static string WithDetails(string headline, IEnumerable<string> details)
    {
        const int limit = 3;
        var items = details.ToArray();
        if (items.Length == 0) return headline;
        var shown = string.Join(", ", items.Take(limit));
        return items.Length > limit ? Tr($"{headline} · {shown} и ещё {items.Length - limit}") : $"{headline} · {shown}";
    }
}
