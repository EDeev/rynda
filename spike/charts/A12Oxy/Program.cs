using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace Spike;

class App : Application
{
    public static string[] Args = [];
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        /* Без своей темы OxyPlot.Avalonia не знает, как рисовать PlotView, — окно выходит пустым */
        var uri = new Uri("avares://OxyPlot.Avalonia/Themes/Default.axaml");
        Styles.Add(new StyleInclude(uri) { Source = uri });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            var model = new PlotModel();
            model.Axes.Add(new DateTimeAxis { Position = AxisPosition.Bottom, StringFormat = "HH:mm" });
            model.Axes.Add(new LinearAxis { Position = AxisPosition.Left, Title = "CPU, %", Minimum = 0 });
            model.Legends.Add(new Legend { LegendPosition = LegendPosition.BottomCenter, LegendPlacement = LegendPlacement.Outside, LegendOrientation = LegendOrientation.Horizontal });
            foreach (var s in CpuData.Load())
            {
                var line = new LineSeries { Title = s.Server };
                foreach (var p in s.Points) line.Points.Add(new DataPoint(DateTimeAxis.ToDouble(p.Time), p.Value));
                model.Series.Add(line);
            }
            var view = new OxyPlot.Avalonia.PlotView { Model = model };
            var w = new Window { Title = "4 · Avalonia 12 + OxyPlot 2.2", Width = 1000, Height = 560, Content = view };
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
