using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using ScottPlot.Avalonia;

namespace Spike;

class App : Application
{
    public static string[] Args = [];
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            var plot = new AvaPlot();
            foreach (var s in CpuData.Load())
            {
                var line = plot.Plot.Add.Scatter(s.Points.Select(p => p.Time.ToOADate()).ToArray(),
                                                 s.Points.Select(p => p.Value).ToArray());
                line.LegendText = s.Server;
                line.MarkerSize = 0;
            }
            plot.Plot.Axes.DateTimeTicksBottom();
            plot.Plot.YLabel("CPU, %");
            plot.Plot.Axes.SetLimitsY(0, double.NaN);
            plot.Plot.ShowLegend(ScottPlot.Edge.Bottom);
            plot.Refresh();
            var w = new Window { Title = "3 · Avalonia 12 + ScottPlot 5", Width = 1000, Height = 560, Content = plot };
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
