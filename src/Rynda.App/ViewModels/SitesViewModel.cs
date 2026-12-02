using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Services;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Чип группы: Id = "all" — все ссылки */
public sealed record GroupChip(string Id, string Title, int Count, bool IsSelected);

public sealed record TagPart(string Text, string Query);

/* Ссылка каталога. State: "ok" открывается, "down" не отвечает, "nul" не проверяется (или нет связи) */
public sealed record LinkRow(string Title, string Url, string Address, double Hue, string Letter, string State, string StateText,
    IReadOnlyList<TagPart> Tags, string Query)
{
    public bool HasTags => Tags.Count > 0;
    public bool IsDown => State == "down";
    public bool IsNul => State == "nul";
}

public sealed record LinkSection(string Title, int Count, bool ShowHeader, IReadOnlyList<LinkRow> Rows);

/* Экран «Сайты и админки»: каталог ссылок с состоянием, поиск по всему, чипы групп */
public sealed partial class SitesViewModel(AppSession session, IRyndaData data) : ScreenViewModel(session, data)
{
    static readonly double[] Hues = [24, 160, 205, 268, 340, 45, 120, 300];
    CatalogResponse? catalog;
    bool offline;
    DateTimeOffset at;

    public override string Title => "Сайты и админки";

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial string GroupId { get; private set; } = "all";

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<GroupChip> Chips { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<LinkSection> Sections { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    [ObservableProperty]
    public partial string EmptyText { get; private set; } = "";

    [ObservableProperty]
    public partial bool HasData { get; private set; }

    partial void OnQueryChanged(string value) => Rebuild();

    public void SelectGroup(string id)
    {
        GroupId = id;
        Rebuild();
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var reply = await Data.CatalogAsync(ct);
        catalog = reply.Value;
        offline = !reply.IsLive;
        at = reply.At;
        Rebuild();
    }

    /* Подходит ли ссылка запросу: по названию, адресу, меткам, заметке и названию группы без учёта регистра */
    public static bool Matches(string query, CatalogItemEntry item, string groupTitle)
    {
        var q = query.Trim();
        if (q.Length == 0) return true;
        var text = string.Join(' ', item.Title, item.Url, string.Join(' ', item.Tags), item.Note ?? "", groupTitle);
        return text.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    }

    /* «example.com/путь» — адрес без схемы и хвостового «/» */
    public static string Address(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url;
        return u.Authority + (u.AbsolutePath.Length > 1 ? u.AbsolutePath.TrimEnd('/') : "");
    }

    void Rebuild()
    {
        if (catalog is not { } c) return;
        var groups = c.Groups.Where(g => g.DeletedAt is null).OrderBy(g => g.Sort).ToList();
        var items = c.Items.Where(i => i.DeletedAt is null).ToList();
        var hue = groups.Select((g, i) => (g.Id, Hue: Hues[i % Hues.Length])).ToDictionary(x => x.Id, x => x.Hue);
        var title = groups.ToDictionary(g => g.Id, g => g.Title);

        Chips =
        [
            new("all", "Все", items.Count, GroupId == "all"),
            .. groups.Select(g => new GroupChip(g.Id.ToString(), g.Title, items.Count(i => i.GroupId == g.Id), GroupId == g.Id.ToString())),
        ];

        var q = Query.Trim();
        var sections = new List<LinkSection>();
        foreach (var g in groups)
        {
            if (GroupId != "all" && GroupId != g.Id.ToString()) continue;
            var rows = items.Where(i => i.GroupId == g.Id && Matches(q, i, g.Title)).OrderBy(i => i.Sort)
                .Select(i => Row(i, hue[g.Id], q)).ToList();
            if (rows.Count > 0) sections.Add(new LinkSection(g.Title, rows.Count, GroupId == "all", rows));
        }
        Sections = sections;
        IsEmpty = sections.Count == 0;
        EmptyText = q.Length > 0 ? $"По запросу «{q}» ссылок нет. Попробуйте часть названия или домена." : "В этой группе пока нет ссылок.";

        var n = items.Count;
        Subtitle = $"{n} {UptimeText.Plural(n, "ссылка", "ссылки", "ссылок")} в {groups.Count} " +
                   $"{UptimeText.Plural(groups.Count, "группе", "группах", "группах")}" +
                   (offline ? $" · сохранённая копия от {Session.TimeText(Session.UpdatedAt ?? at)}" : "");
        HasData = true;
    }

    LinkRow Row(CatalogItemEntry i, double hue, string q)
    {
        var (state, text) = offline ? ("nul", "нет связи") : i.Status switch
        {
            CatalogStatus.Ok => ("ok", "открывается"),
            CatalogStatus.Down => ("down", "не отвечает"),
            _ => ("nul", "не проверяется"),
        };
        var t = i.Title.Trim();
        return new LinkRow(t, i.Url, Address(i.Url), hue, t.Length > 0 ? t[..1].ToUpperInvariant() : "?", state, text,
            i.Tags.Select(x => new TagPart(x, q)).ToList(), q);
    }
}
