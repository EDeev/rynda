using System.Collections.Concurrent;

namespace Rynda.App.Controls;

/* Общие настройки движения. Reduced = true — всё показывается сразу, без анимаций (снимки экрана, тесты) */
public static class Motion
{
    public static bool Reduced { get; set; }
}

/* Последнее показанное значение по ключу. Контрол, который пересоздали (экран перерисовали), начинает с него,
   а не с нуля: числа и дуги «не прыгают» от нуля при каждой перерисовке — от нуля только самый первый показ */
public static class ValueMemory
{
    static readonly ConcurrentDictionary<string, double> Last = new();

    public static double? Get(string? key) => key is not null && Last.TryGetValue(key, out var v) ? v : null;

    public static void Set(string? key, double value)
    {
        if (key is not null) Last[key] = value;
    }

    public static void Clear() => Last.Clear();
}
