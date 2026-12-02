using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

public sealed record IncidentRow(long Id, string Title, string? Code, string? Service, int Repeats, string Duration, string Time,
    bool IsOpen, bool IsUnknown = false)
{
    public bool HasCode => Code is not null;
    public bool HasService => Service is not null;
    public bool HasRepeats => Repeats > 0;
    public string RepeatsText => $"повторов: {Repeats}";
    /* Закрыт — только подтверждённое восстановление; «неизвестно» (опрос прерывался) — не закрыт */
    public bool IsClosed => !IsOpen && !IsUnknown;
}

public sealed record IncidentDay(string Label, int Count, IReadOnlyList<IncidentRow> Rows)
{
    public string Header => Label.ToUpperInvariant();
}

/* Шаг хронологии: Kind — bad (проблема), mid (замечена снова), ok (в норме), none (ещё идёт) */
public sealed record TimelineStep(string Label, string Detail, string Kind, bool IsLast = false)
{
    public bool IsBad => Kind == "bad";
    public bool IsMid => Kind == "mid";
    public bool IsOk => Kind == "ok";
}

/* Карточка инцидента (лист): заголовок, чипы, плитки и хронология */
public sealed record IncidentSheet(long Id, string Title, string? Code, bool IsOpen, string Number, string Duration, string Repeats,
    string Service, IReadOnlyList<TimelineStep> Steps, bool IsUnknown = false)
{
    public bool HasCode => Code is not null;
    public bool IsClosed => !IsOpen && !IsUnknown;
    public string StateText => IsOpen ? "идёт" : IsUnknown ? "не подтверждён" : "закрыт";
}

/* Раздел «История»: инциденты за период, по дням. Данные — через IRyndaData; карточка — по нажатию на строку.
   Уведомление открывает инцидент через IncidentsViewModel (он ходит в API сам) — его Detail показывается этим же листом. */
public sealed partial class HistoryViewModel : ScreenViewModel
{
    const int MaxDays = 30;
    static readonly Regex Sync = new(@"^forgejo-sync on dorm: no successful run for (.+)$", RegexOptions.Compiled);
    static readonly Regex Probe = new(@"^Probe failed: (\S+) \((\w+)\)$", RegexOptions.Compiled);

    readonly IncidentsViewModel incidents;
    IReadOnlyList<IncidentSummary> all = [];
    IReadOnlyList<IncidentGap> gaps = [];
    DateTimeOffset? monitoringSince;
    bool interrupted;   // за срок были настоящие перерывы наблюдения (не время до начала записи)
    IReadOnlyDictionary<string, string> servers = new Dictionary<string, string>();
    IReadOnlyDictionary<string, string> jobs = new Dictionary<string, string>();
    DateTimeOffset now = DateTimeOffset.UtcNow;
    bool cardFromNotification;

    public HistoryViewModel(AppSession session, IRyndaData data, IncidentsViewModel incidents) : base(session, data)
    {
        this.incidents = incidents;
        Periods = [new("24 ч", 24), new("7 д", 168), new("30 д", 720)];
        PeriodIndex = 2;
        incidents.PropertyChanged += OnIncidents;
    }

    public override string Title => "История";

    public IReadOnlyList<SegItem> Periods { get; }

    [ObservableProperty]
    public partial int PeriodIndex { get; set; }

    /* Код сервера для фильтра: «all» или код */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerLabel), nameof(ServerIsSet))]
    public partial string ServerFilter { get; set; } = "all";

    [ObservableProperty]
    public partial bool OnlyOpen { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<Choice> ServerChoices { get; private set; } = [new("all", "Все")];

    /* Пункты меню сервера: «Все серверы» и только те, по которым есть инциденты за выбранный период */
    [ObservableProperty]
    public partial IReadOnlyList<ServerOption> ServerOptions { get; private set; } = [new("all", "Все серверы", "", true)];

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(EmptyTitle), nameof(EmptyText))]
    public partial IReadOnlyList<IncidentDay> Days { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCardOpen))]
    public partial IncidentSheet? Card { get; private set; }

    /* Лист выбора сервера (на телефоне; на компьютере — меню у чипа) */
    [ObservableProperty]
    public partial bool IsServerSheetOpen { get; set; }

    public bool IsCardOpen => Card is not null;
    public bool IsEmpty => Days.Count == 0;
    public string ServerLabel => $"Сервер: {(ServerFilter == "all" ? "все" : Labels.Code(ServerFilter))}";
    public bool ServerIsSet => ServerFilter != "all";
    public string EmptyTitle => OnlyOpen ? "Открытых нет" : "Пусто";
    public string EmptyText => OnlyOpen ? "Все инциденты закрыты."
        : interrupted ? "Инцидентов не замечено, но наблюдение прерывалось." : "За выбранный срок инцидентов не было.";

    /* Пропуски наблюдения за выбранный срок: «Наблюдения не было 5 ч 12 мин» — иначе пустой список выглядел бы как «всё хорошо» */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGapNote), nameof(EmptyText))]
    public partial string? GapNote { get; private set; }

    public bool HasGapNote => GapNote is not null;

    /* Сменили срок: выбранного сервера без инцидентов в новом сроке в меню уже нет — фильтр сбрасывается на «Все» */
    partial void OnPeriodIndexChanged(int value)
    {
        if (ServerFilter != "all" && !ServersInPeriod().Contains(ServerFilter)) ServerFilter = "all";   // пересоберёт список
        else Build();
    }

    HashSet<string> ServersInPeriod()
    {
        var from = now.AddHours(Periods[Math.Clamp(PeriodIndex, 0, Periods.Count - 1)].Value * -1);
        return all.Where(i => i.Server is not null && InPeriod(i, from)).Select(i => i.Server!).ToHashSet();
    }
    partial void OnServerFilterChanged(string value) => Build();
    partial void OnOnlyOpenChanged(bool value) => Build();

    protected override async Task LoadAsync(CancellationToken ct)
    {
        // Всегда читаем максимальный период: 24 ч и 7 д отбираются здесь же, без нового запроса
        var since = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(1 - MaxDays);
        var list = Data.IncidentsAsync(new IncidentFilter(Since: since), ct);
        var serversTask = Data.ServersAsync(ct);
        var services = Data.ServicesAsync(ct);
        await Task.WhenAll(list, serversTask, services);
        all = list.Result.Value.Incidents;
        gaps = list.Result.Value.Coverage?.Gaps ?? [];
        monitoringSince = list.Result.Value.Coverage?.MonitoringSince;
        now = list.Result.At;
        servers = serversTask.Result.Value.Servers.ToDictionary(s => s.Id, s => s.Title);
        jobs = services.Result.Value.Services.GroupBy(s => s.Job)
            .ToDictionary(g => g.Key, g => g.First().Title.Split(" · ")[0]);
        Build();
    }

    void Build()
    {
        var openCount = all.Count(IsOpen);
        var unknownCount = all.Count(IsUnknown);
        Subtitle = $"{all.Count} {Labels.Plural(all.Count, "инцидент", "инцидента", "инцидентов")} за 30 дней · "
            + string.Join(", ", new[]
            {
                openCount > 0 ? $"{openCount} открыто" : null,
                unknownCount > 0 ? $"{unknownCount} не {Labels.Plural(unknownCount, "подтверждён", "подтверждены", "подтверждены")}" : null,
            }.Where(t => t is not null).DefaultIfEmpty("все закрыты"));
        var from = now.AddHours(Periods[Math.Clamp(PeriodIndex, 0, Periods.Count - 1)].Value * -1);
        // Серверы с инцидентами за период (по порядку серверов)
        var inPeriod = ServersInPeriod();
        var codes = servers.Keys.Where(inPeriod.Contains).Concat(inPeriod.Where(c => !servers.ContainsKey(c)).Order()).ToList();
        ServerOptions =
        [
            new("all", "Все серверы", "", ServerFilter == "all"),
            .. codes.Select(c => new ServerOption(c, Labels.Code(c), servers.GetValueOrDefault(c, ""), ServerFilter == c)),
        ];
        ServerChoices = [new("all", "Все"), .. codes.Select(c => new Choice(c, Labels.Code(c)))];
        GapNote = Gaps(from, now);
        var shown = all.Where(i => InPeriod(i, from)
                && (ServerFilter == "all" || i.Server == ServerFilter) && (!OnlyOpen || !IsClosed(i)))
            .OrderByDescending(i => i.StartedAt).ToList();
        var days = shown.GroupBy(i => Labels.Day(i.StartedAt))
            .Select(g => new IncidentDay(Labels.DayLabel(g.Key, now), g.Count(), g.Select(Row).ToList())).ToList();
        // Данные не изменились (обычное обновление) — список остаётся как есть, без перерисовки и мигания
        var signature = string.Join("|", days.Select(d => d.Label + string.Join(",", d.Rows.Select(r => $"{r.Id}:{r.Duration}:{r.Time}:{r.IsOpen}:{r.IsUnknown}"))));
        if (signature == daysSignature) return;
        daysSignature = signature;
        Days = days;
    }

    string? daysSignature;

    /* Три состояния API: open — идёт; resolved — восстановление подтверждено; unknown — опрос прерывался, и закрытие
       никто не подтвердил. «Неизвестно» нельзя показывать закрытым */
    static bool IsOpen(IncidentSummary i) => i.State == "open";
    static bool IsClosed(IncidentSummary i) => i.State == "resolved";
    static bool IsUnknown(IncidentSummary i) => !IsOpen(i) && !IsClosed(i);

    /* Когда инцидент последний раз был «жив» для фильтра периода: конец, подтверждение (точного конца может не быть),
       последнее наблюдение */
    static DateTimeOffset End(IncidentSummary i) => i.ResolvedAt ?? i.ConfirmedAt ?? i.LastObservedAt ?? i.StartedAt;

    static bool InPeriod(IncidentSummary i, DateTimeOffset from) => IsOpen(i) || End(i) >= from || i.StartedAt >= from;

    /* Пропуски наблюдения, пересекающиеся со сроком: общая длительность словами; null — пропусков не было */
    string? Gaps(DateTimeOffset from, DateTimeOffset to)
    {
        // Время до начала записи — не авария: «история ведётся с …» (по MonitoringSince; нет — наблюдений ещё не было);
        // перерывы наблюдения — отдельно, их длительностью
        var beforeStart = gaps.Any(g => g.Reason == "before_monitoring" && g.To > from);
        var minutes = Merge(gaps.Where(g => g.Reason != "before_monitoring")
                .Select(g => (Max(g.From, from), Min(g.To, to))).Where(g => g.Item2 > g.Item1))
            .Sum(g => (g.Item2 - g.Item1).TotalMinutes);
        interrupted = minutes >= 1;
        var parts = new List<string>();
        if (beforeStart)
            parts.Add(monitoringSince is { } since ? $"История ведётся с {Labels.DayMonth(since)}" : "Наблюдение ещё не начиналось");
        if (minutes >= 1) parts.Add($"наблюдения не было {Labels.Duration(minutes)} — в это время инциденты могли пройти незамеченными");
        if (parts.Count == 0) return null;
        var text = string.Join(", ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    static IEnumerable<(DateTimeOffset, DateTimeOffset)> Merge(IEnumerable<(DateTimeOffset, DateTimeOffset)> spans)
    {
        (DateTimeOffset From, DateTimeOffset To)? cur = null;
        foreach (var (f, t) in spans.OrderBy(x => x.Item1))
        {
            if (cur is { } c && f <= c.To) cur = (c.From, Max(c.To, t));
            else
            {
                if (cur is { } done) yield return done;
                cur = (f, t);
            }
        }
        if (cur is { } last) yield return last;
    }

    IncidentRow Row(IncidentSummary i)
    {
        var open = IsOpen(i);
        var unknown = IsUnknown(i);
        var time = open ? $"с {Labels.Time(i.StartedAt)} · идёт" : unknown ? $"{Labels.Time(i.StartedAt)} · не подтверждён" : Labels.Time(i.StartedAt);
        return new(i.Id, Humanize(i.Title), i.Server is null ? null : Labels.Code(i.Server), ServiceName(i.Service), i.Repeats,
            DurationOf(i), time, open, unknown);
    }

    string? ServiceName(string? job) => job is null ? null
        : jobs.TryGetValue(job, out var name) ? name : job == "blackbox_http" ? "Проверка сайтов" : null;

    /* Конец неизвестен — длительность тоже: между наблюдениями сбой мог кончиться и начаться снова */
    string DurationOf(IncidentSummary i) => IsOpen(i) ? Labels.Duration(now - i.StartedAt)
        : i.DurationSeconds is { } s ? Labels.Duration(s / 60.0)
        : i.ResolvedAt is { } r ? Labels.Duration(r - i.StartedAt)
        : IsUnknown(i) ? "неизвестно" : "—";

    /* Заголовок для людей: служебные английские формулировки — по-русски */
    public static string Humanize(string title)
    {
        if (Sync.Match(title) is { Success: true } m)
            return "Зеркалирование репозиториев на dorm: нет успешного запуска уже "
                + Regex.Replace(Regex.Replace(Regex.Replace(m.Groups[1].Value, @"(\d+)h", "$1\u00A0ч"), @"(\d+)m", "$1\u00A0мин"), @"(\d+)s", "$1\u00A0с");
        if (Probe.Match(title) is { Success: true } p)
            return "Сайт не открывается при проверке: " + Labels.Host(p.Groups[1].Value);
        return title;
    }

    // ---------- карточка ----------

    [RelayCommand]
    async Task OpenCard(IncidentRow row)
    {
        cardFromNotification = false;
        var summary = all.FirstOrDefault(i => i.Id == row.Id);
        if (summary is null) return;
        Card = Sheet(summary, []);
        try
        {
            var detail = await Data.IncidentAsync(row.Id);
            if (Card?.Id == row.Id) Card = Sheet(detail.Value.Incident, detail.Value.Timeline, detail.Value.Coverage?.Gaps);
        }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException)
        {
            // Хватит и того, что есть в списке: карточка уже показана
        }
    }

    protected override void ForgetShown()
    {
        all = [];
        gaps = [];
        monitoringSince = null;
        interrupted = false;
        daysSignature = null;
        Days = [];
        Card = null;
    }

    public override bool CloseSheet()
    {
        if (IsServerSheetOpen) IsServerSheetOpen = false;
        else if (Card is not null) CloseCard();
        else return false;
        return true;
    }

    [RelayCommand]
    void CloseCard()
    {
        Card = null;
        if (incidents.IsShowingDetail) _ = incidents.ReturnToListAsync();
    }

    /* Уведомление открыло инцидент (IncidentsViewModel сам сходил в API): показываем его тем же листом */
    void OnIncidents(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IncidentsViewModel.Detail) && incidents.Detail is { } detail)
        {
            cardFromNotification = true;
            Card = Sheet(detail.Incident, detail.Timeline, detail.Coverage?.Gaps);
        }
        else if (e.PropertyName is nameof(IncidentsViewModel.Detail) or nameof(IncidentsViewModel.IsShowingDetail)
                 && cardFromNotification && !incidents.IsShowingDetail)
        {
            cardFromNotification = false;
            Card = null;
        }
    }

    IncidentSheet Sheet(IncidentSummary x, IReadOnlyList<IncidentTimelineEvent> timeline, IReadOnlyList<IncidentGap>? sheetGaps = null)
    {
        var open = IsOpen(x);
        var unknown = IsUnknown(x);
        var code = x.Server is null ? null : Labels.Code(x.Server);
        var service = ServiceName(x.Service);
        var steps = new List<(DateTimeOffset At, TimelineStep Step)>
        {
            (x.StartedAt, new("Проблема", Moment(x.StartedAt, string.Join(" · ", new[] { code, service }.Where(t => t is not null))), "bad")),
        };
        steps.AddRange(timeline.Where(t => t.IsRepeat).Select(t => (t.At, new TimelineStep("Сбой повторился", Moment(t.At, null), "mid"))));
        if (x.LastObservedAt is { } seen && x.StartedAt < seen)
            steps.Add((seen, new("Последний раз замечена", Moment(seen, null), "mid")));
        // Пропуски наблюдения внутри инцидента: в это время его состояние неизвестно
        var end = open || unknown ? now : End(x);
        foreach (var g in sheetGaps ?? [])
            if (g.To > x.StartedAt && g.From < end)
                steps.Add((g.From, new("Наблюдения не было", $"{Labels.DateTime(g.From)} — {Labels.DateTime(g.To)}", "mid")));
        if (!open)
        {
            if (x.ResolvedAt is { } r) steps.Add((r, new("В норме", Moment(r, "прошло " + DurationOf(x)), "ok")));
            if (x.ConfirmedAt is { } c) steps.Add((c, new("Закрытие подтверждено", Moment(c, null), "ok")));
        }
        var ordered = steps.OrderBy(s => s.At).Select(s => s.Step).ToList();
        if (open) ordered.Add(new("Всё ещё идёт", "уже " + DurationOf(x), "none"));
        if (unknown) ordered.Add(new("Закрытие не подтверждено", "опрос алертов прерывался — неизвестно, когда сбой кончился", "none"));
        ordered[^1] = ordered[^1] with { IsLast = true };
        return new(x.Id, Humanize(x.Title), code, open, $"№ {x.Id}", DurationOf(x),
            x.Repeats > 0 ? x.Repeats.ToString() : "не было", service ?? "—", ordered, unknown);
    }

    static string Moment(DateTimeOffset at, string? extra) =>
        Labels.DateTime(at) + (string.IsNullOrEmpty(extra) ? "" : " · " + extra);

    // ---------- сервер ----------

    [RelayCommand]
    void PickServer(string? code)
    {
        ServerFilter = string.IsNullOrEmpty(code) ? "all" : code;
        IsServerSheetOpen = false;
    }

    [RelayCommand]
    void CloseServerSheet() => IsServerSheetOpen = false;
}
