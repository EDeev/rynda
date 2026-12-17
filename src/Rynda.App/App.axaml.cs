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

    /* Сервер сменился, службы собраны заново: телефону пересоздать экран (окно на компьютере меняется здесь же) */
    public static Action? Recreated { get; set; }

    static MainViewModel main = null!;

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
        var session = Compose();

        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                desktop.MainWindow = CreateWindow(session);
                break;
            case IActivityApplicationLifetime activity:
                activity.MainViewFactory = () => new MainView { DataContext = main };
                break;
            case ISingleViewApplicationLifetime single:
                single.MainView = new MainView { DataContext = main };
                break;
            default:
                /* Без этого неизвестный способ запуска (новая платформа, headless) «запустился» бы без окна и молча */
                throw new InvalidOperationException(Tr($"Rynda не умеет запускаться так: {ApplicationLifetime.GetType().Name}"));
        }

        // Приложение на телефоне ушло в фон — опрос стоит (Activated/Deactivated даёт платформа)
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
            {
            activatable.Activated += (_, _) => Services.GetRequiredService<AppSession>().SetActive(true);
            activatable.Deactivated += (_, _) => Services.GetRequiredService<AppSession>().SetActive(false);
        }

        base.OnFrameworkInitializationCompleted();
        // Снимок открывается до первого опроса: к API при этом не обращаемся
        if (StartupSnapshot is { } snapshot) Services.GetRequiredService<SnapshotService>().OpenPath(snapshot);
        session.Start();
    }

    /* Службы и главная модель по настройкам устройства */
    AppSession Compose()
    {
        Services = BuildServices(SettingsStore.ForCurrentUser());
        main = Services.GetRequiredService<MainViewModel>();
        var session = Services.GetRequiredService<AppSession>();
        ApplyTheme(session.Theme);
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSession.Theme)) ApplyTheme(session.Theme);
        };
        session.ServerChanged += (_, _) => Recompose(session, sameSource: false);
        session.LanguageChanged += (_, _) => Recompose(session, sameSource: true);
        return session;
    }

    static MainWindow CreateWindow(AppSession session)
    {
        var window = new MainWindow { DataContext = main };
        // Свёрнутое окно не опрашивает API
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty) session.SetActive(window.WindowState != WindowState.Minimized);
        };
        DesktopWindowReady?.Invoke(window, main, Services.GetRequiredService<ClientOptions>(), Services.GetRequiredService<SettingsStore>());
        return window;
    }

    /* Указали другой сервер. Адрес входит в клиента API, хранилище входа и кеш, поэтому проще и надёжнее собрать всё заново,
       чем менять на ходу: прежние службы замирают, ничего от старого сервера в новое окно не попадёт */
    void Recompose(AppSession old, bool sameSource)
    {
        old.SetActive(false);
        var session = Compose();
        if (sameSource) session.Continue(old);
        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                var was = desktop.MainWindow;
                var window = CreateWindow(session);
                if (was is not null)
                {
                    (window.Width, window.Height) = (was.Width, was.Height);
                    window.WindowStartupLocation = WindowStartupLocation.Manual;
                    window.Position = was.Position;
                    window.WindowState = was.WindowState;
                }
                desktop.MainWindow = window;
                window.Show();   // сначала новое, потом закрыть прежнее: без окон приложение завершилось бы
                was?.Close();
                break;
            case IActivityApplicationLifetime:
                Recreated?.Invoke();
                break;
            case ISingleViewApplicationLifetime single:
                single.MainView = new MainView { DataContext = main };
                break;
        }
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
        Use(settings.Language);   // до экранов: они берут тексты при создании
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
        s.AddSingleton<AddViewModel>();
        s.AddSingleton<ServersViewModel>();
        s.AddSingleton<ServicesViewModel>();
        s.AddSingleton<SitesViewModel>();
        s.AddSingleton<BasesViewModel>();
        s.AddSingleton<AlertsViewModel>();
        s.AddSingleton<HistoryViewModel>();
        s.AddSingleton<SettingsViewModel>();
        s.AddSingleton<CertsViewModel>();
        s.AddSingleton(sp => new LoginViewModel(sp.GetRequiredService<IAccount>(), sp.GetRequiredService<AppSession>(), sp.GetRequiredService<ClientOptions>()));
        s.AddSingleton<IncidentsViewModel>();
        s.AddSingleton<ShellViewModel>();
        s.AddSingleton<MainViewModel>();
        configure?.Invoke(s);   // подмена служб (образцы данных для снимков и тестов): побеждает последняя регистрация
        return s.BuildServiceProvider();
    }
}

/* Что сказать человеку при старте (например, «настройки сброшены»); null — сказать нечего */
public sealed record StartupNotice(string? Text);
