using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Чип: короткая плашка (значок, текст, оттенок) — «Все отвечают», «101 сбой» */
public sealed record ChipModel(string Text, string Kind = "", string? Icon = null)
{
    public bool IsOk => Kind == "ok";
    public bool IsBad => Kind == "bad";
    public bool HasIcon => Icon is not null;
}

/* Экран «Серверы» (раздел 1): сводка, быстрые плитки, карточка сервисов и карточки серверов. */
public sealed partial class ServersViewModel : ScreenViewModel
{
    /* Сбои, по которым считаем «сбоев за 30 дней» (временно, пока точный расчёт делает экран сервисов) */

    readonly IServiceProvider? services;

    public ServersViewModel(AppSession session, IRyndaData data, IServiceProvider? services = null, AddViewModel? adding = null) : base(session, data)
    {
        this.services = services;
        Adding = adding;
    }

    public AddViewModel? Adding { get; }

    /* Серверов нет: вместо сводки «0/0» - приглашение. Nothing - не добавлено вообще ничего */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServers))]
    public partial bool IsBlank { get; private set; }
    public bool HasServers => !IsBlank;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BlankTitle), nameof(BlankText), nameof(BlankButton))]
    public partial bool IsNothing { get; private set; }
    public string BlankTitle => IsNothing ? Tr("Что будем наблюдать?") : Tr("Серверов пока нет");
    public string BlankText => IsNothing ? Tr("Добавьте первый сайт или сервер. Через минуту здесь появится состояние, а при сбое придёт уведомление.")
        : Tr("Понадобится одна команда на самом сервере, приложение её покажет.");
    public string BlankButton => IsNothing ? Tr("Добавить") : Tr("Добавить сервер");

    [RelayCommand]
    void AddFirst() => Adding?.OpenCommand.Execute(IsNothing ? null : AddKind.Server);

    public override string Title => Tr("Серверы");

    public ObservableCollection<ServerCardModel> Cards { get; } = [];
    public ObservableCollection<ChipModel> ServiceChips { get; } = [];

    // ----- крупная плитка-сводка -----
    [ObservableProperty]
    public partial int OnlineCount { get; private set; }

    [ObservableProperty]
    public partial int TotalCount { get; private set; }

    /* ok / bad / off — градиент плитки */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeroBad), nameof(HeroOff))]
    public partial string HeroKind { get; private set; } = "ok";

    [ObservableProperty]
    public partial string HeroSub { get; private set; } = "";

    public bool HeroBad => HeroKind == "bad";
    public bool HeroOff => HeroKind == "off";

    // ----- быстрые плитки -----
    [ObservableProperty]
    public partial string HistoryValue { get; private set; } = "—";

    [ObservableProperty]
    public partial string HistoryLabel { get; private set; } = Tr("инцидентов за неделю");

    [ObservableProperty]
    public partial string CertValue { get; private set; } = "—";

    [ObservableProperty]
    public partial bool CertWarn { get; private set; }

    [ObservableProperty]
    public partial string AlertValue { get; private set; } = "—";

    [ObservableProperty]
    public partial string AlertLabel { get; private set; } = Tr("активных алертов");

    [ObservableProperty]
    public partial bool AlertHot { get; private set; }

    [ObservableProperty]
    public partial string LinksValue { get; private set; } = "—";

    // ----- карточка «Сервисы и сайты» -----
    [ObservableProperty]
    public partial string ServicesSubtitle { get; private set; } = "";

    /* Карточка, на которой стоит карусель (телефон): «Узлы · 1 из 6» */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CarouselCaption))]
    public partial int CarouselIndex { get; set; }

    public string CarouselCaption => Tr($"{Math.Min(CarouselIndex + 1, Math.Max(Cards.Count, 1))} из {Cards.Count}");

    /* Положение карточки на экране (в координатах окна), чтобы экран сервера «вырос» из неё и вернулся в неё.
       Задаёт вид, пока он показан */
    public Func<string, (Rect Bounds, double Radius)?>? CardLocator { get; set; }

    // ----- загрузка -----
    protected override async Task LoadAsync(CancellationToken ct)
    {
        var serversTask = Data.ServersAsync(ct);
        var alertsTask = Optional(Data.AlertsAsync(ct));
        var servicesTask = Optional(Data.ServicesAsync(ct));
        var certsTask = Optional(Data.CertsAsync(ct));
        var catalogTask = Optional(Data.CatalogAsync(ct));
        var incidentsTask = Optional(Data.IncidentsAsync(null, ct));
        var historyTask = Optional(Data.AlertHistoryAsync(30, ct));
        var adding = Adding?.LoadAsync(ct) ?? Task.CompletedTask;
        var servers = await serversTask;
        var alerts = await alertsTask;
        Apply(servers, alerts?.Value);
        await adding;
        IsNothing = Adding?.Watches is { Items.Count: 0 };
        IsBlank = servers.IsLive && servers.Value.Servers.Count == 0 && Adding?.CanAdd == true;
        ApplyTiles(alerts?.Value, (await certsTask)?.Value, (await catalogTask)?.Value, await incidentsTask);
        ApplyServices(await servicesTask, await historyTask, servers.IsLive,
            servers.Value.Servers.Where(x => !x.Online).Select(x => x.Id).ToList());
    }

    /* Второстепенные данные: нет ответа — плитка показывает «—», экран не падает. Вход и отмену пропускаем */
    static async Task<Reply<T>?> Optional<T>(Task<Reply<T>> task)
    {
        try { return await task; }
        catch (Exception e) when (e is ApiException or ApiUnavailableException) { return null; }
    }

    /* Сводка и карточки (открыто для тестов) */
    public void Apply(Reply<ServersResponse> reply, AlertsResponse? alerts)
    {
        var list = reply.Value.Servers;
        // Карточки обновляются на месте; лишние убираются, новые добавляются в конец
        for (var i = 0; i < list.Count; i++)
        {
            var card = Cards.FirstOrDefault(c => c.Id == list[i].Id);
            if (card is null)
            {
                card = new ServerCardModel(list[i].Id, i);
                Cards.Insert(Math.Min(i, Cards.Count), card);
            }
            card.Update(list[i], reply.At, ServerText.OfflineSince(alerts, list[i].Id));
        }
        for (var i = Cards.Count - 1; i >= 0; i--)
            if (list.All(s => s.Id != Cards[i].Id)) Cards.RemoveAt(i);

        TotalCount = Cards.Count;
        OnlineCount = Cards.Count(c => c.Online);
        var remarks = Cards.Count(c => !c.Healthy);
        if (!reply.IsLive) (HeroKind, HeroSub) = ("off", Tr("По последним данным"));
        else if (remarks > 0) (HeroKind, HeroSub) = ("bad", Tr("Нужно внимание: ") + ServerText.Remarks(remarks));
        else (HeroKind, HeroSub) = ("ok", Tr("Всё спокойно"));
        OnPropertyChanged(nameof(CarouselCaption));
    }

    void ApplyTiles(AlertsResponse? alerts, IReadOnlyList<CertInfo>? certs, CatalogResponse? catalog, Reply<IncidentsResponse>? incidents)
    {
        if (incidents is not null)
        {
            var from = incidents.At.AddDays(-7);
            var n = incidents.Value.Incidents.Count(i => i.ResolvedAt is null || (i.ResolvedAt ?? i.StartedAt) >= from || i.StartedAt >= from);
            HistoryValue = n.ToString();
            HistoryLabel = ServerText.Plural(n, "инцидент", "инцидента", "инцидентов") + Tr(" за неделю");
        }
        if (certs is { Count: > 0 })
        {
            var days = (int)Math.Round(certs.Min(c => c.DaysLeft));
            CertValue = days.ToString();
            CertWarn = days < Thresholds.CertDays;
        }
        if (alerts is not null)
        {
            var n = alerts.Firing.Count;
            AlertValue = n.ToString();
            AlertHot = n > 0;
            AlertLabel = n == 0 ? Tr("активных алертов") : ServerText.Plural(n, "активный алерт", "активных алерта", "активных алертов");
        }
        if (catalog is not null)
            LinksValue = (catalog.Items.Count(i => i.DeletedAt is null) + (Adding?.Watches?.Items.Count(w => w.Kind != WatchKind.Server) ?? 0)).ToString();
    }

    /* Карточка «Сервисы и сайты»: доступность и сбои за 30 дней — тем же расчётом, что и на экране сервисов (Uptime),
       поэтому цифры на главной и на экране совпадают. Ответ не живой (сохранённая копия) — карточка помечена
       «данные от HH:mm» и «Все отвечают» не пишет. Открыто для тестов */
    public void ApplyServices(Reply<ServicesResponse>? servicesReply, Reply<AlertHistoryResponse>? historyReply, bool serversLive,
        IReadOnlyCollection<string> silent)
    {
        ServiceChips.Clear();
        if (servicesReply is null)
        {
            ServicesSubtitle = Tr("нет данных");
            return;
        }
        var all = servicesReply.Value;
        var report = historyReply is null ? null : Uptime.Compute(all, historyReply.Value, silent);
        var stale = !serversLive || !servicesReply.IsLive || historyReply is { IsLive: false };
        var at = servicesReply.At;
        if (historyReply is not null && historyReply.At < at) at = historyReply.At;
        var total = all.Services.Count + all.Sites.Count;
        var down = report is null
            ? all.Services.Where(s => s.Up == false).Select(s => (Name: s.Title, Server: s.Server))
                .Concat(all.Sites.Where(s => s.Up == false).Select(s => (Name: s.Title, Server: (string?)null))).ToList()
            : report.NowDownItems.Select(i => (i.Name, Server: (string?)i.Server)).ToList();
        var noData = report?.Summary.NoData ?? all.Services.Count(s => s.Up is null) + all.Sites.Count(s => s.Up is null);
        var period = report is null ? "" :
            Tr($" · за 30 дней {UptimeText.Percent(report.Summary.Availability)}") + (report.Incomplete ? Tr(", история неполная") : "");
        var count = report?.Summary.Count ?? total;
        if (stale) ServicesSubtitle = Tr($"данные от {Session.TimeText(at)}") + (down.Count > 0 ? Tr($" · не отвечало: {down.Count}") : "") + period;
        else if (down.Count > 0) ServicesSubtitle = Tr($"не отвечает: {down.Count}") + period;
        else if (noData > 0) ServicesSubtitle = Tr($"{count - noData} из {count} отвечают, без данных проверки: {noData}") + period;
        else ServicesSubtitle = Tr($"{count} из {count} отвечают") + period;

        if (down.Count > 0)
            foreach (var d in down.Take(4))
                ServiceChips.Add(new ChipModel(d.Server is null ? d.Name : $"{d.Name} · {d.Server.ToUpperInvariant()}", "bad", "Warning"));
        else
        {
            if (stale) ServiceChips.Add(new ChipModel(Tr("Данные не свежие"), "", "Clock"));
            else if (noData > 0) ServiceChips.Add(new ChipModel(Tr($"Без данных проверки: {noData}"), "", "Warning"));
            else ServiceChips.Add(new ChipModel(Tr("Все отвечают"), "ok", "Check"));
            if (report is not null)
            {
                var fails = report.Summary.Failures;
                ServiceChips.Add(new ChipModel($"{fails}\u00A0{UptimeText.Plural(fails, "сбой", "сбоя", "сбоев")}"));   // «за 30 дней» — уже в подписи карточки
                if (report.Summary.AverageResponseMs is { } ms)
                    ServiceChips.Add(new ChipModel(Tr($"ответ {Math.Round(ms)}\u00A0мс"), "", "Clock"));
            }
        }
    }

    // ----- переходы -----
    [RelayCommand]
    void OpenHistory() => Session.Navigator.Select(Section.History);

    [RelayCommand]
    void OpenAlerts() => Session.Navigator.Select(Section.Alerts);

    [RelayCommand]
    void OpenSites() => Session.Navigator.Select(Section.Sites);

    [RelayCommand]
    void OpenCerts()
    {
        if (services?.GetService<CertsViewModel>() is { } page) Session.Navigator.Push(page);
        else Session.Navigator.Select(Section.Sites);
    }

    /* Сервисы: на телефоне отдельной вкладки нет — экран открывается поверх, на компьютере — раздел «Сервисы» */
    [RelayCommand]
    void OpenServices()
    {
        if (Session.IsCompact && services?.GetService<ServicesViewModel>() is { } page) Session.Navigator.Push(page);
        else Session.Navigator.Select(Section.Services);
    }

    /* Открыть сервер: экран «вырастет» из карточки, если вид показал, где она (CardLocator) */
    public ServerViewModel OpenServer(string id)
    {
        var page = new ServerViewModel(Session, Data, this, id);
        if (CardLocator?.Invoke(id) is { } place) (page.Origin, page.OriginRadius) = (place.Bounds, place.Radius);
        Session.Navigator.Push(page);
        return page;
    }
}
