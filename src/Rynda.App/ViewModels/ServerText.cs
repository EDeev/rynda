using System.Globalization;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Слова и числа экранов «Серверы» и «Сервер»: русские форматы, склонения, причины словами */
public static class ServerText
{
    static readonly NumberFormatInfo Ru = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = " " };

    /* Московское время (UTC+3 круглый год): так графики и время сбоя читаются одинаково на любом устройстве */
    public static readonly TimeSpan Moscow = TimeSpan.FromHours(3);

    /* Число с запятой: 0,05 · 7,5 · 62 */
    public static string Number(double? v, int decimals = 0) => v is { } x ? x.ToString("F" + decimals, Ru) : "—";

    public static string Time(DateTimeOffset at) => at.ToOffset(Moscow).ToString("HH:mm", CultureInfo.InvariantCulture);

    static readonly string[] Months = ["янв.", "февр.", "мар.", "апр.", "мая", "июн.", "июл.", "авг.", "сент.", "окт.", "нояб.", "дек."];

    /* «1 дек.» */
    public static string Day(DateTimeOffset at)
    {
        var d = at.ToOffset(Moscow);
        return $"{d.Day} {Months[d.Month - 1]}";
    }

    /* Время работы: двое суток и больше — дни, иначе часы (не меньше часа) */
    public static string Uptime(TimeSpan span) =>
        span.TotalHours >= 48 ? $"{(int)span.TotalDays} д" : $"{Math.Max(1, (int)span.TotalHours)} ч";

    public static string Plural(int n, string one, string few, string many) =>
        n % 10 == 1 && n % 100 != 11 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many;

    /* Причины словами в порядке важности — по тем же порогам, что Rynda.Core.Thresholds; пусто — всё в порядке */
    public static IReadOnlyList<string> Problems(ServerStatus s)
    {
        if (s.NoData) return ["Нет данных мониторинга"];
        if (!s.Online) return ["Не отвечает"];
        var p = new List<string>();
        var missing = Thresholds.MissingServerMetrics(s);
        if (missing.Count > 0) p.Add("Нет данных: " + string.Join(", ", missing));
        if (s.Disk >= Thresholds.Disk) p.Add($"Диск заполнен на {Number(s.Disk)} %");
        if (s.Ram >= Thresholds.Ram) p.Add($"Память занята на {Number(s.Ram)} %");
        if (s.Swap >= Thresholds.Swap) p.Add($"Подкачка занята на {Number(s.Swap)} %");
        if (s.TempC >= Thresholds.TempC) p.Add($"Температура {Number(s.TempC)} °C");
        return p;
    }

    /* «в сети» / «есть замечание» / «не отвечает» */
    public static string StateWord(ServerStatus s) =>
        !s.Online || s.NoData ? "не отвечает" : Problems(s).Count > 0 ? "есть замечание" : "в сети";

    /* С какого времени сервер не отвечает — по активному алерту TargetDown этого сервера; нет алерта — null */
    public static string? OfflineSince(AlertsResponse? alerts, string server) =>
        alerts?.Firing.Where(a => a.Rule == "TargetDown" && (a.Target.StartsWith(server + ":", StringComparison.Ordinal)
                || a.Target == server || a.Labels.TryGetValue("server", out var l) && l == server))
            .OrderBy(a => a.Since).Select(a => Time(a.Since)).FirstOrDefault();

    static readonly string[] Words = ["ноль", "одно", "два", "три", "четыре"];

    /* «одно замечание», «два замечания», «7 замечаний» */
    public static string Remarks(int n) =>
        $"{(n < Words.Length ? Words[n] : n.ToString(CultureInfo.InvariantCulture))} {Plural(n, "замечание", "замечания", "замечаний")}";
}
