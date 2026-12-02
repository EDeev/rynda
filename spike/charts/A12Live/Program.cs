using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Avalonia;

namespace Spike;

class App : Application
{
    public static string[] Args = [];
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            var data = CpuData.Load();
            var chart = new CartesianChart
            {
                Series = data.Select(s => (ISeries)new LineSeries<DateTimePoint>
                {
                    Name = s.Server,
                    Values = s.Points.Select(p => new DateTimePoint(p.Time, p.Value)).ToArray(),
                    GeometrySize = 0,
                    LineSmoothness = 0,
                    Fill = null,
                }).ToArray(),
                XAxes = [new DateTimeAxis(TimeSpan.FromHours(1), t => t.ToString("HH:mm"))],
                YAxes = [new Axis { Name = "CPU, %", MinLimit = 0 }],
                LegendPosition = LiveChartsCore.Measure.LegendPosition.Bottom,
                ZoomMode = LiveChartsCore.Measure.ZoomAndPanMode.X,
            };
            var w = new Window { Title = "2 · Avalonia 12 + LiveCharts2 2.1-dev", Width = 1000, Height = 560, Content = chart };
            Shot.Attach(w, Args);
            d.MainWindow = w;
        }
        base.OnFrameworkInitializationCompleted();
    }
}

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        App.Args = args;
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);
    }
}
