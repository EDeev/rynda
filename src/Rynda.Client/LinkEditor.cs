using Rynda.Core;

namespace Rynda.Client;

/* Ссылка каталога так, как её вводит человек: адрес, название и группа словом. Группы с таким названием нет - она
   создаётся. Общее для окна, телефона и команды rynda */
public sealed class LinkEditor(ApiClient api)
{
    public static string DefaultGroup => WatchTargets.LinksGroup;

    /* Адрес - с http или https; без схемы дописывается https. Не годится - ArgumentException словами */
    public static string Url(string? text)
    {
        var typed = (text ?? "").Trim();
        if (typed.Length == 0) throw new ArgumentException(Tr("Введите адрес, например hosting.example.com"));
        if (!WatchTargets.HasScheme(typed)) typed = "https://" + typed;
        if (!Uri.TryCreate(typed, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0
            || typed.Any(char.IsWhiteSpace) || typed.Contains('\\') || typed.Length > 2000)
            throw new ArgumentException(Tr("Это не похоже на адрес. Пример: hosting.example.com"));
        if (u.UserInfo.Length > 0) throw new ArgumentException(Tr("Логин и пароль в адресе ссылки хранить нельзя."));
        return u.IsWellFormedOriginalString() ? typed : u.AbsoluteUri;
    }

    public static string Title(string? text, string url) => WatchTargets.Title(text, WatchTargets.Shorten(new Uri(url).Host));

    public async Task<CatalogItemEntry> AddAsync(Guid id, string url, string title, string? group, CatalogResponse catalog, CancellationToken ct = default)
    {
        if (catalog.Items.FirstOrDefault(i => i.DeletedAt is null && i.Url == url && i.Id != id) is { } same)
            throw new ApiException(409, "watch_exists", Tr($"Этот адрес уже есть в списке: {same.Title}."));
        /* Ссылка с этим номером уже записана: прошлый ответ потерялся. Сохраняем то, что в форме сейчас */
        if (catalog.Items.FirstOrDefault(i => i.Id == id && i.DeletedAt is null) is { } mine) return await EditAsync(mine, url, title, group, catalog, ct);
        var target = await GroupAsync(group, catalog, ct);
        return await api.AddLinkAsync(id, target, title, url, catalog.Items.Select(i => i.Sort).DefaultIfEmpty(0).Max() + 1, ct);
    }

    public async Task<CatalogItemEntry> EditAsync(CatalogItemEntry item, string url, string title, string? group, CatalogResponse catalog, CancellationToken ct = default) =>
        await api.EditLinkAsync(item.Id, item.Version, await GroupAsync(group, catalog, ct), title, url, ct);

    async Task<Guid> GroupAsync(string? name, CatalogResponse catalog, CancellationToken ct)
    {
        var title = WatchTargets.Title(name, DefaultGroup);
        var live = catalog.Groups.Where(g => g.DeletedAt is null).ToList();
        if (WatchTargets.FindGroup(live, g => g.Title, title) is { } known) return known.Id;
        /* Код группы человек не видит: он нужен только командной строке и должен быть своим */
        return (await api.AddGroupAsync("g-" + Guid.NewGuid().ToString("N")[..12], title, live.Select(g => g.Sort).DefaultIfEmpty(0).Max() + 1, ct)).Id;
    }
}
