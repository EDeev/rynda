using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Summary(TextWriter o, SummaryResponse summary, DateTimeOffset at, CliEnvironment env)
    {
        o.WriteLine($"Сводка Rynda · {TimeZoneInfo.ConvertTime(at, env.Zone):HH:mm}");
        Write("Серверы", summary.Servers, ServerOverview);
        Write("Сервисы", summary.Services, ServiceOverview);
        Write("Сертификаты", summary.Certificates, certs => CertificateOverview(certs, at));
        Write("Алерты", summary.Alerts, AlertOverview);

        void Write<T>(string title, SummarySection<T> section, Func<T, string> format)
        {
            var description = section.Data is { } data ? format(data.Value) : $"нет данных · {Safe(section.Reason)}";
            if (section.Data is { Origin: DataOrigin.Cache } saved) description += $" · из кеша, {When(saved.At, env)}";
            else if (section.Data is { Origin: DataOrigin.Live } current &&
                current.At.UtcTicks / TimeSpan.TicksPerMinute != at.UtcTicks / TimeSpan.TicksPerMinute)
                description += $" · данные от {When(current.At, env)}";
            o.WriteLine($"{title,-14}{description}");
        }
    }

    static string ServerOverview(ServersResponse response)
    {
        if (response.Servers.Count == 0) return response.Hidden > 0 ? "все серверы скрыты" : "мониторинг не прислал серверы";
        var available = response.Servers.Count(x => x.Online && !x.NoData);
        return WithDetails($"{available} из {response.Servers.Count} в сети", response.Servers
            .OrderBy(s => !s.Online && !s.NoData).Select(Detail).OfType<string>());

        static string? Detail(ServerStatus server)
        {
            var id = Safe(server.Id);
            if (server.NoData) return $"{id}: нет данных мониторинга";
            if (!server.Online) return $"{id}: нет связи";
            var missing = Thresholds.MissingServerMetrics(server);
            return missing.Count > 0 ? $"{id}: нет данных ({string.Join(", ", missing)})" : null;
        }
    }

    static string ServiceOverview(ServicesResponse response)
    {
        var targets = response.Services.Select(s => (s.Title, s.Up)).Concat(response.Sites.Select(s => (s.Title, s.Up))).ToArray();
        if (targets.Length == 0) return "мониторинг не прислал сервисы и сайты";
        var down = targets.Where(x => x.Up == false).Select(x => Safe(x.Title)).ToArray();
        var unknown = targets.Where(x => x.Up is null).Select(x => Safe(x.Title)).ToArray();
        var lines = new List<string>();
        if (down.Length > 0) lines.Add(WithDetails($"{down.Length} не {(down.Length == 1 ? "отвечает" : "отвечают")}", down));
        if (unknown.Length > 0) lines.Add(WithDetails($"нет данных проверки для {unknown.Length}", unknown));
        return lines.Count == 0 ? "все отвечают" : string.Join(" · ", lines);
    }

    static string CertificateOverview(IReadOnlyList<CertInfo> certs, DateTimeOffset at)
    {
        if (certs.Count == 0) return "мониторинг не прислал сертификаты";
        var byExpiry = certs.OrderBy(c => c.ExpiresAt).ToArray();
        var expired = byExpiry.Where(c => c.ExpiresAt <= at).ToArray();
        var soon = byExpiry.Where(c => c.ExpiresAt > at && SiteStatus.CertWarning(c.ExpiresAt, at)).ToArray();
        var lines = new List<string>();
        if (expired.Length > 0)
            lines.Add(WithDetails($"{expired.Length} {(expired.Length == 1 ? "истёк" : "истекли")}", expired.Select(c => Host(c.Url))));
        if (soon.Length > 0)
            lines.Add(WithDetails($"{soon.Length} {(soon.Length == 1 ? "истекает" : "истекают")} за {Thresholds.CertDays} дней",
                soon.Select(c => $"{Host(c.Url)} ({DaysLeft(c.ExpiresAt)})")));
        return lines.Count == 0 ? $"нет истекающих за {Thresholds.CertDays} дней" : string.Join(" · ", lines);

        string DaysLeft(DateTimeOffset ends) => (ends - at).TotalDays is < 1 ? "меньше суток" : $"{(int)(ends - at).TotalDays} дн.";
        static string Host(string url) => Safe(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : url);
    }

    static string AlertOverview(AlertsResponse response) =>
        $"{response.Firing.Count} {(response.Firing.Count == 1 ? "активен" : "активны")} · "
        + $"{response.Pending.Count} {(response.Pending.Count == 1 ? "ожидает" : "ожидают")} · "
        + $"{response.Silenced.Count} {(response.Silenced.Count == 1 ? "заглушён" : "заглушены")}";

    static string WithDetails(string headline, IEnumerable<string> details)
    {
        const int limit = 3;
        var items = details.ToArray();
        if (items.Length == 0) return headline;
        var shown = string.Join(", ", items.Take(limit));
        return items.Length > limit ? $"{headline} · {shown} и ещё {items.Length - limit}" : $"{headline} · {shown}";
    }
}
