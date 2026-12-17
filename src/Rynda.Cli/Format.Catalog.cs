using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Catalog(TextWriter o, Fetched<CatalogResponse> data, string? reason, CliEnvironment env, bool searching)
    {
        Header(o, Tr("Каталог"), data.Origin, data.At, reason, env);
        if (searching && data.Value.Items.Count == 0)
        {
            o.WriteLine(Tr("Совпадений нет."));
            return;
        }
        if (data.Value.Groups.Count == 0 && data.Value.Items.Count == 0)
        {
            o.WriteLine(Tr("Каталог пуст."));
            return;
        }

        var itemsByGroup = data.Value.Items.ToLookup(i => i.GroupId);
        foreach (var group in data.Value.Groups)
        {
            o.WriteLine($"{Safe(group.Title)} ({Safe(group.Code)})");
            if (!itemsByGroup.Contains(group.Id)) o.WriteLine(Tr("  Нет ссылок."));
            foreach (var item in itemsByGroup[group.Id]) CatalogItem(o, item);
        }
        if (itemsByGroup.Contains(null))
        {
            o.WriteLine(Tr("Без раздела"));
            foreach (var item in itemsByGroup[null]) CatalogItem(o, item);
        }
    }

    public static void CatalogSectionError(TextWriter e, Fetched<CatalogResponse> data, string? reason, CliEnvironment env,
        string name, IReadOnlyList<CatalogGroupEntry> matches)
    {
        if (data.Origin != DataOrigin.Live) Header(e, Tr("Каталог"), data.Origin, data.At, reason, env);
        e.WriteLine(matches.Count == 0 ? Tr($"Раздел «{Safe(name)}» не найден.") : Tr($"Разделов с названием «{Safe(name)}» несколько."));
        var available = matches.Count == 0 ? data.Value.Groups : matches;
        if (available.Count > 0)
        {
            e.WriteLine(Tr("Коды разделов:"));
            foreach (var group in available) e.WriteLine($"  {Safe(group.Code)} — {Safe(group.Title)}");
        }
    }

    static void CatalogItem(TextWriter o, CatalogItemEntry item)
    {
        var status = item.Status switch
        {
            CatalogStatus.Ok => Tr("доступен"),
            CatalogStatus.Down => Tr("проверка не прошла"),
            _ => item.Check is null ? Tr("без проверки") : Tr("нет данных проверки"),
        };
        o.WriteLine($"  {Safe(item.Title)} · {status} · {SafeText(item.Url, int.MaxValue)}");
        if (item.Tags.Count > 0) o.WriteLine(Tr($"    Теги: {string.Join(", ", item.Tags.Select(Safe))}"));
        if (!string.IsNullOrEmpty(item.Note)) o.WriteLine($"    {Safe(item.Note)}");
    }
}
