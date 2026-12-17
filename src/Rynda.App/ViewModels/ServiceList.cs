using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Фильтр вида: все, только сервисы, только сайты, только с проблемами (был хоть один сбой) */
public enum ServiceFilter { All, Services, Sites, Problems }

/* Строка списка сервисов: всё, что нужно показать, уже посчитано */
public sealed class ServiceRow(UptimeItem item)
{
    public UptimeItem Item { get; } = item;
    public string Key => Item.Key;
    public string Name => Item.Name;
    public string Sub => Item.Sub;
    public bool HasSub => Item.Sub.Length > 0;
    public bool IsSite => Item.Kind == UptimeKind.Site;
    public string? Ms { get; init; }
    public string? Cert { get; init; }
    public bool CertWarn { get; init; }
    public bool CertBad { get; init; }
    public bool HasCert => Cert is not null;
    public IReadOnlyList<DayState> Days { get; init; } = [];
    public IReadOnlyList<string> DayLabels { get; init; } = [];
    public string Availability { get; init; } = "";
    public bool AvailabilityWarn { get; init; }
    public bool AvailabilityBad { get; init; }
    public bool DotBad => Item.NowDown;
    public bool DotOff => (Item.Stale || Item.NowNoData) && !Item.NowDown;
    public bool DotWarn => Item.NowDegraded && !Item.NowDown && !Item.Stale && !Item.NowNoData;
}

public sealed record ServiceGroup(string Title, int Count, string? Note, IReadOnlyList<ServiceRow> Rows);

/* Отбор и группировка списка: чистые функции, без интерфейса (под тесты) */
public static class ServiceList
{
    public static bool Matches(UptimeItem i, ServiceFilter kind, string server) =>
        kind switch
        {
            ServiceFilter.Services => i.Kind == UptimeKind.Service,
            ServiceFilter.Sites => i.Kind == UptimeKind.Site,
            ServiceFilter.Problems => i.HasProblems,
            _ => true,
        } && (server == "all" || i.Server == server);

    /* Число элементов под каждый вид фильтра (при выбранном сервере счётчики не меняются — как в макете) */
    public static int Count(IEnumerable<UptimeItem> items, ServiceFilter kind) => items.Count(i => Matches(i, kind, "all"));

    /* Группы: по серверам (в порядке списка серверов), затем службы и порты без сервера, «Сайты» и «Прочее». Внутри — упавшие сверху, потом по имени */
    public static List<ServiceGroup> Group(IEnumerable<UptimeItem> items, IReadOnlyList<ServerStatus> servers, Func<UptimeItem, ServiceRow> row)
    {
        var list = items.ToList();
        var codes = servers.Select(s => s.Id).ToList();
        foreach (var c in list.Where(i => i.Kind == UptimeKind.Service).Select(i => i.Server).OfType<string>())
            if (!codes.Contains(c)) codes.Add(c);

        var groups = new List<ServiceGroup>();
        void Add(string title, string? note, IEnumerable<UptimeItem> its)
        {
            var sorted = its.OrderByDescending(i => i.NowDown).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (sorted.Count > 0) groups.Add(new ServiceGroup(title, sorted.Count, note, sorted.Select(row).ToList()));
        }
        foreach (var code in codes)
        {
            var title = servers.FirstOrDefault(s => s.Id == code)?.Title;
            Add(title is null ? code.ToUpperInvariant() : $"{code.ToUpperInvariant()} · {title}", null,
                list.Where(i => i.Kind == UptimeKind.Service && i.Server == code));
        }
        Add(Tr("Без сервера"), null, list.Where(i => i.Kind == UptimeKind.Service && i.Group == "none"));
        Add(Tr("Базы"), null, list.Where(i => i.Kind == UptimeKind.Service && i.Group == "bases"));
        Add(Tr("Порты и адреса"), null, list.Where(i => i.Kind == UptimeKind.Service && i.Group == "ports"));
        Add(Tr("Сайты"), null, list.Where(i => i.Kind == UptimeKind.Site));
        Add(Tr("Прочее"), Tr("проверки и цели, которых нет в текущем списке"), list.Where(i => i.Kind == UptimeKind.Other));
        return groups;
    }
}
