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
   Group — код сервера, "sites" или "other". Up — ответ проверки сейчас (для сервисов и сайтов) */
public sealed record UptimeItem(string Key, UptimeKind Kind, string Name, string Sub, string? Server, string Group, string? Url,
    double? ResponseMs, double? CertDaysLeft)
{
    /* Ответ проверки сейчас: true / false / null (проверки нет); для «Прочего» всегда null */
    public bool? Up { get; init; }
    public string? InstanceId { get; init; }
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
    static readonly TimeSpan Moscow = TimeSpan.FromHours(3);
    static readonly HashSet<string> DownRules = ["TargetDown", "BlackboxProbeFailed", "HttpBadStatus", "WgEasyDown"];

    /* Недоступность: правила из списка, критичные и всё, что кончается на Down; остальное — ухудшение */
    public static bool IsDown(string rule, string severity) =>
        DownRules.Contains(rule) || severity == "critical" || rule.EndsWith("Down", StringComparison.Ordinal);

    /* Начало московских суток, в которые попадает момент t (Москва — UTC+3 без перевода часов) */
    public static DateTimeOffset MoscowDay(DateTimeOffset t)
    {
        var local = t.ToOffset(Moscow);
        return new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, Moscow);
    }

    /* Хост сайта вместе с путём без хвостового «/»: ключ сайта и цель его событий */
    public static string HostOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        var path = u.AbsolutePath.Length > 1 ? u.AbsolutePath.TrimEnd('/') : "";
        return u.Authority + path;
    }

    static readonly Dictionary<string, string> WgMap = new()
    {
        ["wg.deev.su"] = "wg-easy", ["prgwg.deev.su"] = "wg-easy-prg", ["sgpwg.deev.su"] = "wg-easy-sgp",
    };

    [GeneratedRegex(@"^(\w+):31415 \(SSH\)$")] private static partial Regex SshTarget();
    [GeneratedRegex(@"^(\w+):9100$")] private static partial Regex NodeTarget();
    [GeneratedRegex(@"^(\w+):9180$")] private static partial Regex CaddyTarget();

    /* Ключ сервиса или сайта, которому принадлежит событие; не опознанное — "other:<цель>". hosts — хосты сайтов */
    public static string MapEvent(string rule, string target, ISet<string> hosts)
    {
        if (rule is "VpnEntryDown" or "VpnEntryDownExtra" or "VpnSubscriptionUnavailable") return "remnawave_msk";
        if (rule == "VpnProbeBroken") return "other:vpnprobe";
        if (rule == "VpnBotDownloadLinkBroken") return "other:botlinks";
        if (rule.StartsWith("Davi", StringComparison.Ordinal)) return "davi.deev.su";
        if (rule.StartsWith("Llmgw", StringComparison.Ordinal)) return "llmgw";
        if (rule.StartsWith("YDisk", StringComparison.Ordinal)) return "panel";
        if (rule is "TargetDown" or "WgEasyDown" && WgMap.TryGetValue(target, out var wg)) return wg;
        if (SshTarget().Match(target) is { Success: true } ssh) return "blackbox_ssh:" + ssh.Groups[1].Value;
        if (NodeTarget().Match(target) is { Success: true } node) return "node_" + node.Groups[1].Value;
        if (CaddyTarget().Match(target) is { Success: true } caddy) return "caddy_" + caddy.Groups[1].Value;
        switch (target)
        {
            case "dorm:9187": return "postgresql_dorm";
            case "dorm:443": return "caddy_dorm";
            case "msk:3001": return "remnawave_msk";
            case "git.deev.su:27182": return "blackbox_ssh:git";
            case "127.0.0.1:9212": return "finance_dorm";
            case "10.10.0.3:8320": return "llmgw";
        }
        return hosts.Contains(target) ? target : "other:" + target;
    }

    static readonly Dictionary<string, (string Name, string Sub)> OtherNames = new()
    {
        ["other:vpnprobe"] = ("Проверка VPN с dorm", "сама проверка, не VPN"),
        ["other:botlinks"] = ("Ссылки скачивания в боте VPN", "кнопки «Как подключиться»"),
    };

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
        var d0 = MoscowDay(now).AddDays(-(WindowDays - 1));
        var dayStarts = Enumerable.Range(0, WindowDays).Select(i => d0.AddDays(i)).ToList();
        var silent = silentServers ?? [];

        var items = new List<(UptimeItem Item, List<AlertHistoryEvent> Events)>();
        /* Старый ключ (job / сервер / хост) → экземпляры под ним. Один экземпляр держит старый ключ, несколько — каждый свой Id */
        var byLegacy = new Dictionary<string, List<int>>();
        var ids = new HashSet<string>();
        var extra = new Dictionary<string, int>();   // «Прочее»
        void Add(string legacy, UptimeItem item)
        {
            if (!byLegacy.TryGetValue(legacy, out var list)) byLegacy[legacy] = list = [];
            list.Add(items.Count);
            items.Add((item, []));
        }

        foreach (var s in services.Services)
        {
            if (!ids.Add(s.Id)) continue;
            var legacy = s.Job == "blackbox_ssh" ? "blackbox_ssh:" + (s.Server ?? "git") : s.Job;
            var server = s.Server ?? "dorm";
            var name = s.Server is null ? s.Title : s.Title.Split(" · ")[0];
            Add(legacy, new(legacy, UptimeKind.Service, name, "", server, server, null, null, null) { Up = s.Up, InstanceId = s.Id });
        }
        var hosts = new HashSet<string>();
        foreach (var s in services.Sites)
        {
            if (!ids.Add(s.Id)) continue;
            var host = HostOf(s.Id);
            hosts.Add(host);
            Add(host, new(host, UptimeKind.Site, s.Title, "", null, "sites", s.Id, s.ResponseMs, s.CertDaysLeft(now)) { Up = s.Up, InstanceId = s.Id });
        }
        /* Несколько экземпляров под одним ключом: у каждого ключ — его Id */
        foreach (var list in byLegacy.Values.Where(l => l.Count > 1))
            foreach (var i in list) items[i] = (items[i].Item with { Key = items[i].Item.InstanceId! }, items[i].Events);

        foreach (var e in history.Events)
        {
            var key = MapEvent(e.Rule, e.Target, hosts);
            if (byLegacy.TryGetValue(key, out var list))
            {
                /* Несколько экземпляров: событие получает тот, кого цель называет однозначно. Не опознали — отдельной строкой
                   «экземпляр не определён», а не каждому (иначе один сбой считался бы у всех) */
                var pick = list;
                if (list.Count > 1)
                {
                    var host = e.Target.Split(':')[0];
                    pick = list.Where(i => items[i].Item.InstanceId == e.Target || items[i].Item.Server == host).ToList();
                }
                if (pick.Count == 1)
                {
                    items[pick[0]].Events.Add(e);
                    continue;
                }
                var unclear = $"other:{key}@{e.Target}";
                if (!extra.TryGetValue(unclear, out var at))
                {
                    extra[unclear] = at = items.Count;
                    items.Add((new(unclear, UptimeKind.Other, items[list[0]].Item.Name, $"{e.Target} · экземпляр не определён",
                        null, "other", null, null, null), []));
                }
                items[at].Events.Add(e);
                continue;
            }
            if (!extra.TryGetValue(key, out var idx))
            {
                var (name, sub) = OtherNames.TryGetValue(key, out var o) ? o
                    : (key.StartsWith("other:", StringComparison.Ordinal) ? key[6..] : key, "нет в текущем списке");
                extra[key] = idx = items.Count;
                items.Add((new(key, UptimeKind.Other, name, sub, null, "other", null, null, null), []));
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
            var days = dayStarts.Select(ds =>
            {
                var de = ds.AddDays(1);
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
    static readonly Dictionary<string, string> Extra = new()
    {
        ["LlmgwFreeQuota80"] = "ИИ-шлюз: бесплатный дневной лимит OpenAI израсходован больше чем на 80 % (обнулится в 03:00 МСК)",
        ["LlmgwUpstreamErrors"] = "ИИ-шлюз: больше половины обращений к провайдеру за 10 минут завершились ошибкой",
    };

    [GeneratedRegex(@"«\{\{[^}]*\}\}»")] private static partial Regex QuotedPlaceholder();
    [GeneratedRegex(@"\{\{[^}]*\}\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"\s{2,}")] private static partial Regex Spaces();

    /* Описание правила из правил алертов (без подстановок вроде {{ $labels.job }}); нет такого — само имя */
    public static string Describe(string rule, IReadOnlyDictionary<string, string>? descriptions)
    {
        if (Extra.TryGetValue(rule, out var e)) return e;
        if (descriptions is null || !descriptions.TryGetValue(rule, out var d)) return rule;
        d = QuotedPlaceholder().Replace(d, "");
        d = Placeholder().Replace(d, "…");
        return Spaces().Replace(d, " ").Replace(" ,", ",");
    }

    /* «98,80 %», у почти ста — «100 %»; пробел неразрывный, число не рвётся при переносе */
    public static string Percent(double v) =>
        v >= 99.995 ? "100" + Nbsp + "%" : v.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture).Replace('.', ',') + Nbsp + "%";

    /* «< 1 мин», «45 мин», «3 ч 5 мин», «2 д 20 ч» */
    public static string Duration(double minutes)
    {
        var m = (int)Math.Round(minutes, MidpointRounding.AwayFromZero);
        if (m < 1) return "< 1" + Nbsp + "мин";
        if (m < 60) return m + Nbsp + "мин";
        var h = m / 60;
        var mm = m % 60;
        if (h < 24) return h + Nbsp + "ч" + (mm > 0 ? " " + mm + Nbsp + "мин" : "");
        var d = h / 24;
        var hh = h % 24;
        return d + Nbsp + "д" + (hh > 0 ? " " + hh + Nbsp + "ч" : "");
    }

    static readonly string[] MonthsGen =
        ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];
    static readonly string[] MonthsShort =
        ["янв", "февр", "мар", "апр", "мая", "июн", "июл", "авг", "сент", "окт", "нояб", "дек"];
    static readonly TimeSpan Msk = TimeSpan.FromHours(3);

    /* Дата по Москве: «2 декабря» и коротко «2 дек» */
    public static string DayLong(DateTimeOffset t) { var m = t.ToOffset(Msk); return $"{m.Day} {MonthsGen[m.Month - 1]}"; }
    public static string DayShort(DateTimeOffset t) { var m = t.ToOffset(Msk); return $"{m.Day} {MonthsShort[m.Month - 1]}"; }
    public static string Clock(DateTimeOffset t) => t.ToOffset(Msk).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    public static string DateTime(DateTimeOffset t) => $"{DayShort(t)}, {Clock(t)}";

    /* «1 дек, 07:11 — 07:21» (в тот же день) или «30 нояб, 22:00 — 1 дек, 01:10»; идущий сейчас — «… — сейчас» */
    public static string Range(DateTimeOffset start, DateTimeOffset end, bool open)
    {
        var same = Uptime.MoscowDay(start) == Uptime.MoscowDay(end);
        return $"{DateTime(start)} — {(open ? "сейчас" : same ? Clock(end) : DateTime(end))}";
    }

    /* «1 сбой», «5 сбоев» — по-русски */
    public static string Plural(int n, string one, string few, string many) =>
        n % 10 == 1 && n % 100 != 11 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many;
}
