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
    /* Что правит нажатие в режиме правки: запись Rynda или ссылка каталога */
    public WatchEntry? Watch { get; init; }
    public CatalogItemEntry? Item { get; init; }
    public bool IsManaged => Watch?.Managed ?? Item?.Managed ?? false;
    public bool IsPort => Watch?.Kind == WatchKind.Port;
    /* Порт в браузере не открыть */
    public bool CanOpen => !IsPort;
    public bool IsEditMode { get; init; }
    public bool ShowExternal => CanOpen && !IsEditMode;
    public bool ShowPencil => IsEditMode && !IsManaged;
    public string? StateNote { get; init; }
    public string Tip => StateNote ?? Url;
    public bool HasTags => Tags.Count > 0;
    public bool IsDown => State == "down";
    public bool IsNul => State == "nul";
}

public sealed record LinkSection(string Title, int Count, bool ShowHeader, IReadOnlyList<LinkRow> Rows);

/* Экран «Сайты и админки»: каталог ссылок с состоянием, поиск по всему, чипы групп */
public sealed partial class SitesViewModel(AppSession session, IRyndaData data, AddViewModel? adding = null) : ScreenViewModel(session, data)
{
    const string SitesGroup = "own:sites", PortsGroup = "own:ports";

    public AddViewModel? Adding => adding;

    /* Правка: нажатие на строку открывает не сайт, а его настройки */
    [ObservableProperty]
    public partial bool IsEditMode { get; set; }

    partial void OnIsEditModeChanged(bool value) => Rebuild();

    public void Edit(LinkRow row)
    {
        if (row.Watch is { } w) adding?.Edit(w);
        else if (row.Item is { } i) adding?.Edit(i, catalog?.Groups.FirstOrDefault(g => g.Id == i.GroupId)?.Title);
    }

    /* Совсем ничего не добавлено - вместо пустого каталога приглашение */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCatalog))]
    public partial bool IsBlank { get; private set; }

    static readonly double[] Hues = [24, 160, 205, 268, 340, 45, 120, 300];
    CatalogResponse? catalog;
    bool offline;
    DateTimeOffset at;

    public override string Title => Tr("Сайты и админки");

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
    [NotifyPropertyChangedFor(nameof(HasCatalog))]
    public partial bool HasData { get; private set; }
    public bool HasCatalog => HasData && !IsBlank;

    partial void OnQueryChanged(string value) => Rebuild();

    public void SelectGroup(string id)
    {
        GroupId = id;
        Rebuild();
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        var watches = adding?.LoadAsync(ct) ?? Task.CompletedTask;
        var reply = await Data.CatalogAsync(ct);
        await watches;
        adding?.SetGroups(reply.Value.Groups.Where(g => g.DeletedAt is null && reply.Value.Items.Any(i => i.GroupId == g.Id && i.DeletedAt is null))
            .OrderBy(g => g.Sort).Select(g => g.Title));
        if (adding?.CanAdd != true) IsEditMode = false;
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
        var items = c.Items.Where(i => i.DeletedAt is null).ToList();
        /* Группа без ссылок не показывается: удалили последнюю - группа ушла вместе с ней */
        var groups = c.Groups.Where(g => g.DeletedAt is null && items.Any(i => i.GroupId == g.Id)).OrderBy(g => g.Sort).ToList();
        var own = adding?.Watches?.Items ?? [];
        var sites = own.Where(w => w.Kind == WatchKind.Site).ToList();
        var ports = own.Where(w => w.Kind == WatchKind.Port).ToList();
        if (GroupId != "all" && !(GroupId == SitesGroup && sites.Count > 0 || GroupId == PortsGroup && ports.Count > 0 || groups.Any(g => g.Id.ToString() == GroupId))) GroupId = "all";
        var hue = groups.Select((g, i) => (g.Id, Hue: Hues[i % Hues.Length])).ToDictionary(x => x.Id, x => x.Hue);
        var title = groups.ToDictionary(g => g.Id, g => g.Title);

        Chips =
        [
            new("all", Tr("Все"), items.Count + sites.Count + ports.Count, GroupId == "all"),
            .. sites.Count > 0 ? [new GroupChip(SitesGroup, Tr("Сайты"), sites.Count, GroupId == SitesGroup)] : Array.Empty<GroupChip>(),
            .. ports.Count > 0 ? [new GroupChip(PortsGroup, Tr("Порты и адреса"), ports.Count, GroupId == PortsGroup)] : Array.Empty<GroupChip>(),
            .. groups.Select(g => new GroupChip(g.Id.ToString(), g.Title, items.Count(i => i.GroupId == g.Id), GroupId == g.Id.ToString())),
        ];

        var q = Query.Trim();
        var sections = new List<LinkSection>();
        void Own(string id, string name, List<WatchEntry> list, double color)
        {
            if (GroupId != "all" && GroupId != id) return;
            var rows = list.Where(w => q.Length == 0 || $"{w.Title} {w.Target} {name}".Contains(q, StringComparison.CurrentCultureIgnoreCase)).Select(w => Row(w, color, q)).ToList();
            if (rows.Count > 0) sections.Add(new LinkSection(name, rows.Count, GroupId == "all", rows));
        }
        Own(SitesGroup, Tr("Сайты"), sites, 205);
        Own(PortsGroup, Tr("Порты и адреса"), ports, 268);
        foreach (var g in groups)
        {
            if (GroupId != "all" && GroupId != g.Id.ToString()) continue;
            var rows = items.Where(i => i.GroupId == g.Id && Matches(q, i, g.Title)).OrderBy(i => i.Sort)
                .Select(i => Row(i, hue[g.Id], q)).ToList();
            if (rows.Count > 0) sections.Add(new LinkSection(g.Title, rows.Count, GroupId == "all", rows));
        }
        Sections = sections;
        IsEmpty = sections.Count == 0;
        EmptyText = q.Length > 0 ? Tr($"По запросу «{q}» ссылок нет. Попробуйте часть названия или домена.") : Tr("В этой группе пока нет ссылок.");

        IsBlank = items.Count + sites.Count + ports.Count == 0 && adding?.CanAdd == true;
        if (IsBlank) IsEmpty = false;
        static string Count(int n, string one, string few, string many) => $"{n} {UptimeText.Plural(n, one, few, many)}";
        if (sites.Count + ports.Count > 0 || IsBlank)
        {
            string[] parts = [.. sites.Count > 0 ? [Count(sites.Count, "сайт", "сайта", "сайтов")] : Array.Empty<string>(),
                .. ports.Count > 0 ? [Count(ports.Count, "порт", "порта", "портов")] : Array.Empty<string>(),
                .. items.Count > 0 ? [Count(items.Count, "ссылка", "ссылки", "ссылок")] : Array.Empty<string>()];
            Subtitle = (parts.Length == 0 ? Tr("пока пусто") : string.Join(", ", parts)) + (offline ? Tr($" · сохранённая копия от {Session.TimeText(Session.UpdatedAt ?? at)}") : "");
            HasData = true;
            return;
        }
        var n = items.Count;
        Subtitle = Tr($"{n} {UptimeText.Plural(n, "ссылка", "ссылки", "ссылок")} в {groups.Count} " +
                   $"{UptimeText.Plural(groups.Count, "группе", "группах", "группах")}") +
                   (offline ? Tr($" · сохранённая копия от {Session.TimeText(Session.UpdatedAt ?? at)}") : "");
        HasData = true;
    }

    LinkRow Row(WatchEntry w, double hue, string q)
    {
        var (state, text) = offline ? ("nul", Tr("нет связи")) : w.State switch
        {
            { Up: true } => ("ok", w.Kind == WatchKind.Port ? Tr("отвечает") : Tr("открывается")),
            { Up: false } => ("down", Tr("не отвечает")),
            _ => ("nul", Tr("свежей проверки нет")),
        };
        return new LinkRow(w.Title, w.Target, w.Kind == WatchKind.Port ? w.Target : Address(w.Target), hue, w.Title[..1].ToUpperInvariant(), state, text, [], q)
        {
            Watch = w, IsEditMode = IsEditMode,
            StateNote = !offline && w.State is { } s ? s.Problem is { } p ? char.ToUpperInvariant(p[0]) + p[1..] : s.Ms is { } ms ? Tr($"{w.Target}, {ms:0} мс") : null : null,
        };
    }

    LinkRow Row(CatalogItemEntry i, double hue, string q)
    {
        var (state, text) = offline ? ("nul", Tr("нет связи")) : i.Status switch
        {
            CatalogStatus.Ok => ("ok", Tr("открывается")),
            CatalogStatus.Down => ("down", Tr("не отвечает")),
            _ => ("nul", Tr("не проверяется")),
        };
        var t = i.Title.Trim();
        return new LinkRow(t, i.Url, Address(i.Url), hue, t.Length > 0 ? t[..1].ToUpperInvariant() : "?", state, text,
            i.Tags.Select(x => new TagPart(x, q)).ToList(), q) { Item = i, IsEditMode = IsEditMode };
    }
}
