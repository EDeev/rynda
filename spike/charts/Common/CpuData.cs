using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Spike;

/* Загрузка CPU по серверам за сутки — ответ Prometheus query_range, сохранённый в spike/data/cpu_24h.json.
   Один и тот же файл для всех вариантов графиков: сравниваем библиотеки, а не данные. */
public sealed record Series(string Server, IReadOnlyList<(DateTime Time, double Value)> Points);

public static class CpuData
{
    public static IReadOnlyList<Series> Load()
    {
        var path = FindData();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var result = doc.RootElement.GetProperty("data").GetProperty("result");
        var list = new List<Series>();
        foreach (var s in result.EnumerateArray())
        {
            var server = s.GetProperty("metric").TryGetProperty("server", out var n) ? n.GetString() ?? "?" : "?";
            var pts = s.GetProperty("values").EnumerateArray()
                .Select(v => (DateTimeOffset.FromUnixTimeSeconds((long)v[0].GetDouble()).LocalDateTime,
                              double.Parse(v[1].GetString()!, System.Globalization.CultureInfo.InvariantCulture)))
                .ToList();
            list.Add(new Series(server, pts));
        }
        return list.OrderBy(x => x.Server).ToList();
    }

    /* Ищем данные вверх от папки сборки: варианты лежат на разной глубине, а путь не хочется зашивать */
    static string FindData()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var p = Path.Combine(dir.FullName, "data", "cpu_24h.json");
            if (File.Exists(p)) return p;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Не найден spike/data/cpu_24h.json — данные Prometheus для графиков");
    }
}
