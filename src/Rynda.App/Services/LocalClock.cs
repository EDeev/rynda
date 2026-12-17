namespace Rynda.App.Services;

/* Время на экранах - по часовому поясу устройства. Пояс в одном месте: проверки и снимки экрана ставят свой, чтобы
   не зависеть от машины, на которой запущены */
public static class LocalClock
{
    public static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    public static DateTimeOffset At(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Zone);

    /* Начало суток, в которые попадает момент, и начало суток через days дней. Сутки с переводом часов - 23 или 25 часов,
       поэтому сдвигается дата, а не часы */
    public static DateTimeOffset DayStart(DateTimeOffset t, int days = 0) => DayStart(t, days, Zone);

    internal static DateTimeOffset DayStart(DateTimeOffset t, int days, TimeZoneInfo zone)
    {
        var day = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(t, zone).Date.AddDays(days), DateTimeKind.Unspecified);
        return new DateTimeOffset(day, zone.GetUtcOffset(day));
    }
}
