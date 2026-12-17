using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Чип переключателя серверов: код, точка состояния у проблемных, подсветка выбранного */
public sealed partial class ServerChip(ServerCardModel card) : ObservableObject
{
    public ServerCardModel Card { get; } = card;
    public string Code => Card.Code;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/* Плитка показателя на экране сервера. Число и полоска рядом; проблемный показатель — розовый (Bad) или жёлтый (Warn) оттенок */
public sealed partial class MetricTile(string key, string label, string icon, string memoryKey) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Icon { get; } = icon;
    public string MemoryKey { get; } = memoryKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMuted))]
    public partial double? Value { get; set; }

    /* Нет значения («—»): плитка приглушена */
    public bool IsMuted => Text is null ? Value is null : Text == "—";

    /* Знаков после запятой и приписка («%», «°C») */
    public int Decimals { get; init; }
    public string Suffix { get; init; } = "";

    /* Вместо числа — слово («6 д»); Text пуст — показывается число */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsText), nameof(IsMuted))]
    public partial string? Text { get; set; }

    public bool IsText => Text is not null;

    [ObservableProperty]
    public partial bool HasBar { get; set; }

    [ObservableProperty]
    public partial Level BarLevel { get; set; }

    public string BarAccent { get; init; } = "ChartRam";

    [ObservableProperty]
    public partial string? Note { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBad), nameof(IsWarn))]
    public partial Level Tone { get; set; }

    public bool IsBad => Tone == Level.Bad;
    public bool IsWarn => Tone == Level.Warn;

    /* Нечётная последняя плитка — на всю ширину (так её кладёт TwoColumnPanel) */
    [ObservableProperty]
    public partial bool Wide { get; set; }

    /* Две первые плитки с «вырезом» в одном из углов, остальные ровные */
    public CornerRadius Corner { get; set; } = new(26);
}

/* Экран «Сервер»: переключатель серверов, крупная плитка CPU, плитки показателей и четыре графика за выбранный период.
   Открывается из «Серверов» (Push); карточки серверов — те же модели, что у списка, поэтому числа продолжаются. */
public sealed partial class ServerViewModel : ScreenViewModel, IExpandingPage
{
    static readonly ChartRange[] Periods = [ChartRange.Hour, ChartRange.Day, ChartRange.Week, ChartRange.Month];
    public static IReadOnlyList<string> PeriodNames => [Tr("1 ч"), Tr("24 ч"), Tr("7 д"), Tr("30 д")];

    readonly ServersViewModel owner;
    CancellationTokenSource? chartsLoading;

    /* Смена источника: и отдельная загрузка графиков прежнего источника отменяется */
    protected override void OnSourceChanged()
    {
        chartsLoading?.Cancel();
        base.OnSourceChanged();
    }

    public ServerViewModel(AppSession session, IRyndaData data, ServersViewModel? owner, string id) : base(session, data)
    {
        this.owner = owner ?? new ServersViewModel(session, data);
        ServerId = id;
        PeriodIndex = 1;
        Charts =
        [
            new ChartModel(ChartMetric.Cpu, Tr("Процессор"), "ChartCpu", "%", 1) { Corner = new CornerRadius(30, 30, 30, 12) },
            new ChartModel(ChartMetric.Ram, Tr("Память"), "ChartRam", "%", 1) { Corner = new CornerRadius(30, 12, 30, 30) },
            new ChartModel(ChartMetric.Disk, Tr("Диск"), "ChartDisk", "%", 1) { Corner = new CornerRadius(30, 30, 30, 12) },
            new ChartModel(ChartMetric.Load, Tr("Нагрузка"), "ChartLoad", "", 2) { Corner = new CornerRadius(30, 12, 30, 30) },
        ];
        if (this.owner.Adding is { } adding)
            adding.ServerRemoved += code => { if (code == ServerId && ReferenceEquals(Session.Navigator.Page, this)) Session.Navigator.Pop(); };
        Rebuild();
    }

    /* Название и адрес сервера: правка, скрытие */
    public AddViewModel? Adding => owner.Adding;

    [RelayCommand]
    void Edit() => Adding?.EditServer(ServerId, Title);

    public override string Title => Server?.Title ?? ServerId;

    /* Где была карточка, из которой открыт экран (координаты окна); null — анимации «разворота» нет */
    public Rect? Origin { get; set; }
    public double OriginRadius { get; set; }

    /* Где сейчас карточка этого сервера в списке — чтобы экран вернулся в неё */
    public (Rect Bounds, double Radius)? CurrentOrigin() => owner.CardLocator?.Invoke(ServerId);

    public string ServerId { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial ServerCardModel? Server { get; private set; }

    public ObservableCollection<ServerChip> Chips { get; } = [];
    public ObservableCollection<MetricTile> Tiles { get; } = [];
    public IReadOnlyList<ChartModel> Charts { get; }

    // ----- крупная плитка CPU -----
    [ObservableProperty]
    public partial string HeroLine { get; private set; } = "";

    [ObservableProperty]
    public partial string HeroState { get; private set; } = "";

    /* "" · warn · down — оттенок плитки */
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeroWarn), nameof(HeroDown))]
    public partial string HeroTone { get; private set; } = "";

    public bool HeroWarn => HeroTone == "warn";
    public bool HeroDown => HeroTone == "down";

    /* Подсказка под графиками, когда сервер молчит */
    public string? DeadNote => Server is { Online: false } ? Tr("Графики показывают последние данные до потери связи.") : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Range))]
    public partial int PeriodIndex { get; set; }

    public ChartRange Range => Periods[Math.Clamp(PeriodIndex, 0, Periods.Length - 1)];

    partial void OnPeriodIndexChanged(int value) => _ = LoadChartsAsync();

    // ----- команды -----
    [RelayCommand]
    void Back() => Session.Navigator.Pop();

    [RelayCommand]
    public async Task SelectAsync(string id)
    {
        if (id == ServerId) return;
        ServerId = id;
        Rebuild();
        await ReloadAsync();
    }

    // ----- загрузка -----
    protected override async Task LoadAsync(CancellationToken ct)
    {
        var servers = await Data.ServersAsync(ct);
        AlertsResponse? alerts = null;
        try { alerts = (await Data.AlertsAsync(ct)).Value; }
        catch (Exception e) when (e is ApiException or ApiUnavailableException) { }
        owner.Apply(servers, alerts);
        Rebuild();
        await LoadChartsAsync();
    }

    /* Собрать экран из карточек владельца: чипы, плитки, крупная плитка */
    public void Rebuild()
    {
        var cards = owner.Cards;
        if (Chips.Count != cards.Count || Chips.Where((c, i) => c.Card != cards[i]).Any())
        {
            Chips.Clear();
            foreach (var c in cards) Chips.Add(new ServerChip(c));
        }
        foreach (var chip in Chips) chip.IsSelected = chip.Card.Id == ServerId;
        Server = cards.FirstOrDefault(c => c.Id == ServerId);
        OnPropertyChanged(nameof(DeadNote));
        foreach (var chart in Charts) chart.Dim = Server is { Online: false };
        if (Server is not { } s) return;

        HeroLine = s.Online ? Tr("Работает ") + s.UptimeText : Tr("Нет связи");
        HeroState = !s.Online ? s.OfflineText : s.Problem ?? Tr("Всё в порядке");
        HeroTone = !s.Online ? "down" : s.Problem is not null ? "warn" : "";
        UpdateTiles(s);
    }

    void UpdateTiles(ServerCardModel s)
    {
        // Подкачка есть всегда: у сервера без неё — «—» и пустая полоска, плитки одинаковы у всех серверов
        var keys = new List<string> { "ram", "disk", "swap", "load", "uptime" };
        if (s.HasTemp) keys.Add("temp");
        if (!Tiles.Select(t => t.Key).SequenceEqual(keys))
        {
            Tiles.Clear();
            foreach (var k in keys) Tiles.Add(NewTile(k, s));
            for (var i = 0; i < Tiles.Count; i++)
            {
                Tiles[i].Wide = Tiles.Count % 2 == 1 && i == Tiles.Count - 1;
                Tiles[i].Corner = i == 0 ? new CornerRadius(26, 26, 26, 10) : i == 1 ? new CornerRadius(26, 26, 10, 26) : new CornerRadius(26);
            }
        }
        foreach (var t in Tiles)
        {
            switch (t.Key)
            {
                case "ram": Fill(t, s.Ram, s.RamLevel, s.RamLevel == Level.Bad ? Level.Bad : Level.None); break;
                case "disk":
                    Fill(t, s.Disk, s.DiskLevel, s.Disk >= Thresholds.Disk ? Level.Bad : s.Disk >= 78 ? Level.Warn : Level.None);
                    break;
                case "swap":
                    Fill(t, s.Swap, s.SwapLevel, s.SwapLevel == Level.Bad ? Level.Bad : Level.None);
                    t.HasBar = true;
                    t.Note = s.Online ? null : Tr("нет данных");
                    break;
                case "load": t.Value = s.Load1; t.Note = LoadNote(s.Cores); break;
                case "temp": t.Value = s.Temp; t.Tone = Levels.Temp(s.Temp) == Level.Bad ? Level.Bad : Level.None; break;
                case "uptime": t.Text = s.Online ? s.UptimeText : "—"; t.Note = s.Online ? Tr("без перезагрузки") : Tr("нет данных"); break;
            }
        }
    }

    /* «за 1 минуту · 2 ядра»: нагрузку сравнивают с числом ядер */
    static string LoadNote(int? cores) =>
        cores is int n ? Tr($"за 1\u00A0минуту · {n}\u00A0{ServerText.Plural(n, "ядро", "ядра", "ядер")}") : Tr("за 1\u00A0минуту");

    static void Fill(MetricTile t, double? value, Level barLevel, Level tone)
    {
        t.Value = value;
        t.HasBar = value is not null;
        t.BarLevel = barLevel;
        t.Tone = tone;
    }

    static MetricTile NewTile(string key, ServerCardModel s) => key switch
    {
        "ram" => new MetricTile(key, Tr("Память"), "Memory", s.Key("ram")) { Suffix = " %", BarAccent = "ChartRam" },
        "disk" => new MetricTile(key, Tr("Диск"), "Disk", s.Key("disk")) { Suffix = " %", BarAccent = "ChartDisk" },
        "swap" => new MetricTile(key, Tr("Подкачка"), "Swap", s.Key("swap")) { Suffix = " %", BarAccent = "ChartLoad" },
        "load" => new MetricTile(key, Tr("Нагрузка"), "Bolt", s.Key("load1")) { Decimals = 2, Note = Tr("за 1 минуту") },
        "temp" => new MetricTile(key, Tr("Температура"), "Thermometer", s.Key("temp")) { Suffix = " °C", Note = Tr("процессор") },
        _ => new MetricTile(key, Tr("Работает"), "Clock", s.Key("uptime")),
    };

    /* Ряды графиков за выбранный период; нет ответа по одному — он остаётся без данных, остальные рисуются */
    async Task LoadChartsAsync()
    {
        chartsLoading?.Cancel();
        var attempt = chartsLoading = new CancellationTokenSource();
        var range = Range;
        var id = ServerId;
        try
        {
            var replies = await Task.WhenAll(Charts.Select(c => Series(id, c.Metric, range, attempt.Token)));
            if (attempt.IsCancellationRequested || id != ServerId) return;
            for (var i = 0; i < Charts.Count; i++) Charts[i].Set(replies[i], range);
        }
        catch (OperationCanceledException) { }
    }

    async Task<SeriesResponse?> Series(string id, ChartMetric metric, ChartRange range, CancellationToken ct)
    {
        try { return (await Data.SeriesAsync(id, metric, range, ct)).Value; }
        catch (Exception e) when (e is ApiException or ApiUnavailableException) { return null; }
    }
}
