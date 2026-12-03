using System;
using System.Linq;
using Avalonia;

namespace Rynda.App.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        App.DesktopWindowReady = DesktopAlerts.Attach;
        // Rynda.Desktop <файл.rynda> — открыть снимок состояния
        App.StartupSnapshot = args.FirstOrDefault(a => a.EndsWith(".rynda", StringComparison.OrdinalIgnoreCase));
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
