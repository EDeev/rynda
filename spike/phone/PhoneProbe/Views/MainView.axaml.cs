using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Avalonia;
using Microsoft.Data.Sqlite;

namespace PhoneProbe.Views;

/* Пробное приложение спайка T03: одно и то же на ноутбуке и на телефоне — три библиотеки графиков на одних данных
   Prometheus, список на 10 000 строк и SQLite. Внизу — сколько миллисекунд ушло на каждую вкладку: на телефоне это
   и есть главный ответ, подходит ли библиотека. */
public partial class MainView : UserControl
{
    record Series(string Server, (DateTime Time, double Value)[] Points);

    readonly Lazy<Series[]> data = new(LoadData);
    readonly Dictionary<string, string> timings = new();

    public MainView()
    {
        InitializeComponent();
        AddTab("LiveCharts", LiveChartsView);
        AddTab("ScottPlot", ScottPlotView);
        AddTab("OxyPlot", OxyPlotView);
        AddTab("Список 10к", ListView);
        AddTab("SQLite", SqliteView);
        AutoTour();
    }

    /* Сам проходит по вкладкам раз в 5 с: снимки с телефона делаются через adb, а искусственные нажатия adb
       Avalonia на этом телефоне выбирает вкладку и тут же отпускает. Живые касания пальцем это не трогает */
    void AutoTour()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (Tabs.SelectedIndex >= Tabs.ItemCount - 1) { timer.Stop(); return; }
            Tabs.SelectedIndex++;
        };
        timer.Start();
    }

    /* Содержимое вкладки строится при первом открытии: так время каждой библиотеки меряется отдельно,
       а не всё вместе на старте */
    void AddTab(string title, Func<Control> build)
    {
        var tab = new TabItem { Header = title };
        tab.PropertyChanged += (_, e) =>
        {
            if (e.Property != TabItem.IsSelectedProperty || !tab.IsSelected || tab.Content != null) return;
            var sw = Stopwatch.StartNew();
            tab.Content = build();
            /* Время до первого кадра, а не до конца конструктора: рисуют библиотеки уже после */
            Dispatcher.UIThread.Post(() => Report(title, sw.ElapsedMilliseconds), DispatcherPriority.Background);
        };
        Tabs.Items.Add(tab);
    }

    void Report(string what, long ms)
    {
        timings[what] = $"{what}: {ms} мс";
        Status.Text = string.Join(" · ", timings.Values);
    }

    static Series[] LoadData()
    {
        using var s = AssetLoader.Open(new Uri("avares://PhoneProbe/Assets/cpu_24h.json"));
        using var doc = JsonDocument.Parse(s);
        return doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray()
            .Select(r => new Series(
                r.GetProperty("metric").GetProperty("server").GetString() ?? "?",
                r.GetProperty("values").EnumerateArray()
                    .Select(v => (DateTimeOffset.FromUnixTimeSeconds((long)v[0].GetDouble()).LocalDateTime,
                                  double.Parse(v[1].GetString()!, CultureInfo.InvariantCulture)))
                    .ToArray()))
            .OrderBy(x => x.Server).ToArray();
    }

    Control LiveChartsView() => new CartesianChart
    {
        Series = data.Value.Select(s => (ISeries)new LineSeries<DateTimePoint>
        {
            Name = s.Server,
            Values = s.Points.Select(p => new DateTimePoint(p.Time, p.Value)).ToArray(),
            GeometrySize = 0, LineSmoothness = 0, Fill = null,
        }).ToArray(),
        XAxes = [new DateTimeAxis(TimeSpan.FromHours(1), t => t.ToString("HH:mm"))],
        YAxes = [new Axis { MinLimit = 0 }],
        LegendPosition = LiveChartsCore.Measure.LegendPosition.Bottom,
        ZoomMode = LiveChartsCore.Measure.ZoomAndPanMode.X,
    };

    Control ScottPlotView()
    {
        var plot = new ScottPlot.Avalonia.AvaPlot();
        foreach (var s in data.Value)
        {
            var line = plot.Plot.Add.Scatter(s.Points.Select(p => p.Time.ToOADate()).ToArray(),
                                             s.Points.Select(p => p.Value).ToArray());
            line.LegendText = s.Server;
            line.MarkerSize = 0;
        }
        plot.Plot.Axes.DateTimeTicksBottom();
        plot.Plot.ShowLegend(ScottPlot.Edge.Bottom);
        plot.Refresh();
        return plot;
    }

    Control OxyPlotView()
    {
        var model = new OxyPlot.PlotModel();
        model.Axes.Add(new OxyPlot.Axes.DateTimeAxis { Position = OxyPlot.Axes.AxisPosition.Bottom, StringFormat = "HH:mm" });
        model.Axes.Add(new OxyPlot.Axes.LinearAxis { Position = OxyPlot.Axes.AxisPosition.Left, Minimum = 0 });
        model.Legends.Add(new OxyPlot.Legends.Legend { LegendPosition = OxyPlot.Legends.LegendPosition.BottomCenter,
            LegendPlacement = OxyPlot.Legends.LegendPlacement.Outside, LegendOrientation = OxyPlot.Legends.LegendOrientation.Horizontal });
        foreach (var s in data.Value)
        {
            var line = new OxyPlot.Series.LineSeries { Title = s.Server };
            foreach (var p in s.Points) line.Points.Add(new OxyPlot.DataPoint(OxyPlot.Axes.DateTimeAxis.ToDouble(p.Time), p.Value));
            model.Series.Add(line);
        }
        return new OxyPlot.Avalonia.PlotView { Model = model };
    }

    /* 10 000 строк — с запасом на историю инцидентов за годы; ListBox в Avalonia виртуализирует сам */
    static Control ListView() => new ListBox
    {
        ItemsSource = Enumerable.Range(1, 10_000)
            .Select(i => $"{i:00000} · {(i % 5) switch { 0 => "spb", 1 => "ams", 2 => "prg", 3 => "dorm", _ => "msk" }} · " +
                         $"{(i % 3 == 0 ? "Проблема" : "В норме")} · {DateTime.Now.AddMinutes(-i):dd.MM HH:mm}")
            .ToArray(),
    };

    /* Кеш приложения: запись и чтение 10 000 строк в одной транзакции — как сохранение снимка данных */
    static Control SqliteView()
    {
        var output = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new(12) };
        var run = new Button { Content = "Записать и прочитать 10 000 строк", Margin = new(12) };
        run.Click += (_, _) =>
        {
            try
            {
                var dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "probe.db");
                var sw = Stopwatch.StartNew();
                using var db = new SqliteConnection($"Data Source={path}");
                db.Open();
                using (var tx = db.BeginTransaction())
                {
                    var c = db.CreateCommand();
                    c.CommandText = "DROP TABLE IF EXISTS m; CREATE TABLE m (t INTEGER, server TEXT, v REAL);";
                    c.ExecuteNonQuery();
                    c.CommandText = "INSERT INTO m VALUES ($t, $s, $v)";
                    var pt = c.Parameters.Add("$t", SqliteType.Integer);
                    var ps = c.Parameters.Add("$s", SqliteType.Text);
                    var pv = c.Parameters.Add("$v", SqliteType.Real);
                    for (var i = 0; i < 10_000; i++) { pt.Value = i; ps.Value = "srv" + i % 5; pv.Value = i * 0.5; c.ExecuteNonQuery(); }
                    tx.Commit();
                }
                var write = sw.ElapsedMilliseconds;
                var q = db.CreateCommand();
                q.CommandText = "SELECT count(*), avg(v), sqlite_version() FROM m";
                using var r = q.ExecuteReader();
                r.Read();
                output.Text = $"запись 10 000 строк: {write} мс; чтение: {sw.ElapsedMilliseconds - write} мс\n" +
                              $"строк {r.GetInt64(0)}, среднее {r.GetDouble(1):F1}, SQLite {r.GetString(2)}\nфайл: {path}";
            }
            catch (Exception e)
            {
                output.Text = "SQLite не работает: " + e;
            }
        };
        return new StackPanel { Children = { run, output }, HorizontalAlignment = HorizontalAlignment.Stretch };
    }
}
