using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.App.Views;
using Rynda.Client;

namespace Rynda.App;

public partial class App : Application
{
    /* Контейнер зависимостей — один на приложение и общий для ноутбука и телефона: службы (клиент API, кеш,
       уведомления) регистрируются здесь, а платформенные части (трей, FCM) добавят свои в Desktop и Android */
    public static IServiceProvider Services { get; set; } = null!;
    public static Action<Window, MainViewModel, ClientOptions, SettingsStore>? DesktopWindowReady { get; set; }

    /* Снимок .rynda, который попросили открыть при запуске (аргумент командной строки на компьютере) */
    public static string? StartupSnapshot { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if DEBUG
        /* Инструменты разработчика Avalonia — только на ноутбуке: на телефоне им не к чему подключиться, и через
           минуту отладочное приложение падало с DevToolsUnreachableException (11.11.2026, Huawei P30 Pro) */
        if (!OperatingSystem.IsAndroid())
            this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        /* Предпросмотр разметки в редакторе запускает App без способа запуска (ApplicationLifetime = null): там
           не нужны ни окно, ни настоящие настройки владельца — и защита ниже не должна ломать предпросмотр */
        /* Без способа запуска (ApplicationLifetime = null) окна нет ни в предпросмотре, ни в инструменте снимков
           экрана (tools/Rynda.Snap, headless): там службы и окно собирает сам инструмент */
        if (Design.IsDesignMode || ApplicationLifetime is null)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }
        Services = BuildServices(SettingsStore.ForCurrentUser());
        var main = Services.GetRequiredService<MainViewModel>();
        var session = Services.GetRequiredService<AppSession>();
        ApplyTheme(session.Theme);
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSession.Theme)) ApplyTheme(session.Theme);
        };

        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                desktop.MainWindow = new MainWindow { DataContext = main };
                // Свёрнутое окно не опрашивает API
                desktop.MainWindow.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Window.WindowStateProperty)
                        session.SetActive(desktop.MainWindow.WindowState != WindowState.Minimized);
                };
                DesktopWindowReady?.Invoke(desktop.MainWindow, main, Services.GetRequiredService<ClientOptions>(),
                    Services.GetRequiredService<SettingsStore>());
                break;
            case IActivityApplicationLifetime activity:
                activity.MainViewFactory = () => new MainView { DataContext = main };
                break;
            case ISingleViewApplicationLifetime single:
                single.MainView = new MainView { DataContext = main };
                break;
            default:
                /* Без этого неизвестный способ запуска (новая платформа, headless) «запустился» бы без окна и молча */
                throw new InvalidOperationException($"Rynda не умеет запускаться так: {ApplicationLifetime.GetType().Name}");
        }

        // Приложение на телефоне ушло в фон — опрос стоит (Activated/Deactivated даёт платформа)
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
            activatable.Activated += (_, _) => session.SetActive(true);
            activatable.Deactivated += (_, _) => session.SetActive(false);
        }

        base.OnFrameworkInitializationCompleted();
        // Снимок открывается до первого опроса: к API при этом не обращаемся
        if (StartupSnapshot is { } snapshot) Services.GetRequiredService<SnapshotService>().OpenPath(snapshot);
        session.Start();
    }

    /* Тема из кода: как в системе, светлая или тёмная (RequestedThemeVariant) */
    public static void ApplyTheme(ThemeMode mode)
    {
        if (Current is { } app)
            app.RequestedThemeVariant = mode switch { ThemeMode.Light => ThemeVariant.Light, ThemeMode.Dark => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }

    /* Отдельно и публично — чтобы тесты проверяли, что все зависимости собираются, без запуска окна */
    public static ServiceProvider BuildServices(SettingsStore store, Action<IServiceCollection>? configure = null)
    {
        var (settings, problem) = store.Load();
        var s = new ServiceCollection();
        s.AddLogging(b => b.AddDebug().SetMinimumLevel(LogLevel.Information));
        s.AddSingleton(store);
        s.AddSingleton(settings.ToClientOptions());
        s.AddSingleton(new StartupNotice(problem));
        s.AddSingleton(sp => ApiClient.CreateHttp(sp.GetRequiredService<ClientOptions>()));

        // Токен: на ноутбуке — файл, на телефоне платформа подменит (TokenHolder.Use)
        var directory = Path.GetDirectoryName(store.FilePath)!;
        s.AddSingleton(sp =>
        {
            var holder = new TokenHolder();
            if (!OperatingSystem.IsAndroid()) holder.Use(new DesktopTokenStore(directory, sp.GetRequiredService<ClientOptions>().ApiBase));
            return holder;
        });
        s.AddSingleton(sp => new ApiClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<TokenHolder>()));
        s.AddSingleton(sp => new ApiRyndaData(sp.GetRequiredService<ApiClient>(),
            new ResponseCache(ResponseCache.PathFor(directory, sp.GetRequiredService<ClientOptions>().ApiBase, "app-cache"))));
        // Экраны читают через переключатель: API или, в демо-режиме, встроенный снимок данных
        s.AddSingleton(sp => new SwitchableRyndaData(sp.GetRequiredService<ApiRyndaData>(), () => FixtureRyndaData.Demo()));
        s.AddSingleton<IRyndaData>(sp => sp.GetRequiredService<SwitchableRyndaData>());
        s.AddSingleton<IAccount>(sp => new ApiAccount(sp.GetRequiredService<ApiClient>(), sp.GetRequiredService<TokenHolder>(),
            sp.GetRequiredService<SettingsStore>(), sp.GetRequiredService<ApiRyndaData>()));
        s.AddSingleton<AppSession>();
        s.AddSingleton<SnapshotService>();

        // Экраны разделов: каждая модель — отдельный файл ViewModels/<Раздел>ViewModel.cs
        s.AddSingleton<ServersViewModel>();
        s.AddSingleton<ServicesViewModel>();
        s.AddSingleton<SitesViewModel>();
        s.AddSingleton<AlertsViewModel>();
        s.AddSingleton<HistoryViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<CertsViewModel>();
        s.AddSingleton<LoginViewModel>();
        s.AddSingleton<IncidentsViewModel>();
        s.AddSingleton<ShellViewModel>();
        s.AddSingleton<MainViewModel>();
        configure?.Invoke(s);   // подмена служб (образцы данных для снимков и тестов): побеждает последняя регистрация
        return s.BuildServiceProvider();
    }
}

/* Что сказать человеку при старте (например, «настройки сброшены»); null — сказать нечего */
public sealed record StartupNotice(string? Text);
