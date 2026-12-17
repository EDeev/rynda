using System.Globalization;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Подписи экранов (Labels): сроки, время и даты по-русски. Число и единица связаны неразрывным пробелом — не рвутся переносом */
public static class Labels
{
    const string Nb = " ";
    static string[] Months => [Tr("января"), Tr("февраля"), Tr("марта"), Tr("апреля"), Tr("мая"), Tr("июня"), Tr("июля"), Tr("августа"), Tr("сентября"), Tr("октября"), Tr("ноября"), Tr("декабря")];
    static string[] ShortMonths => [Tr("янв"), Tr("фев"), Tr("мар"), Tr("апр"), Tr("мая"), Tr("июн"), Tr("июл"), Tr("авг"), Tr("сен"), Tr("окт"), Tr("ноя"), Tr("дек")];

    /* «< 1 мин», «39 мин», «10 ч 39 мин», «2 д 3 ч» */
    public static string Duration(double minutes)
    {
        var m = (long)Math.Round(minutes);
        if (m < 1) return Tr($"< 1{Nb}мин");
        if (m < 60) return Tr($"{m}{Nb}мин");
        var h = m / 60;
        if (h < 24) return Tr($"{h}{Nb}ч") + (m % 60 > 0 ? Tr($" {m % 60}{Nb}мин") : "");
        var d = h / 24;
        return Tr($"{d}{Nb}д") + (h % 24 > 0 ? Tr($" {h % 24}{Nb}ч") : "");
    }

    public static string Duration(TimeSpan span) => Duration(span.TotalMinutes);

    static DateTime Local(DateTimeOffset at) => LocalClock.At(at).DateTime;

    public static string Time(DateTimeOffset at) => Local(at).ToString("HH:mm", CultureInfo.InvariantCulture);

    /* «2 дек» */
    public static string ShortDate(DateTimeOffset at) => $"{Local(at).Day}{Nb}{ShortMonths[Local(at).Month - 1]}";

    /* «4 фев 2027» */
    public static string DateYear(DateTimeOffset at) => $"{ShortDate(at)} {Local(at).Year}";

    /* «2 дек, 02:01» */
    public static string DateTime(DateTimeOffset at) => $"{ShortDate(at)}, {Time(at)}";

    /* «7 ноября» — день и месяц полностью */
    public static string DayMonth(DateTimeOffset at) => $"{Local(at).Day}{Nb}{Months[Local(at).Month - 1]}";

    /* «только что», «5 мин назад», «сегодня в 09:15», «вчера в 21:14», «28 ноя» — когда устройство было в сети */
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var span = now - at;
        if (span < TimeSpan.FromMinutes(2)) return Tr("только что");
        if (span < TimeSpan.FromHours(1)) return Tr($"{(int)span.TotalMinutes}{Nb}мин назад");
        var days = Day(now).DayNumber - Day(at).DayNumber;
        return days == 0 ? Tr($"сегодня в {Time(at)}") : days == 1 ? Tr($"вчера в {Time(at)}") : ShortDate(at);
    }

    /* День, к которому относится момент (по местному времени) */
    public static DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(Local(at));

    /* «Сегодня, 2 декабря», «Вчера, 1 декабря», «30 ноября» */
    public static string DayLabel(DateOnly day, DateTimeOffset now)
    {
        var today = Day(now);
        var text = $"{day.Day} {Months[day.Month - 1]}";
        return day == today ? Tr("Сегодня, ") + text : day == today.AddDays(-1) ? Tr("Вчера, ") + text : text;
    }

    /* «23:27, вчера» или «23:27» */
    public static string SinceText(DateTimeOffset since, DateTimeOffset now) =>
        Time(since) + (Day(since) < Day(now) ? Tr(", вчера") : "");

    /* «2,4 МБ», «812 КБ» */
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => Tr($"{bytes}{Nb}Б"),
        < 1024 * 1024 => Tr($"{bytes / 1024}{Nb}КБ"),
        _ => Tr($"{Decimal((bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture))}{Nb}МБ"),
    };

    /* Слово с нужным окончанием: 1 правило, 2 правила, 5 правил */
    public static string Plural(long n, string one, string few, string many) => Rynda.Core.L.Plural(n, one, few, many);

    /* Код сервера для чипа: web → WEB */
    public static string Code(string server) => server.ToUpperInvariant();

    /* Адрес сайта без схемы и пути: https://git.example.org/x → git.example.org */
    public static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    /* Описание правила для людей: из шаблона убираем {{…}} */
    public static string RuleText(string description)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(description, @"«\{\{[^}]*\}\}»", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\{\{[^}]*\}\}", "…");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Replace(" ,", ",").Trim();
    }
}
