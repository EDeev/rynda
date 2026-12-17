using System.Globalization;
using Rynda.App.Services;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Слова и числа экранов «Серверы» и «Сервер»: русские форматы, склонения, причины словами */
public static class ServerText
{
    static readonly NumberFormatInfo Comma = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = " " };

    /* Число с запятой: 0,05 · 7,5 · 62 */
    public static string Number(double? v, int decimals = 0) => v is { } x ? x.ToString("F" + decimals, IsEnglish ? NumberFormatInfo.InvariantInfo : Comma) : "—";

    public static string Time(DateTimeOffset at) => LocalClock.At(at).ToString("HH:mm", CultureInfo.InvariantCulture);

    static string[] Months => [Tr("янв."), Tr("февр."), Tr("мар."), Tr("апр."), Tr("мая"), Tr("июн."), Tr("июл."), Tr("авг."), Tr("сент."), Tr("окт."), Tr("нояб."), Tr("дек.")];

    /* «1 дек.» */
    public static string Day(DateTimeOffset at)
    {
        var d = LocalClock.At(at);
        return $"{d.Day} {Months[d.Month - 1]}";
    }

    /* Время работы: двое суток и больше — дни, иначе часы (не меньше часа) */
    public static string Uptime(TimeSpan span) =>
        span.TotalHours >= 48 ? Tr($"{(int)span.TotalDays} д") : Tr($"{Math.Max(1, (int)span.TotalHours)} ч");

    public static string Plural(int n, string one, string few, string many) => Rynda.Core.L.Plural(n, one, few, many);

    /* Причины словами в порядке важности — по тем же порогам, что Rynda.Core.Thresholds; пусто — всё в порядке */
    public static IReadOnlyList<string> Problems(ServerStatus s)
    {
        if (s.Waiting) return [];
        if (s.NoData) return [Tr("Нет данных мониторинга")];
        if (!s.Online) return [Tr("Не отвечает")];
        var p = new List<string>();
        var missing = Thresholds.MissingServerMetrics(s);
        if (missing.Count > 0) p.Add(Tr("Нет данных: ") + string.Join(", ", missing));
        if (s.Disk >= Thresholds.Disk) p.Add(Tr($"Диск заполнен на {Number(s.Disk)} %"));
        if (s.Ram >= Thresholds.Ram) p.Add(Tr($"Память занята на {Number(s.Ram)} %"));
        if (s.Swap >= Thresholds.Swap) p.Add(Tr($"Подкачка занята на {Number(s.Swap)} %"));
        if (s.TempC >= Thresholds.TempC) p.Add(Tr($"Температура {Number(s.TempC)} °C"));
        return p;
    }

    /* «в сети» / «есть замечание» / «не отвечает» */
    public static string StateWord(ServerStatus s) =>
        s.Waiting ? Tr("ждём данных") : !s.Online || s.NoData ? Tr("не отвечает") : Problems(s).Count > 0 ? Tr("есть замечание") : Tr("в сети");

    /* С какого времени сервер не отвечает — по активному алерту TargetDown этого сервера; нет алерта — null */
    public static string? OfflineSince(AlertsResponse? alerts, string server) =>
        alerts?.Firing.Where(a => a.Rule == "TargetDown" && (a.Target.StartsWith(server + ":", StringComparison.Ordinal)
                || a.Target == server || a.Server == server || a.Labels.TryGetValue("server", out var l) && l == server))
            .OrderBy(a => a.Since).Select(a => Time(a.Since)).FirstOrDefault();

    static string[] Words => [Tr("ноль"), Tr("одно"), Tr("два"), Tr("три"), Tr("четыре")];

    /* «одно замечание», «два замечания», «7 замечаний» */
    public static string Remarks(int n) =>
        $"{(n < Words.Length ? Words[n] : n.ToString(CultureInfo.InvariantCulture))} {Plural(n, "замечание", "замечания", "замечаний")}";
}
