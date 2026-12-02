using System.Globalization;

namespace Rynda.App.ViewModels;

/* Подписи экранов (Labels): сроки, время и даты по-русски. Число и единица связаны неразрывным пробелом — не рвутся переносом */
public static class Labels
{
    const string Nb = " ";
    static readonly string[] Months = ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];
    static readonly string[] ShortMonths = ["янв", "фев", "мар", "апр", "мая", "июн", "июл", "авг", "сен", "окт", "ноя", "дек"];

    /* «< 1 мин», «39 мин», «10 ч 39 мин», «2 д 3 ч» */
    public static string Duration(double minutes)
    {
        var m = (long)Math.Round(minutes);
        if (m < 1) return $"< 1{Nb}мин";
        if (m < 60) return $"{m}{Nb}мин";
        var h = m / 60;
        if (h < 24) return $"{h}{Nb}ч" + (m % 60 > 0 ? $" {m % 60}{Nb}мин" : "");
        var d = h / 24;
        return $"{d}{Nb}д" + (h % 24 > 0 ? $" {h % 24}{Nb}ч" : "");
    }

    public static string Duration(TimeSpan span) => Duration(span.TotalMinutes);

    static DateTime Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, TimeZoneInfo.Local).DateTime;

    public static string Time(DateTimeOffset at) => Local(at).ToString("HH:mm", CultureInfo.InvariantCulture);

    /* «2 дек» */
    public static string ShortDate(DateTimeOffset at) => $"{Local(at).Day}{Nb}{ShortMonths[Local(at).Month - 1]}";

    /* «4 фев 2027» */
    public static string DateYear(DateTimeOffset at) => $"{ShortDate(at)} {Local(at).Year}";

    /* «2 дек, 02:01» */
    public static string DateTime(DateTimeOffset at) => $"{ShortDate(at)}, {Time(at)}";

    /* «7 ноября» — день и месяц полностью, по московскому времени */
    public static string DayMonth(DateTimeOffset at) => $"{Local(at).Day}{Nb}{Months[Local(at).Month - 1]}";

    /* «только что», «5 мин назад», «сегодня в 09:15», «вчера в 21:14», «28 ноя» — когда устройство было в сети */
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var span = now - at;
        if (span < TimeSpan.FromMinutes(2)) return "только что";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes}{Nb}мин назад";
        var days = Day(now).DayNumber - Day(at).DayNumber;
        return days == 0 ? $"сегодня в {Time(at)}" : days == 1 ? $"вчера в {Time(at)}" : ShortDate(at);
    }

    /* День, к которому относится момент (по местному времени) */
    public static DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(Local(at));

    /* «Сегодня, 2 декабря», «Вчера, 1 декабря», «30 ноября» */
    public static string DayLabel(DateOnly day, DateTimeOffset now)
    {
        var today = Day(now);
        var text = $"{day.Day} {Months[day.Month - 1]}";
        return day == today ? "Сегодня, " + text : day == today.AddDays(-1) ? "Вчера, " + text : text;
    }

    /* «23:27, вчера» или «23:27» */
    public static string SinceText(DateTimeOffset since, DateTimeOffset now) =>
        Time(since) + (Day(since) < Day(now) ? ", вчера" : "");

    /* «2,4 МБ», «812 КБ» */
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes}{Nb}Б",
        < 1024 * 1024 => $"{bytes / 1024}{Nb}КБ",
        _ => $"{(bytes / 1048576.0).ToString("0.0", new CultureInfo("ru-RU"))}{Nb}МБ",
    };

    /* Слово с нужным окончанием: 1 правило, 2 правила, 5 правил */
    public static string Plural(long n, string one, string few, string many) =>
        n % 10 == 1 && n % 100 != 11 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many;

    /* Код сервера для чипа: dorm → DORM */
    public static string Code(string server) => server.ToUpperInvariant();

    /* Адрес сайта без схемы и пути: https://git.deev.su/x → git.deev.su */
    public static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    /* Описание правила для людей: из шаблона убираем {{…}} */
    public static string RuleText(string description)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(description, @"«\{\{[^}]*\}\}»", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\{\{[^}]*\}\}", "…");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Replace(" ,", ",").Trim();
    }
}
