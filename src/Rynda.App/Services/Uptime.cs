using System.Text.RegularExpressions;
using Rynda.App.Controls;
using Rynda.Core;

namespace Rynda.App.Services;

public enum UptimeKind { Service, Site, Other }

/* Один период простоя или ухудшения: слитые пересекающиеся события. Rules — правила, что сработали в нём */
public sealed record UptimeInterval(DateTimeOffset Start, DateTimeOffset End, bool Open, bool IsDown, IReadOnlyList<string> Rules)
{
    /* В истории под этим периодом были пропуски наблюдения: границы и длительность неточные */
    public bool Approx { get; init; }
    public double Minutes => (End - Start).TotalMinutes;
}

/* Сутки на ленте: простой и ухудшение в минутах, число срабатываний, цвет столбика */
public sealed record UptimeDay(DateTimeOffset Start, double DownMinutes, double DegradedMinutes, int Events, DayState State);

/* Сервис, сайт или «Прочее» (то, чего нет в нынешнем списке) с рассчитанной доступностью за окно.
   Group — код сервера, "ports" (порты и адреса без сервера), "bases" (базы), "none" (служба без сервера), "sites" или "other". Up — ответ проверки сейчас (для сервисов и сайтов) */
public sealed record UptimeItem(string Key, UptimeKind Kind, string Name, string Sub, string? Server, string Group, string? Url,
    double? ResponseMs, double? CertDaysLeft)
{
    /* Ответ проверки сейчас: true / false / null (проверки нет); для «Прочего» всегда null */
    public bool? Up { get; init; }
    public IReadOnlyList<UptimeDay> Days { get; init; } = [];
    public IReadOnlyList<UptimeInterval> Intervals { get; init; } = [];   // новые сверху
    public double DownMinutes { get; init; }
    public double Availability { get; init; } = 100;
    public int Failures { get; init; }
    /* Среднее по закрытым периодам без пропусков истории */
    public double? MeanRecoveryMinutes { get; init; }
    public DateTimeOffset? LastFailure { get; init; }
    /* Не отвечает сейчас: открытый алерт недоступности или проверка показывает «не отвечает» (Up = false) */
    public bool NowDown { get; init; }
    /* Проверки нет (Up = null) и своего открытого алерта тоже: это не «в норме» и не «упало» */
    public bool NowNoData { get; init; }
    public bool NowDegraded { get; init; }
    /* Сервер молчит, а своего алерта у элемента нет: последние сутки — «нет данных» */
    public bool Stale { get; init; }
    public bool HasProblems => Failures > 0;
    public IReadOnlyList<UptimeInterval> Down => Intervals.Where(i => i.IsDown).ToList();
}

/* Сводка только по нынешним сервисам и сайтам (без «Прочего»). DownMinutes — время, когда не работало хоть что-то:
   интервалы всех объединены, а не сложены */
public sealed record UptimeSummary(int Count, double Availability, int Failures, double DownMinutes, double? AverageResponseMs, int NowDown,
    int NoData = 0);

public sealed record UptimeReport(DateTimeOffset Now, DateTimeOffset WindowStart, IReadOnlyList<UptimeItem> Items, UptimeSummary Summary,
    int MissingMinutes = 0, bool Incomplete = false)
{
    /* Без проверки сейчас (и без своего алерта) — для нейтральной плашки на главной */
    public IEnumerable<UptimeItem> NoDataItems => Current.Where(i => i.NowNoData && !i.NowDown);
    public UptimeItem? Find(string key) => Items.FirstOrDefault(i => i.Key == key);
    /* Нынешние сервисы и сайты */
    public IEnumerable<UptimeItem> Current => Items.Where(i => i.Kind != UptimeKind.Other);
    /* Не отвечают прямо сейчас — для чипов главной карточки «Сервисы и сайты» */
    public IEnumerable<UptimeItem> NowDownItems => Current.Where(i => i.NowDown);
}

/* Расчёт доступности по истории алертов (порт функций макета mapEvent / merge / computeSvc).
   Вызов для главной карточки:  Uptime.Compute(services, history).Summary  и  .NowDownItems */
public static partial class Uptime
{
    public const int WindowDays = 30;
    /* Сутки с простоем от 20 минут — красные */
    public const double BadDayMinutes = 20;
    static readonly HashSet<string> DownRules = ["TargetDown", "BlackboxProbeFailed", "HttpBadStatus"];

    /* Недоступность: правила из списка, критичные и всё, что кончается на Down; остальное — ухудшение */
    public static bool IsDown(string rule, string severity) =>
        DownRules.Contains(rule) || severity == "critical" || rule.EndsWith("Down", StringComparison.Ordinal);

    /* Хост сайта вместе с путём без хвостового «/»: ключ сайта и цель его событий */
    public static string HostOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        var path = u.AbsolutePath.Length > 1 ? u.AbsolutePath.TrimEnd('/') : "";
        return u.Authority + path;
    }

    /* Сервер API старше 2.0 не говорит, чьё это событие, и в старых снимках этого тоже нет: сайт узнаём по адресу, остальное -
       по серверу и порту в цели. Подошло несколько - не угадываем */
    [GeneratedRegex(@"^([\w.-]+):(\d+)( \(SSH\))?$")] private static partial Regex PortTarget();
    static readonly Dictionary<string, string> Exporters = new() { ["9100"] = "node", ["9180"] = "caddy", ["9187"] = "postgres" };

    static int? ByTarget(AlertHistoryEvent e, IReadOnlyList<(UptimeItem Item, List<AlertHistoryEvent> Events)> items)
    {
        Func<UptimeItem, bool> fits = i => i.Kind == UptimeKind.Site && HostOf(i.Url!) == e.Target;
        if (PortTarget().Match(e.Target) is { Success: true } m && (m.Groups[3].Success ? "ssh/" : Exporters.GetValueOrDefault(m.Groups[2].Value)) is { } kind)
            fits = i => i.Server == m.Groups[1].Value && i.Key.StartsWith(kind, StringComparison.Ordinal);
        var found = Enumerable.Range(0, items.Count).Where(i => fits(items[i].Item)).Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /* Слияние событий в периоды: обрезка по началу окна, минимум минута, пересекающиеся и соприкасающиеся — в один */
    public static List<UptimeInterval> Merge(IEnumerable<(DateTimeOffset Start, DateTimeOffset End, bool Open, string Rule, bool Gaps)> events,
        DateTimeOffset windowStart, bool down)
    {
        var list = events
            .Select(e => (S: e.Start > windowStart ? e.Start : windowStart,
                          E: Max(e.End, e.Start.AddMinutes(1)), e.Open, e.Rule, e.Gaps))
            .Where(x => x.E > windowStart)
            .OrderBy(x => x.S)
            .ToList();
        var result = new List<(DateTimeOffset S, DateTimeOffset E, bool Open, HashSet<string> Rules, bool Gaps)>();
        foreach (var x in list)
        {
            if (result.Count > 0 && x.S <= result[^1].E)
            {
                var l = result[^1];
                l.Rules.Add(x.Rule);
                result[^1] = (l.S, Max(l.E, x.E), l.Open || x.Open, l.Rules, l.Gaps || x.Gaps);
            }
            else result.Add((x.S, x.E, x.Open, [x.Rule], x.Gaps));
        }
        return result.Select(r => new UptimeInterval(r.S, r.E, r.Open, down, r.Rules.ToList()) { Approx = r.Gaps }).ToList();
    }

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    static double Overlap(IEnumerable<UptimeInterval> ivs, DateTimeOffset a, DateTimeOffset b) =>
        ivs.Sum(x => Math.Max(0, ((x.End < b ? x.End : b) - (x.Start > a ? x.Start : a)).TotalMinutes));

    /* silentServers — серверы, которые не отвечают (по списку серверов): у их элементов без своего алерта последние сутки
       серые, «нет данных» */
    public static UptimeReport Compute(ServicesResponse services, AlertHistoryResponse history,
        IReadOnlyCollection<string>? silentServers = null)
    {
        var now = history.To;
        var dayStarts = Enumerable.Range(0, WindowDays).Select(i => LocalClock.DayStart(now, i - WindowDays + 1)).ToList();
        var d0 = dayStarts[0];
        var silent = silentServers ?? [];

        var items = new List<(UptimeItem Item, List<AlertHistoryEvent> Events)>();
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);   // номер службы или сайта → его место в списке
        var extra = new Dictionary<string, int>(StringComparer.Ordinal);  // «Прочее»

        foreach (var s in services.Services)
        {
            if (!byId.TryAdd(s.Id, items.Count)) continue;
            var name = s.Server is null ? s.Title : s.Title.LastIndexOf(" · ", StringComparison.Ordinal) is > 0 and var cut ? s.Title[..cut] : s.Title;
            var group = s.Server ?? (s.Id.StartsWith("ssh/", StringComparison.Ordinal) ? "ports" : s.Id.StartsWith("db/", StringComparison.Ordinal) ? "bases" : "none");
            items.Add((new(s.Id, UptimeKind.Service, name, "", s.Server, group, null, null, null) { Up = s.Up }, []));
        }
        /* Ключ сайта — короткий адрес; у двух сайтов он совпал (http и https) — полный */
        var sites = services.Sites.DistinctBy(s => s.Id).ToList();
        var twice = sites.GroupBy(s => HostOf(s.Id)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var s in sites)
        {
            if (!byId.TryAdd(s.Id, items.Count)) continue;
            var host = HostOf(s.Id);
            items.Add((new(twice.Contains(host) ? s.Id : host, UptimeKind.Site, s.Title, "", null, "sites", s.Id, s.ResponseMs, s.CertDaysLeft(now)) { Up = s.Up }, []));
        }

        const string Other = "other:";
        var listed = items.ToList();
        foreach (var e in history.Events)
        {
            var named = e.Item is { } own && own.StartsWith(Other, StringComparison.Ordinal);
            if (!named && (e.Item is { } id && byId.TryGetValue(id, out var at) ? at : history.ItemsKnown ? (int?)null : ByTarget(e, listed)) is { } found)
            {
                items[found].Events.Add(e);
                continue;
            }
            var name = named ? e.Item![Other.Length..] : e.Target.Length > 0 ? e.Target : e.Rule;
            if (!extra.TryGetValue(name, out var idx))
            {
                extra[name] = idx = items.Count;
                items.Add((new(Other + name, UptimeKind.Other, name, named ? Tr("отдельная проверка") : Tr("нет в текущем списке"), null, "other", null, null, null), []));
            }
            items[idx].Events.Add(e);
        }

        var windowMinutes = (now - d0).TotalMinutes;
        var computed = items.Select(x =>
        {
            var it = x.Item;
            (DateTimeOffset, DateTimeOffset, bool, string, bool) Ev(AlertHistoryEvent e) => (e.Start, e.Open ? now : e.End, e.Open, e.Rule, e.HasGaps);
            var down = Merge(x.Events.Where(e => IsDown(e.Rule, e.Severity)).Select(Ev), d0, true);
            var deg = Merge(x.Events.Where(e => !IsDown(e.Rule, e.Severity)).Select(Ev), d0, false);
            var days = dayStarts.Select((ds, n0) =>
            {
                var de = n0 + 1 < dayStarts.Count ? dayStarts[n0 + 1] : LocalClock.DayStart(now, 1);
                var dm = Overlap(down, ds, de);
                var gm = Overlap(deg, ds, de);
                var n = x.Events.Count(e => e.Start >= ds && e.Start < de);
                return new UptimeDay(ds, dm, gm, n, dm >= BadDayMinutes ? DayState.Bad : dm > 0 || gm > 0 ? DayState.Warn : DayState.Ok);
            }).ToList();
            var downMin = down.Sum(i => i.Minutes);
            var isCurrent = it.Kind != UptimeKind.Other;
            var openDown = down.Any(i => i.Open);
            /* Проверка говорит «не отвечает», а алерт ещё в ожидании (for) — всё равно не отвечает */
            var nowDown = openDown || (isCurrent && it.Up == false);
            var noData = isCurrent && it.Up is null && !nowDown;
            var stale = it.Server is { } srv && silent.Contains(srv) && !nowDown && it.Kind == UptimeKind.Service;
            if (stale) days[^1] = days[^1] with { State = DayState.None };
            var closed = down.Where(i => !i.Open && !i.Approx).ToList();   // с пропусками истории длительность неточная
            return it with
            {
                Days = days,
                Intervals = down.Concat(deg).OrderByDescending(i => i.Start).ToList(),
                DownMinutes = downMin,
                Availability = 100 * (1 - downMin / windowMinutes),
                Failures = down.Count,
                MeanRecoveryMinutes = closed.Count > 0 ? closed.Average(i => i.Minutes) : null,
                LastFailure = down.Count > 0 ? down.Max(i => i.Start) : null,
                NowDown = nowDown,
                NowNoData = noData,
                NowDegraded = deg.Any(i => i.Open),
                Stale = stale,
            };
        }).ToList();

        var current = computed.Where(i => i.Kind != UptimeKind.Other).ToList();
        var wall = Merge(current.SelectMany(i => i.Down).Select(i => (i.Start, i.End, i.Open, "", i.Approx)), d0, true);
        var ms = current.Where(i => i.Kind == UptimeKind.Site && i.ResponseMs is not null).Select(i => i.ResponseMs!.Value).ToList();
        var summary = new UptimeSummary(current.Count, current.Count == 0 ? 100 : current.Average(i => i.Availability),
            current.Sum(i => i.Failures), wall.Sum(i => i.Minutes), ms.Count > 0 ? ms.Average() : null, current.Count(i => i.NowDown),
            current.Count(i => i.NowNoData));
        // null — API не смог подтвердить полноту наблюдения: это «неизвестно», а не «пропусков нет»
        var missing = history.MissingMinutes ?? 0;
        return new UptimeReport(now, d0, computed, summary, missing,
            history.MissingMinutes is null or > 0 || history.Events.Any(e => e.HasGaps));
    }
}

/* Русские описания правил и форматирование чисел для экранов сервисов */
public static partial class UptimeText
{
    const string Nbsp = " ";
    [GeneratedRegex(@"«\{\{[^}]*\}\}»")] private static partial Regex QuotedPlaceholder();
    [GeneratedRegex(@"\{\{[^}]*\}\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"\s{2,}")] private static partial Regex Spaces();

    /* Описание правила из правил алертов (без подстановок вроде {{ $labels.job }}); нет такого — само имя */
    public static string Describe(string rule, IReadOnlyDictionary<string, string>? descriptions)
    {
        if (descriptions is null || !descriptions.TryGetValue(rule, out var d)) return rule;
        d = QuotedPlaceholder().Replace(d, "");
        d = Placeholder().Replace(d, "…");
        return Spaces().Replace(d, " ").Replace(" ,", ",");
    }

    /* «98,80 %», у почти ста — «100 %»; пробел неразрывный, число не рвётся при переносе */
    public static string Percent(double v) =>
        v >= 99.995 ? "100" + Nbsp + "%" : Decimal(v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)) + Nbsp + "%";

    /* «< 1 мин», «45 мин», «3 ч 5 мин», «2 д 20 ч» */
    public static string Duration(double minutes)
    {
        var m = (int)Math.Round(minutes, MidpointRounding.AwayFromZero);
        if (m < 1) return "< 1" + Nbsp + Tr("мин");
        if (m < 60) return m + Nbsp + Tr("мин");
        var h = m / 60;
        var mm = m % 60;
        if (h < 24) return h + Nbsp + Tr("ч") + (mm > 0 ? " " + mm + Nbsp + Tr("мин") : "");
        var d = h / 24;
        var hh = h % 24;
        return d + Nbsp + Tr("д") + (hh > 0 ? " " + hh + Nbsp + Tr("ч") : "");
    }

    static string[] MonthsGen =>
        [Tr("января"), Tr("февраля"), Tr("марта"), Tr("апреля"), Tr("мая"), Tr("июня"), Tr("июля"), Tr("августа"), Tr("сентября"), Tr("октября"), Tr("ноября"), Tr("декабря")];
    static string[] MonthsShort =>
        [Tr("янв"), Tr("февр"), Tr("мар"), Tr("апр"), Tr("мая"), Tr("июн"), Tr("июл"), Tr("авг"), Tr("сент"), Tr("окт"), Tr("нояб"), Tr("дек")];

    /* Дата: «2 декабря» и коротко «2 дек» */
    public static string DayLong(DateTimeOffset t) { var m = LocalClock.At(t); return $"{m.Day} {MonthsGen[m.Month - 1]}"; }
    public static string DayShort(DateTimeOffset t) { var m = LocalClock.At(t); return $"{m.Day} {MonthsShort[m.Month - 1]}"; }
    public static string Clock(DateTimeOffset t) => LocalClock.At(t).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    public static string DateTime(DateTimeOffset t) => $"{DayShort(t)}, {Clock(t)}";

    /* «1 дек, 07:11 — 07:21» (в тот же день) или «30 нояб, 22:00 — 1 дек, 01:10»; идущий сейчас — «… — сейчас» */
    public static string Range(DateTimeOffset start, DateTimeOffset end, bool open)
    {
        var same = LocalClock.At(start).Date == LocalClock.At(end).Date;
        return $"{DateTime(start)} — {(open ? Tr("сейчас") : same ? Clock(end) : DateTime(end))}";
    }

    /* «1 сбой», «5 сбоев» — по-русски */
    public static string Plural(int n, string one, string few, string many) => Rynda.Core.L.Plural(n, one, few, many);
}
