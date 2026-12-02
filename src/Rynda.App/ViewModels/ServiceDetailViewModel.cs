using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.App.Controls;
using Rynda.App.Services;

namespace Rynda.App.ViewModels;

/* Плитка карточки сервиса. Bad / Warn — подкраска значения (сертификат подходит к концу) */
public sealed record DetailTile(string Label, string Value, string Icon, string Hint, bool Bad = false, bool Warn = false)
{
    /* Длинное значение («2 д 20 ч») набирается мельче, чтобы не рваться */
    public double ValueSize => Value.Length > 9 ? 16 : 20;
}

/* Строка списка интервалов: когда, сколько, какое правило */
public sealed record IntervalRow(string Title, string When, string Rules, string Duration, string Unit, bool IsDegraded, bool IsOpen);

/* Карточка сервиса или сайта: диаграмма за 30 дней, плитки, список интервалов простоя и ухудшения.
   Лист поверх экрана «Сервисы и сайты» (ServicesViewModel.Detail); данные перечитывает вместе с экраном */
public sealed partial class ServiceDetailViewModel : ScreenViewModel
{
    const int FirstShown = 8;
    readonly string key;
    UptimeSnapshot snapshot;

    public ServiceDetailViewModel(AppSession session, IRyndaData data, string key, UptimeSnapshot snapshot) : base(session, data)
    {
        this.key = key;
        this.snapshot = snapshot;
        Build();
    }

    public override string Title => Name;

    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    public partial string? ServerCode { get; private set; }

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    [ObservableProperty]
    public partial bool StatusBad { get; private set; }

    [ObservableProperty]
    public partial bool StatusWarn { get; private set; }

    [ObservableProperty]
    public partial bool StatusOk { get; private set; }

    /* Вторая метка: адрес сайта или пояснение к «Прочему» */
    [ObservableProperty]
    public partial string? Tag { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<DetailTile> Tiles { get; private set; } = [];

    public bool HasSixTiles => Tiles.Count > 4;

    [ObservableProperty]
    public partial IReadOnlyList<DayState> Days { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string> DayLabels { get; private set; } = [];

    [ObservableProperty]
    public partial string AxisStart { get; private set; } = "";

    [ObservableProperty]
    public partial string AxisMiddle { get; private set; } = "";

    [ObservableProperty]
    public partial string IntervalsCount { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<IntervalRow> Intervals { get; private set; } = [];

    [ObservableProperty]
    public partial bool HasIntervals { get; private set; }

    [ObservableProperty]
    public partial bool CanShowAll { get; private set; }

    [ObservableProperty]
    public partial string ShowAllText { get; private set; } = "";

    [ObservableProperty]
    public partial bool ShowAll { get; private set; }

    /* Закрыть лист (крестик в карточке) */
    public Action? OnClose { get; set; }
    public void Close() => OnClose?.Invoke();

    /* Данные перечитаны на экране «Сервисы»: перестроить карточку */
    public void Refresh(UptimeSnapshot fresh)
    {
        snapshot = fresh;
        Build();
    }

    public void ExpandAll()
    {
        ShowAll = true;
        Build();
    }

    protected override async Task LoadAsync(CancellationToken ct)
    {
        snapshot = await UptimeSnapshot.LoadAsync(Data, ct);
        Build();
    }

    string Describe(string rule) => UptimeText.Describe(rule, snapshot.RuleDescriptions);

    void Build()
    {
        if (snapshot.Report.Find(key) is not { } it) return;
        Name = it.Name;
        ServerCode = it.Server is { } s && it.Kind == UptimeKind.Service ? s.ToUpperInvariant() : null;
        (StatusText, StatusBad, StatusWarn, StatusOk) =
            it.NowDown ? ("Не отвечает", true, false, false)
            : it.Stale || it.NowNoData ? ("Нет данных проверки", false, false, false)
            : it.NowDegraded ? ("Отвечает медленно", false, true, false)
            : ("В норме", false, false, true);
        Tag = it.Kind == UptimeKind.Site ? it.Key : it.Sub.Length > 0 ? it.Sub : null;

        var tiles = new List<DetailTile>
        {
            new("Доступность", UptimeText.Percent(it.Availability), "Check",
                snapshot.Report.Incomplete ? "за 30 дней, история неполная" : "за 30 дней"),
            new("Простой", it.DownMinutes > 0 ? UptimeText.Duration(it.DownMinutes) : "нет", "Clock", "суммарный простой за 30 дней"),
            new("Восстановление", it.MeanRecoveryMinutes is { } m ? UptimeText.Duration(m) : "—", "Refresh",
                "среднее время восстановления (без периодов с пропусками истории)"),
            new("Последний сбой", it.LastFailure is { } l ? UptimeText.DayShort(l) : "не было", "Warning", "дата последнего сбоя"),
        };
        if (it.Kind == UptimeKind.Site)
        {
            if (it.ResponseMs is { } ms) tiles.Add(new("Время ответа", $"{Math.Round(ms)} мс", "Bolt", "среднее время ответа сайта"));
            if (it.CertDaysLeft is { } d)
                tiles.Add(new("Сертификат", $"{Math.Round(d)} д", "Lock", "до окончания сертификата", Bad: d < 14, Warn: d is >= 14 and < 30));
        }
        Tiles = tiles;
        OnPropertyChanged(nameof(HasSixTiles));

        Days = it.Days.Select(x => x.State).ToList();
        DayLabels = it.Days.Select(ServicesViewModel.DayLabel).ToList();
        AxisStart = UptimeText.DayShort(it.Days[0].Start);
        AxisMiddle = UptimeText.DayShort(it.Days[it.Days.Count / 2].Start);

        var n = it.Intervals.Count;
        IntervalsCount = n == 0 ? "пока пусто" : $"{n} {UptimeText.Plural(n, "запись", "записи", "записей")}";
        HasIntervals = n > 0;
        Intervals = (ShowAll ? it.Intervals : it.Intervals.Take(FirstShown)).Select(Row).ToList();
        CanShowAll = n > FirstShown && !ShowAll;
        ShowAllText = $"Показать все {n}";
    }

    IntervalRow Row(UptimeInterval x)
    {
        // Первым называем критичное правило
        var rules = x.Rules.OrderByDescending(r => snapshot.RuleSeverities.GetValueOrDefault(r) == "critical").ToList();
        var title = Describe(rules[0]);
        var when = UptimeText.Range(x.Start, x.End, x.Open) + (x.Open ? " · идёт сейчас" : "");
        return new IntervalRow(x.IsDown ? title : "Ухудшение: " + title, when, string.Join(", ", rules),
            (x.Approx ? "≈\u00A0" : "") + UptimeText.Duration(x.Minutes), x.IsDown ? "простой" : "медленно", !x.IsDown, x.Open);
    }
}
