using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Services;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Строка списка баз. State: "ok" отвечает, "down" нет, "nul" - свежей проверки ещё нет */
public sealed record BaseRow(WatchEntry Entry, string Title, string Subtitle, string Value, string State)
{
    public bool IsDown => State == "down";
    public bool IsNul => State == "nul";
    /* Замок - у записи из rynda.yml. Найденная в Prometheus тоже только для просмотра, но это видно по подписи */
    public bool IsManaged => Entry.Managed && !Entry.Found;
    public string Tip => Entry.State?.Problem ?? Title;

    public static BaseRow From(WatchEntry w, bool offline)
    {
        var kind = w.Database is { } db ? DatabaseKind.Of(db.Type) : null;
        /* У найденной базы адрес - это экспортёр, а не сама база: вместо него - откуда она взялась */
        var subtitle = $"{w.State?.Database?.Version ?? kind?.Title} · {(w.Found ? Tr("из Prometheus") : w.Target)}";
        var (state, value) = offline ? ("nul", "") : w.State switch
        {
            { Up: true, Ms: var ms } => ("ok", ms is { } v ? Tr($"{v:0} мс") : w.State.Database is { Connections: { } used, MaxConnections: > 0 and var max } ? $"{used}/{max}" : ""),
            { Up: false } => ("down", Tr("сбой")),
            _ => ("nul", Tr("ждём")),
        };
        return new BaseRow(w, w.Title, subtitle, value, state);
    }
}

/* Экран «Базы»: за какими базами данных следит Rynda и отвечают ли они */
public sealed partial class BasesViewModel(AppSession session, IRyndaData data, AddViewModel adding) : ScreenViewModel(session, data)
{
    public override string Title => Tr("Базы");
    public AddViewModel Adding => adding;

    [ObservableProperty]
    public partial IReadOnlyList<BaseRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial string Subtitle { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsBlank { get; private set; }

    /* Почему пусто: ещё не добавляли, сервер старше 2.0, старый снимок, список не загрузился */
    [ObservableProperty]
    public partial string BlankText { get; private set; } = "";

    protected override async Task LoadAsync(CancellationToken ct)
    {
        await adding.LoadAsync(ct);
        var list = adding.Watches?.Items.Where(w => w.Kind == WatchKind.Database).ToList();
        Rows = (list ?? []).Select(w => BaseRow.From(w, Session.IsOffline && !Session.IsSnapshot && !Session.IsDemo)).OrderByDescending(r => r.IsDown).ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        IsBlank = Rows.Count == 0;
        var (down, unknown) = (Rows.Count(r => r.IsDown), Rows.Count(r => r.IsNul));
        /* Без свежих данных - не "все отвечают": так выглядел бы сбой Prometheus */
        Subtitle = list is null ? Tr("списка нет") : IsBlank ? Tr("пока пусто") : $"{Rows.Count} {UptimeText.Plural(Rows.Count, "база", "базы", "баз")}, "
            + (down > 0 ? $"{down} {UptimeText.Plural(down, "не отвечает", "не отвечают", "не отвечают")}" : unknown > 0 ? Tr($"без свежих данных: {unknown}") : Tr("все отвечают"));
        BlankText = list is not null ? Tr("Rynda подключается только для чтения и раз в минуту проверяет, отвечает ли база. Базы с экспортёром в Prometheus появятся здесь сами.")
            : adding.IsUnsupported ? Session.IsSnapshot ? Tr("В этом снимке списка баз нет.") : Tr("Сервер Rynda старше версии 2.0: за базами он следить не умеет. Обновите его.")
            : Session.IsOffline && !Session.IsSnapshot ? Tr("Нет связи с сервером, а сохранённого списка ещё нет.")
            : Tr("Список баз не загрузился. ") + adding.LoadProblem;
    }

    protected override void ForgetShown() => Rows = [];

    [RelayCommand]
    public void Open(BaseRow row) => Session.Navigator.Push(new BaseViewModel(Session, Data, adding, row.Entry));

    [RelayCommand]
    void Add() => adding.OpenCommand.Execute(AddKind.Database);
}

/* Плитка страницы базы: подпись, число, приписка и полоска (у соединений) */
public sealed record BaseTile(string Label, string Value, string? Note = null, double? Meter = null, bool IsBad = false, bool IsWarn = false)
{
    public bool HasNote => Note is not null;
    public bool HasMeter => Meter is not null;
}

/* Страница базы: состояние, соединения, размер, графики времени ответа и соединений */
public sealed partial class BaseViewModel : ScreenViewModel
{
    static readonly ChartRange[] Periods = [ChartRange.Hour, ChartRange.Day, ChartRange.Week, ChartRange.Month];
    readonly AddViewModel adding;

    public BaseViewModel(AppSession session, IRyndaData data, AddViewModel adding, WatchEntry entry) : base(session, data)
    {
        this.adding = adding;
        Entry = entry;
        /* Время ответа экспортёр не меряет: у найденной в Prometheus базы только график соединений */
        Charts = entry.Found ? [connections] : [time, connections];
        Rebuild();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(IsManaged), nameof(IsFile), nameof(IsFound), nameof(FoundNote), nameof(WarnText))]
    public partial WatchEntry Entry { get; private set; }

    public AddViewModel Adding => adding;
    public override string Title => Entry.Title;
    public string Subtitle => $"{Entry.State?.Database?.Version ?? (Entry.Database is { } d ? DatabaseKind.Of(d.Type).Title : Tr("База"))} · {(Entry.Found ? Tr("из Prometheus") : Entry.Target)}";
    /* Только просмотр: запись из rynda.yml или база, найденная в Prometheus */
    public bool IsManaged => Entry.Managed;
    public bool IsFile => Entry.Managed && !Entry.Found;
    public bool IsFound => Entry.Found;
    public string FoundNote => Tr($"Данные берутся у экспортёра {Entry.Target}. Из списка база пропадёт, когда экспортёр уберут из Prometheus.");
    public string WarnText => Tr("не отвечает 2 минуты") + (Entry.Database is { WarnPercent: > 0 and var w } ? Tr($" · занято {w} % соединений") : "")
        + (Entry.Found ? Tr(". Пороги - в правилах Prometheus") : "");

    [ObservableProperty]
    public partial IReadOnlyList<BaseTile> Tiles { get; private set; } = [];

    /* Что не так или чего не видно - словами под плитками */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; private set; }
    public bool HasProblem => Problem is not null;

    public IReadOnlyList<string> PeriodLabels { get; } = [Tr("1 ч"), Tr("24 ч"), Tr("7 д"), Tr("30 д")];

    [ObservableProperty]
    public partial int PeriodIndex { get; set; } = 1;

    partial void OnPeriodIndexChanged(int value) => _ = LoadChartsAsync(CancellationToken.None);

    readonly ChartModel time = new(ChartMetric.Cpu, Tr("Время ответа"), "ChartCpu", Tr("мс"), 0) { Corner = new Avalonia.CornerRadius(30, 30, 30, 12) };
    readonly ChartModel connections = new(ChartMetric.Ram, Tr("Соединения"), "ChartRam", "", 0) { Corner = new Avalonia.CornerRadius(30, 12, 30, 30) };
    public IReadOnlyList<ChartModel> Charts { get; }

    [RelayCommand]
    void Back() => Session.Navigator.Pop();

    [RelayCommand]
    void Edit() => adding.Edit(Entry);

    protected override async Task LoadAsync(CancellationToken ct)
    {
        await adding.LoadAsync(ct);
        if (adding.Watches is { } all)
        {
            /* Базу убрали (здесь или с другого устройства) - страницы больше нет */
            if (all.Items.FirstOrDefault(w => w.Id == Entry.Id) is not { } fresh)
            {
                if (ReferenceEquals(Session.Navigator.Page, this)) Session.Navigator.Pop();
                return;
            }
            Entry = fresh;
            Rebuild();
        }
        await LoadChartsAsync(ct);
    }

    void Rebuild()
    {
        var (s, db) = (Entry.State, Entry.State?.Database);
        var tiles = new List<BaseTile>
        {
            s switch { { Up: true } => new(Tr("Состояние"), Tr("Отвечает")), { Up: false } => new(Tr("Состояние"), Tr("Не отвечает"), IsBad: true),
                _ => new(Tr("Состояние"), Entry.Found ? Tr("Нет данных") : Tr("Ждём проверки")) },
        };
        if (!Entry.Found) tiles.Add(new(Tr("Время ответа"), s is { Up: true, Ms: { } ms } ? Tr($"{ms:0} мс") : "—"));
        if (db?.Connections is { } used)
        {
            var share = db.MaxConnections is > 0 and var max ? 100.0 * used / max : (double?)null;
            var warn = share is { } p && Entry.Database is { WarnPercent: > 0 and var border } && p >= border;
            tiles.Add(new(Tr("Соединения"), used.ToString(System.Globalization.CultureInfo.InvariantCulture), db.MaxConnections is { } m ? Tr($"из {m}") : null, share, IsWarn: warn));
        }
        if (db?.SizeBytes is { } size) tiles.Add(new(Entry.Database?.Type == DatabaseType.Redis ? Tr("Занято памяти") : Tr("Размер"), DatabaseKind.Size(size)));
        if (db?.Replicating == false) tiles.Add(new(Tr("Реплика"), Tr("Стоит"), IsBad: true));
        else if (db?.LagSeconds is { } lag) tiles.Add(new(Tr("Отставание реплики"), lag < 1 ? Tr("нет") : UptimeText.Duration(lag / 60), IsWarn: lag > 300));
        Tiles = tiles;
        Problem = s is null && Entry.Found ? Tr("Prometheus сейчас не ответил, состояние базы неизвестно.") : s is { Up: false, Problem: { } why } ? char.ToUpperInvariant(why[0]) + why[1..] : db?.Replicating == false ? Tr("Реплика не получает изменения от главной базы: данные в ней стареют.") + (db.Note is { } n ? " " + n : "") : db?.Note;
    }

    async Task LoadChartsAsync(CancellationToken ct)
    {
        var range = Periods[Math.Clamp(PeriodIndex, 0, Periods.Length - 1)];
        foreach (var (chart, metric) in Charts.Select(c => (c, ReferenceEquals(c, time) ? "time" : "connections")))
        {
            SeriesResponse? series = null;
            try { series = (await Data.WatchSeriesAsync(Entry.Id, metric, range, ct)).Value; }
            catch (Exception e) when (e is Client.ApiException and not (Client.SignInRequiredException or Client.PasswordChangeRequiredException) or Client.ApiUnavailableException) { }
            if (!ct.IsCancellationRequested && range == Periods[Math.Clamp(PeriodIndex, 0, Periods.Length - 1)]) chart.Set(series, range);
        }
    }
}
