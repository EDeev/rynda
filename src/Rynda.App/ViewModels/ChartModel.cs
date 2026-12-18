using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Rynda.Core;

namespace Rynda.App.ViewModels;

/* Один график экрана «Сервер»: ряд точек, текущее значение, «сред. · макс.», подписи времени и границы оси */
public sealed partial class ChartModel(ChartMetric metric, string title, string accent, string unit, int decimals) : ObservableObject
{
    const int MaxPoints = 72;
    ChartRange shownRange;

    public ChartMetric Metric { get; } = metric;
    public string Title { get; } = title;
    /* Имя кисти темы: ChartCpu, ChartRam, ChartDisk, ChartLoad */
    public string Accent { get; } = accent;
    public string Unit { get; } = unit;
    public int Decimals { get; } = decimals;

    [ObservableProperty]
    public partial IReadOnlyList<ChartPoint> Points { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Empty))]
    public partial bool HasData { get; private set; }

    public bool Empty => !HasData;

    [ObservableProperty]
    public partial double Low { get; private set; }

    [ObservableProperty]
    public partial double High { get; private set; } = 1;

    [ObservableProperty]
    public partial string Current { get; private set; } = "—";

    [ObservableProperty]
    public partial string Stats { get; private set; } = Tr("нет данных");

    [ObservableProperty]
    public partial string YMax { get; private set; } = "";

    [ObservableProperty]
    public partial string YMin { get; private set; } = "";

    /* Пять подписей времени вдоль оси: 0, 25, 50, 75 и 100 % */
    [ObservableProperty]
    public partial IReadOnlyList<string> TimeLabels { get; private set; } = [];

    public bool IsCpu => Metric == ChartMetric.Cpu;
    public bool IsRam => Metric == ChartMetric.Ram;
    public bool IsDisk => Metric == ChartMetric.Disk;
    public bool IsLoad => Metric == ChartMetric.Load;

    /* Сервер молчит: график тускнеет, показаны последние данные */
    [ObservableProperty]
    public partial bool Dim { get; set; }

    /* Нечётная плитка / чётная — форма «выреза» */
    public CornerRadius Corner { get; init; } = new(30);

    public string Format(double v) => ServerText.Number(v, Decimals);

    /* Растёт, когда нужно перерисовать линию и оси (ряд, границы или подписи сменились): график слушает только его */
    [ObservableProperty]
    public partial int Revision { get; private set; }

    public void Set(SeriesResponse? series, ChartRange range)
    {
        var points = series is { Points.Count: > 1 } ? Decimate(series.Points, MaxPoints) : [];
        var dirty = range != shownRange || !Points.SequenceEqual(points);
        shownRange = range;
        if (dirty) Points = points;
        var wasData = HasData;
        HasData = points.Count > 1;
        if (!HasData)
        {
            Current = "—";
            Stats = Tr("нет данных");
            YMax = YMin = "";
            TimeLabels = [];
            if (wasData || dirty) Revision++;
            return;
        }
        // Подписи и ось — по исходному ряду: усреднение для линии теряло пики и подменяло текущее значение средним корзины
        var values = series!.Points.Select(p => p.Value).ToList();
        double min = values.Min(), max = values.Max();
        // Ось: запас по бокам, чтобы линия не липла к краю; проценты — не выше 100, нагрузка — от нуля
        var span = Math.Max(max - min, Metric == ChartMetric.Load ? 0.3 : 4);
        var pad = span * 0.22;
        var low = Math.Max(0, min - pad);
        var high = max + pad;
        if (Unit == "%") high = Math.Min(100, high);
        if (Metric == ChartMetric.Load) low = 0;
        dirty |= low != Low || high != High;
        Low = low;
        High = high;
        Current = ServerText.Number(values[^1], Decimals);
        Stats = Tr($"сред. {ServerText.Number(values.Average(), Decimals)} · макс. {ServerText.Number(max, Decimals)}");
        var axis = Metric == ChartMetric.Load ? 1 : 0;
        YMax = ServerText.Number(high, axis);
        YMin = ServerText.Number(low, axis);
        var longRange = range is ChartRange.Week or ChartRange.Month;
        var labels = new[] { 0, 0.25, 0.5, 0.75, 1 }.Select(q =>
        {
            var at = points[(int)Math.Round(q * (points.Count - 1))].At;
            return longRange ? ServerText.Day(at) : ServerText.Time(at);
        }).ToList();
        // Данных пока на пару минут: одинаковые подписи подряд ("09:22, 09:22") не повторяем
        for (var i = labels.Count - 1; i > 0; i--)
            if (labels[i] == labels[i - 1]) labels[i] = "";
        if (!TimeLabels.SequenceEqual(labels))
        {
            TimeLabels = labels;
            dirty = true;
        }
        if (dirty || !wasData) Revision++;
    }

    /* Усреднение по корзинам: линия остаётся плавной, точек не больше n */
    public static IReadOnlyList<ChartPoint> Decimate(IReadOnlyList<ChartPoint> points, int n)
    {
        if (points.Count <= n) return points;
        var result = new List<ChartPoint>(n);
        var bucket = (double)points.Count / n;
        for (var i = 0; i < n; i++)
        {
            var from = (int)Math.Floor(i * bucket);
            var to = Math.Max(from + 1, (int)Math.Floor((i + 1) * bucket));
            var slice = points.Skip(from).Take(to - from).ToList();
            result.Add(new ChartPoint(slice[slice.Count / 2].At, slice.Average(p => p.Value)));
        }
        return result;
    }
}
