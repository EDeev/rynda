using System.Globalization;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

/* Вывод для человека — как ответы бота AlertBot: коротко, проблемы — первыми и словами */
static partial class Format
{
    /* Текст из ответа API — без управляющих символов (ESC-последовательности не должны управлять терминалом), без
       символов смены направления и невидимых (U+202E и т. п. переворачивают строку на экране), не длиннее 300 знаков */
    public static string Safe(string? s) => SafeText(s, 300);

    static string SafeText(string? s, int maxLength)
    {
        if (s is null) return "";
        var clean = string.Concat(s.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : c));
        return clean.Length > maxLength ? clean[..maxLength] + "…" : clean;
    }

    /* Время — в поясе устройства, год — если не текущий: данные прошлого месяца не должны выглядеть недавними */
    static string When(DateTimeOffset at, CliEnvironment env)
    {
        var local = TimeZoneInfo.ConvertTime(at, env.Zone);
        var now = TimeZoneInfo.ConvertTime(env.Time.GetUtcNow(), env.Zone);
        return local.ToString(local.Year == now.Year ? "d MMMM HH:mm" : "d MMMM yyyy HH:mm", Culture);
    }

    /* Шапка: свежие данные — время; сохранённые — почему нет связи и от какого времени данные */
    static void Header(TextWriter o, string what, DataOrigin origin, DateTimeOffset at, string? reason, CliEnvironment env) =>
        o.WriteLine(origin == DataOrigin.Live
            ? $"{what} — {When(at, env)}"
            : Tr($"{what} — НЕТ СВЯЗИ ({Safe(reason)}), сохранённые данные от {When(at, env)}"));

    static string Pct(double? v) => v is { } x ? $"{x,3:0}%" : "   —";

    /* Температура — свой столбец у всех серверов: нет датчика (или не прислал) — прочерк той же ширины */
    static string Temp(double? v) => v is { } x ? $"{x,3:0}°C" : "    —";

    /* Время работы — на момент данных (у сохранённых — на момент их получения), а не «сейчас» */
    static string Uptime(DateTimeOffset? boot, DateTimeOffset at) => boot is { } b && at > b
        ? (at - b).TotalDays >= 1 ? Tr($"{(int)(at - b).TotalDays} д") : Tr($"{(int)(at - b).TotalHours} ч")
        : "—";

    static string Mark(Target t) => t.Healthy ? "✓" : "⚠";

    public static void Servers(TextWriter o, Fetched<ServersResponse> f, string? reason, CliEnvironment env)
    {
        Header(o, Tr("Серверы"), f.Origin, f.At, reason, env);
        if (f.Value.Servers.Count == 0)
        {
            /* Пусто, потому что всё скрыто, — не то же самое, что «мониторинг ничего не прислал» */
            o.WriteLine(f.Value.Hidden > 0
                ? Tr($"  ⚠ Показывать нечего: все серверы скрыты ({f.Value.Hidden}). Список и как вернуть: rynda servers list")
                : Tr("  ⚠ Серверов нет — мониторинг ничего не прислал. Это не «всё в порядке»."));
            return;
        }
        var width = f.Value.Servers.Select(s => Safe(s.Title).Length).Max();
        foreach (var s in f.Value.Servers)
        {
            var mark = s.Waiting ? "…" : s.Online ? Mark(s) : "✗";
            var line = Tr($"  {mark} {Safe(s.Title).PadRight(width)}  CPU {Pct(s.Cpu)}  память {Pct(s.Ram)}  диск {Pct(s.Disk)}  swap {Pct(s.Swap)}"
                + $"  темп. {Temp(s.TempC)}  работает {Uptime(s.BootTime, f.At)}");
            if (!s.Healthy) line += $"  — {Safe(string.Join(", ", s.Problems))}";
            o.WriteLine(line);
        }
        /* Новый сервер из мониторинга уже в списке — подсказать, как дать ему название */
        foreach (var s in f.Value.Servers.Where(s => s.NeedsTitle))
            o.WriteLine(Tr($"  Новый сервер «{Safe(s.Id)}» появился в мониторинге и добавлен в список — задайте название: rynda servers rename {Safe(s.Id)} \"Название\""));
        /* Есть в мониторинге, но не в списке (назвать и скрыть нельзя) — сказать почему, а не показывать как обычный */
        foreach (var s in f.Value.Servers.Where(s => s.NotListed is not null))
            o.WriteLine(Tr($"  ⚠ Сервер «{Safe(s.Id)}» есть в мониторинге, но не в списке серверов: {Safe(s.NotListed)}"));
        if (f.Value.Hidden > 0) o.WriteLine(Tr($"  Скрыто серверов: {f.Value.Hidden} — их состояние здесь не показывается (список: rynda servers list)"));
    }

    /* Список для правки: место, код, название, что с сервером не так для списка (новый, скрыт, нет в мониторинге) */
    public static void ServerList(TextWriter o, ServerListResponse r)
    {
        o.WriteLine(Tr("Список серверов — порядок, код, название:"));
        if (r.Servers.Count == 0) { o.WriteLine(Tr("  (пусто — серверы появятся сами, как только их увидит мониторинг)")); return; }
        var (wn, wt) = (r.Servers.Max(s => Safe(s.Name).Length), r.Servers.Max(s => Safe(s.Title).Length));
        foreach (var s in r.Servers)
        {
            var notes = new List<string>();
            if (s.NeedsTitle) notes.Add(Tr($"новый, задайте название: rynda servers rename {Safe(s.Name)} \"…\""));
            if (s.Hidden) notes.Add(Tr($"скрыт, вернуть: rynda servers restore {Safe(s.Name)}"));
            if (s.InMonitoring == false) notes.Add(Tr("нет в мониторинге"));
            o.WriteLine($"  {s.Position,3}. {Safe(s.Name).PadRight(wn)}  {Safe(s.Title).PadRight(wt)}{(notes.Count > 0 ? "  — " + string.Join("; ", notes) : "")}".TrimEnd());
        }
        if (r.Servers.All(s => s.InMonitoring is null)) o.WriteLine(Tr("  (мониторинг не ответил или прислал пустой список — есть ли серверы в нём сейчас, неизвестно)"));
        o.WriteLine(Tr("Правка: rynda servers rename <код> \"<название>\" · move <код> <место> · remove <код> · restore <код>"));
    }

    /* Карточка сервера: все показатели и графики за период строкой из блоков ▁…█ (в терминале — как график панели) */
    /* Один график карточки: ряд (живой или сохранённый — тогда Reason: почему не живой) или причина, почему его нет */
    public sealed record Chart(string Label, ChartMetric Metric, Fetched<SeriesResponse>? Series, string? Error, string? Reason = null);

    /* Точки, которые попадают в окно графика: по ним и строка, и код возврата («нет данных» — значит не 0) */
    public static int PointsInWindow(Fetched<SeriesResponse> s, ChartRange range)
    {
        var (from, to) = Window(s, range);
        return s.Value.Points.Count(p => p.At >= from && p.At <= to);
    }

    /* Карточка сервера: все показатели и графики за период строкой из блоков ▁…█ (в терминале — как график панели) */
    public static void Server(TextWriter o, Fetched<ServerStatus> f, string? reason, ChartRange range, IReadOnlyList<Chart> charts,
        CliEnvironment env)
    {
        var s = f.Value;
        Header(o, $"{Safe(s.Title)} ({Safe(s.Id)})", f.Origin, f.At, reason, env);
        o.WriteLine(s.Waiting ? Tr("  … ждём первых данных, обычно не дольше минуты") : s.NoData ? Tr("  ⚠ нет данных мониторинга") : Tr($"  {(s.Online ? Mark(s) : "✗")} {(s.Online ? Tr("в сети") : Tr("не отвечает"))} · работает {Uptime(s.BootTime, f.At)}"));
        o.WriteLine(Tr($"  CPU {Pct(s.Cpu)}   память {Pct(s.Ram)}   диск {Pct(s.Disk)}   swap {Pct(s.Swap)}   нагрузка {Num(s.Load1)}   темп. {Temp(s.TempC).Trim()}"));
        if (!s.Healthy) o.WriteLine(Tr($"  Не в порядке: {Safe(string.Join(", ", s.Problems))}"));
        if (s.NotListed is { } why) o.WriteLine(Tr($"  ⚠ Не в списке серверов: {Safe(why)}"));
        if (charts.Count == 0) return;
        o.WriteLine(Tr($"  За {RangeText(range)}:"));
        var lw = charts.Max(c => c.Label.Length);
        (DateTimeOffset From, DateTimeOffset To)? window = null;
        foreach (var c in charts)
        {
            var head = $"    {c.Label.PadRight(lw)}  ";
            if (c.Series is not { } series) { o.WriteLine(head + Tr($"не загрузился: {Safe(c.Error)}")); continue; }
            var (from, to) = Window(series, range);
            if (series.Origin == DataOrigin.Live) window ??= (from, to);
            var pts = series.Value.Points.Where(p => p.At >= from && p.At <= to).ToList();
            if (pts.Count == 0) { o.WriteLine(head + Tr($"нет данных за {RangeText(range)}")); continue; }
            var pct = c.Metric != ChartMetric.Load;
            string V(double v) => pct ? $"{v:0}%" : Num(v);
            var line = head + TextChart.Render(pts, from, to, pct ? 100 : Math.Max(1, pts.Max(p => p.Value)))
                + Tr($"  мин {V(pts.Min(p => p.Value))} · сред {V(pts.Average(p => p.Value))} · макс {V(pts.Max(p => p.Value))}");
            /* У сохранённого — своё окно и причина, почему не живой: подпись внизу — про живые графики */
            if (series.Origin != DataOrigin.Live)
                line += Tr($"  (сохранённый: с {When(from, env)} по {When(to, env)}{(c.Reason is { } offline ? Tr($"; нет связи — {Safe(offline)}") : "")})");
            o.WriteLine(line);
        }
        if (window is { } w)
            o.WriteLine(Tr($"    (живые графики — с {When(w.From, env)} по {When(w.To, env)}; столбик — наибольшее значение за отрезок; проценты — от 0 до 100,"
                + $" нагрузка — от 0 до наибольшей за период, но не меньше 1)"));
    }

    /* Окно графика — то, что запросил API (по его часам); у старого ответа без окна — от времени получения */
    static (DateTimeOffset From, DateTimeOffset To) Window(Fetched<SeriesResponse> s, ChartRange range) =>
        s.Value is { From: { } f, To: { } t } ? (f, t) : (s.At - Charts.Length(range), s.At);

    static string Num(double? v) => v is { } x ? x.ToString("0.00", Culture) : "—";

    static string RangeText(ChartRange r) => r switch { ChartRange.Hour => Tr("час"), ChartRange.Day => Tr("сутки"), ChartRange.Week => Tr("неделю"), _ => Tr("30 дней") };

    /* Устройства: какое из них это, когда вошло, когда было видно; код — начало id, им отзывают */
    public static void Devices(TextWriter o, IReadOnlyList<DeviceInfo> list, CliEnvironment env)
    {
        o.WriteLine(Tr($"Устройства, вошедшие в аккаунт — {list.Count}:"));
        if (list.Count == 0) return;
        var w = list.Max(d => Safe(d.Name).Length);
        foreach (var d in list)
            o.WriteLine(Tr($"  {Code(d.Id)}  {Safe(d.Name).PadRight(w)}  {Safe(d.Platform),-8}  вход {When(d.CreatedAt, env)}"
                + $"  {(d.LastSeenAt is { } seen ? Tr($"был {When(seen, env)}") : "")}{(d.Current ? Tr("  ← это устройство") : "")}"));
        o.WriteLine(Tr("Отозвать (потерянный телефон, старый компьютер): rynda devices revoke <код>"));
    }

    public static string Code(Guid id) => id.ToString("N")[..8];

    public static void Services(TextWriter o, Fetched<ServicesResponse> f, string? reason, CliEnvironment env)
    {
        Header(o, Tr("Сервисы и сайты"), f.Origin, f.At, reason, env);
        Group(o, Tr("Сервисы"), f.Value.Services, Tr("все отвечают"));
        Group(o, Tr("Сайты"), f.Value.Sites, Tr("все открываются"));
    }

    static void Group(TextWriter o, string title, IReadOnlyList<Target> items, string allGood)
    {
        if (items.Count == 0) { o.WriteLine(Tr($"  ⚠ {title}: нет данных — мониторинг ничего не прислал.")); return; }
        var bad = items.Where(i => !i.Healthy).ToList();
        o.WriteLine(bad.Count == 0 ? $"  {title}: {items.Count}, {allGood}." : Tr($"  {title}: {items.Count - bad.Count} из {items.Count} в порядке. Не в порядке:"));
        foreach (var b in bad) o.WriteLine($"    ⚠ {Safe(b.Title)} — {Safe(string.Join(", ", b.Problems))}");
    }

    /* Срок и предупреждение — от текущего времени по дате окончания (из сохранённых данных — тоже честно), правило —
       то же, что у сайтов (SiteStatus.CertWarning) */
    public static void Certs(TextWriter o, Fetched<IReadOnlyList<CertInfo>> f, string? reason, CliEnvironment env)
    {
        Header(o, Tr("Сертификаты"), f.Origin, f.At, reason, env);
        if (f.Value.Count == 0) { o.WriteLine(Tr("  ⚠ Сертификатов нет — мониторинг ничего не прислал.")); return; }
        var now = env.Time.GetUtcNow();
        foreach (var c in f.Value.OrderBy(c => c.ExpiresAt))
        {
            var days = (c.ExpiresAt - now).TotalDays;
            var mark = SiteStatus.CertWarning(c.ExpiresAt, now) ? "⚠" : "✓";
            o.WriteLine(Tr($"  {mark} {days,6:0.0} дн.  до {TimeZoneInfo.ConvertTime(c.ExpiresAt, env.Zone).ToString("d MMMM yyyy", Culture)}  {Safe(c.Url)}"));
        }
    }
}

/* График строкой из блоков ▁…█ — для карточки сервера в терминале */
public static class TextChart
{
    public const int Width = 48;
    const string Blocks = "▁▂▃▄▅▆▇█";

    /* Точки — по отрезкам времени (ширина строки), слева — начало окна, справа — конец; в отрезке — наибольшее: короткий
       пик не пропадёт. Пустой отрезок (точек нет: сервер лежал) — пробел, а не ноль. Точки вне окна не рисуются — их не
       прижимает к краю */
    public static string Render(IReadOnlyList<ChartPoint> pts, DateTimeOffset from, DateTimeOffset to, double scale)
    {
        var buckets = new double?[Width];
        var span = Math.Max(1, (to - from).TotalSeconds);
        foreach (var p in pts)
        {
            if (p.At < from || p.At > to) continue;
            var i = (int)Math.Min((p.At - from).TotalSeconds / span * Width, Width - 1);
            buckets[i] = Math.Max(buckets[i] ?? double.MinValue, p.Value);
        }
        return string.Concat(buckets.Select(b => b is { } v ? Blocks[(int)Math.Clamp(Math.Round(v / scale * (Blocks.Length - 1)), 0, Blocks.Length - 1)] : ' '));
    }
}
