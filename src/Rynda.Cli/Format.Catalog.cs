using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Catalog(TextWriter o, Fetched<CatalogResponse> data, string? reason, CliEnvironment env, bool searching)
    {
        Header(o, "Каталог", data.Origin, data.At, reason, env);
        if (searching && data.Value.Items.Count == 0)
        {
            o.WriteLine("Совпадений нет.");
            return;
        }
        if (data.Value.Groups.Count == 0 && data.Value.Items.Count == 0)
        {
            o.WriteLine("Каталог пуст.");
            return;
        }

        var itemsByGroup = data.Value.Items.ToLookup(i => i.GroupId);
        foreach (var group in data.Value.Groups)
        {
            o.WriteLine($"{Safe(group.Title)} ({Safe(group.Code)})");
            if (!itemsByGroup.Contains(group.Id)) o.WriteLine("  Нет ссылок.");
            foreach (var item in itemsByGroup[group.Id]) CatalogItem(o, item);
        }
        if (itemsByGroup.Contains(null))
        {
            o.WriteLine("Без раздела");
            foreach (var item in itemsByGroup[null]) CatalogItem(o, item);
        }
    }

    public static void CatalogSectionError(TextWriter e, Fetched<CatalogResponse> data, string? reason, CliEnvironment env,
        string name, IReadOnlyList<CatalogGroupEntry> matches)
    {
        if (data.Origin != DataOrigin.Live) Header(e, "Каталог", data.Origin, data.At, reason, env);
        e.WriteLine(matches.Count == 0 ? $"Раздел «{Safe(name)}» не найден." : $"Разделов с названием «{Safe(name)}» несколько.");
        var available = matches.Count == 0 ? data.Value.Groups : matches;
        if (available.Count > 0)
        {
            e.WriteLine("Коды разделов:");
            foreach (var group in available) e.WriteLine($"  {Safe(group.Code)} — {Safe(group.Title)}");
        }
    }

    static void CatalogItem(TextWriter o, CatalogItemEntry item)
    {
        var status = item.Status switch
        {
            CatalogStatus.Ok => "доступен",
            CatalogStatus.Down => "проверка не прошла",
            _ => item.Check is null ? "без проверки" : "нет данных проверки",
        };
        o.WriteLine($"  {Safe(item.Title)} · {status} · {SafeText(item.Url, int.MaxValue)}");
        if (item.Tags.Count > 0) o.WriteLine($"    Теги: {string.Join(", ", item.Tags.Select(Safe))}");
        if (!string.IsNullOrEmpty(item.Note)) o.WriteLine($"    {Safe(item.Note)}");
    }
}
