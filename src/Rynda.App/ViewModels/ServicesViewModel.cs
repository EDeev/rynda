using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Переключатель вида: подпись и число (число обновляется, сам элемент остаётся — выбор не сбрасывается) */
public sealed partial class SegmentItem(string title) : ObservableObject
{
    public string Title { get; } = title;

    [ObservableProperty]
    public partial int Count { get; set; }
}

/* Пункт выбора сервера: Code = "all" — все серверы */
public sealed record ServerOption(string Code, string Title, string Name, bool IsSelected);

/* Экран «Сервисы и сайты»: доступность за 30 дней по истории алертов, фильтры, список по серверам, карточка сервиса */
public sealed partial class ServicesViewModel(AppSession session, IRyndaData data) : ScreenViewModel(session, data)
{
    UptimeSnapshot? snapshot;
    string? groupsSignature;

    public override string Title => Tr("Сервисы и сайты");

    public IReadOnlyList<SegmentItem> Kinds { get; } =
        [new(Tr("Все")), new(Tr("Сервисы")), new(Tr("Сайты")), new(Tr("С проблемами"))];

    /* Выбранный вид: индекс в Kinds (ListBox.SelectedIndex) */
    [ObservableProperty]
    public partial int KindIndex { get; set; }

    [ObservableProperty]
    public partial string ServerCode { get; private set; } = "all";

    [ObservableProperty]
    public partial string ServerLabel { get; private set; } = Tr("Сервер: все");

    [ObservableProperty]
    public partial bool IsServerSheetOpen { get; set; }

    [ObservableProperty]
    public partial bool HasData { get; private set; }

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    /* Герой: «98,80» и подпись */
    [ObservableProperty]
    public partial string HeroValue { get; private set; } = "";

    [ObservableProperty]
    public partial string HeroSub { get; private set; } = "";

    [ObservableProperty]
    public partial bool HeroBad { get; private set; }

    [ObservableProperty]
    public partial bool HeroOff { get; private set; }

    public string HeroLabel => Tr("доступность за 30 дней");

    [ObservableProperty]
    public partial string FailuresText { get; private set; } = "";

    [ObservableProperty]
    public partial string DownText { get; private set; } = "";

    [ObservableProperty]
    public partial string ResponseText { get; private set; } = "";

    [ObservableProperty]
    public partial string NowDownText { get; private set; } = "";

    [ObservableProperty]
    public partial bool NowDownHot { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<ServiceGroup> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<ServerOption> ServerOptions { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    public bool ServerFiltered => ServerCode != "all";

    public ServiceFilter Filter => (ServiceFilter)Math.Clamp(KindIndex, 0, 3);

    partial void OnKindIndexChanged(int value) => Rebuild();

    protected override async Task LoadAsync(CancellationToken ct)
    {
        snapshot = await UptimeSnapshot.LoadAsync(Data, ct);
        Rebuild();
        Detail?.Refresh(snapshot);
    }

    public void SelectServer(string code)
    {
        ServerCode = code;
        IsServerSheetOpen = false;
        OnPropertyChanged(nameof(ServerFiltered));
        Rebuild();
    }

    /* Карточка сервиса — лист поверх экрана; null — закрыта */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetailOpen))]
    public partial ServiceDetailViewModel? Detail { get; private set; }

    public bool IsDetailOpen => Detail is not null;

    /* Открыть карточку сервиса листом */
    public void Open(ServiceRow row)
    {
        if (snapshot is not { } s) return;
        Detail = new ServiceDetailViewModel(Session, Data, row.Key, s) { OnClose = CloseDetail };
    }

    [RelayCommand]
    public void CloseDetail() => Detail = null;

    /* «Назад» / Esc: выбор сервера, затем карточка сервиса */
    public override bool CloseSheet()
    {
        if (IsServerSheetOpen) IsServerSheetOpen = false;
        else if (Detail is not null) Detail = null;
        else return false;
        return true;
    }

    static string Server(UptimeSnapshot s, string code) =>
        s.Servers.FirstOrDefault(x => x.Id == code)?.Title ?? code.ToUpperInvariant();

    void Rebuild()
    {
        if (snapshot is not { } s) return;
        var report = s.Report;
        var sum = report.Summary;
        var all = report.Items;
        for (var i = 0; i < Kinds.Count; i++) Kinds[i].Count = ServiceList.Count(all, (ServiceFilter)i);

        var svc = all.Count(i => i.Kind == UptimeKind.Service);
        var sites = all.Count(i => i.Kind == UptimeKind.Site);
        Subtitle = Tr($"{svc} {UptimeText.Plural(svc, "сервис", "сервиса", "сервисов")} и {sites} " +
                   $"{UptimeText.Plural(sites, "сайт", "сайта", "сайтов")} · ") +
                   (s.Live ? Tr("история за 30 дней") : Tr($"данные от {Session.TimeText(Session.UpdatedAt ?? s.At)}")) +
                   (report.Incomplete ? Tr(" · история неполная") : "");

        HeroValue = UptimeText.Percent(sum.Availability).Replace(" %", "");
        HeroSub = Tr($"по {sum.Count} {UptimeText.Plural(sum.Count, "сервису и сайту", "сервисам и сайтам", "сервисам и сайтам")}") +
                  (report.Incomplete ? Tr(", история неполная") + (report.MissingMinutes > 0 ? Tr($" (нет {UptimeText.Duration(report.MissingMinutes)})") : "") : "") +
                  (sum.NoData > 0 ? Tr($", без данных проверки: {sum.NoData}") : "");
        HeroBad = sum.NowDown > 0;
        HeroOff = !s.Live;
        FailuresText = sum.Failures.ToString();
        DownText = UptimeText.Duration(sum.DownMinutes);
        ResponseText = sum.AverageResponseMs is { } ms ? Tr($"{Math.Round(ms)} мс") : "—";
        NowDownText = sum.NowDown.ToString();
        NowDownHot = sum.NowDown > 0;

        var code = ServerCode;
        var shown = all.Where(i => ServiceList.Matches(i, Filter, code)).ToList();
        IsEmpty = shown.Count == 0;
        var groups = ServiceList.Group(shown, s.Servers, MakeRow);
        // Данные не изменились (обычное обновление) — список остаётся как есть, без перерисовки и мигания
        var signature = string.Join("|", groups.Select(g => g.Title + string.Join(",", g.Rows.Select(r =>
            $"{r.Key}:{r.Availability}:{r.Ms}:{r.Cert}:{r.DotBad}{r.DotOff}{r.DotWarn}:{string.Join("", r.Days.Select(d => (int)d))}"))));
        if (signature != groupsSignature)
        {
            groupsSignature = signature;
            Groups = groups;
        }
        ServerLabel = Tr("Сервер: ") + (code == "all" ? Tr("все") : code.ToUpperInvariant());

        var codes = s.Servers.Select(x => x.Id).ToList();
        foreach (var c in all.Where(i => i.Kind == UptimeKind.Service).Select(i => i.Server).OfType<string>().Distinct())
            if (!codes.Contains(c)) codes.Add(c);
        ServerOptions =
        [
            new("all", Tr("Все серверы"), "", code == "all"),
            .. codes.Select(c => new ServerOption(c, c.ToUpperInvariant(), s.Servers.FirstOrDefault(x => x.Id == c)?.Title ?? "", code == c)),
        ];
        HasData = true;
    }

    /* Подсказка столбика за день: «30 ноября» · «простой 45 мин» · «срабатываний: 2» */
    public static string DayLabel(UptimeDay d) =>
        $"{UptimeText.DayLong(d.Start)}\n" +
        (d.DownMinutes > 0 ? Tr("простой ") + UptimeText.Duration(d.DownMinutes)
            : d.DegradedMinutes > 0 ? Tr("ухудшение ") + UptimeText.Duration(d.DegradedMinutes)
            : d.State == Controls.DayState.None ? Tr("нет данных") : Tr("без сбоев")) +
        "\n" + (d.Events > 0 ? Tr($"срабатываний: {d.Events}") : Tr("срабатываний нет"));

    static ServiceRow MakeRow(UptimeItem i)
    {
        var cert = i.CertDaysLeft is { } d ? (int)Math.Round(d) : (int?)null;
        return new ServiceRow(i)
        {
            Ms = i.ResponseMs is { } ms ? Tr($"{Math.Round(ms)} мс") : null,
            Cert = cert is { } c ? Tr($"{c} д") : null,
            CertBad = cert < 14,
            CertWarn = cert is >= 14 and < 30,
            Days = i.Days.Select(x => x.State).ToList(),
            DayLabels = i.Days.Select(DayLabel).ToList(),
            Availability = UptimeText.Percent(i.Availability),
            AvailabilityBad = i.Availability < 95,
            AvailabilityWarn = i.Availability is >= 95 and < 99.5,
        };
    }
}
