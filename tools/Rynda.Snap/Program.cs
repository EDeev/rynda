using Avalonia;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App;
using Rynda.App.Controls;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.App.Views;
using Rynda.Client;
using Rynda.Core;

/* Снимки экрана оболочки Rynda без дисплея: для каждого раздела × тему × устройство × состояние данных рисует PNG.
     dotnet run --project tools/Rynda.Snap -- --out <папка> [--screen servers] [--theme light] [--device phone] [--state bad]
                                               [--data docs/design/karman/data] [--svc <ключ сервиса>] [--menu] [--q <запрос>] [--scroll <px>]
                                               [--height 1400] [--width 1040] [--sid dorm] [--motion 200] [--tab now|hist|rules|sil] [--sheet] [--scale 100] [--suffix <текст>] [--lang en]
   --svc открывает карточку сервиса (для services), --menu — выбор сервера листом (services, телефон), --q — запрос поиска (sites), --scroll — прокрутить страницу вниз
   --tab — вкладка «Алертов», --sheet — открытый лист (заглушка у alerts, карточка инцидента у history), --scale — масштаб интерфейса, --suffix — добавить к имени файла
   Разделы: servers server (с --sid <код>) services sites alerts history settings certs, а также login (экран входа, с --tab new - пароль нового сервера) и help (справка F1).
   Темы: light dark. Устройства: phone (390×800), desktop (1040×700).
   Состояния: ok bad offline (как в макете). Без параметров — все сочетания. Данные — файлы-образцы (FixtureRyndaData). */
static class Program
{
    static readonly string[] Screens = ["servers", "server", "services", "sites", "bases", "base", "alerts", "history", "settings", "certs", "login", "help"];
    static readonly string[] Themes = ["light", "dark"];
    static readonly string[] Devices = ["phone", "desktop"];
    static readonly string[] States = ["ok", "bad", "offline"];

    static string Option(string[] args, string name) =>
        args.SkipWhile(a => a != "--" + name).Skip(1).FirstOrDefault() ?? "";

    static string[] Pick(string[] args, string name, string[] all)
    {
        var value = Option(args, name);
        if (value.Length == 0) return all;
        if (!all.Contains(value)) throw new ArgumentException($"--{name}: «{value}», допустимо: {string.Join(", ", all)}");
        return [value];
    }

    static int Main(string[] args)
    {
        LocalClock.Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");   // снимки одинаковы на любой машине
        var output = Option(args, "out");
        if (output.Length == 0)
        {
            Console.Error.WriteLine("Нужен параметр --out <папка>. Остальные: --screen --theme --device --state --data");
            return 2;
        }
        var data = Option(args, "data");
        if (data.Length == 0) data = FindData();
        if (!Directory.Exists(data))
        {
            Console.Error.WriteLine($"Нет папки с образцами данных: {data}");
            return 2;
        }
        Directory.CreateDirectory(output);

        string[] screens, themes, devices, states;
        try
        {
            screens = Pick(args, "screen", Screens);
            themes = Pick(args, "theme", Themes);
            devices = Pick(args, "device", Devices);
            states = Pick(args, "state", States);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }

        var extra = new Extra(Option(args, "tab"), args.Contains("--sheet"), int.TryParse(Option(args, "scale"), out var scale) ? scale : 100);
        var suffix = Option(args, "suffix");
        suffix = suffix.Length > 0 ? "-" + suffix : "";

        // Одним заходом: сеанс создаёт приложение заново на каждый вызов Dispatch
        using var session = HeadlessUnitTestSession.StartNew(typeof(SnapApp));
        var count = 0;
        session.Dispatch(() =>
        {
            foreach (var screen in screens)
            foreach (var theme in themes)
            foreach (var device in devices)
            foreach (var state in states)
            {
                if (screen is "login" or "help" && state != states[0]) continue;   // эти экраны от состояния данных не зависят
                var file = Path.Combine(output, $"{screen}{(screen == "server" ? "-" + Option(args, "sid") : "")}{suffix}-{device}-{theme}-{state}.png");
                Render(data, screen, theme, device, state, file, args, extra);
                Console.WriteLine(file);
                count++;
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"Готово: {count} снимков в {output}");
        return 0;
    }

    /* Папка образцов — от текущей или от папки программы вверх до docs/design/karman/data */
    static string FindData()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
                if (Directory.Exists(candidate)) return candidate;
            }
        return "docs/design/karman/data";
    }

    /* Дополнительные режимы снимка: вкладка «Алертов», открытый лист, масштаб интерфейса */
    sealed record Extra(string Tab, bool Sheet, int Scale);

    static async Task OpenExtras(IServiceProvider services, string screen, Extra extra)
    {
        if (screen == "alerts")
        {
            var alerts = services.GetRequiredService<AlertsViewModel>();
            alerts.TabIndex = extra.Tab switch { "hist" => 1, "rules" => 2, "sil" => 3, _ => 0 };
            if (extra.Sheet)
            {
                await alerts.ReloadAsync();
                alerts.NewSilenceCommand.Execute(null);
            }
        }
        else if (screen == "history" && extra.Sheet)
        {
            var history = services.GetRequiredService<HistoryViewModel>();
            await history.ReloadAsync();
            if (history.Days.Count > 0) await history.OpenCardCommand.ExecuteAsync(history.Days[0].Rows[0]);
        }
    }

    static void Render(string data, string screen, string theme, string device, string state, string file, string[] args, Extra extra)
    {
        var svc = Option(args, "svc"); var menu = args.Contains("--menu"); var query = Option(args, "q");
        var scroll = int.TryParse(Option(args, "scroll"), out var sc) ? sc : 0;
        // --motion <мс>: не отключать анимации и снять кадр через столько мс после открытия сервера (проверка «разворота»)
        var motion = int.TryParse(Option(args, "motion"), out var ms) ? ms : -1;
        Motion.Reduced = motion < 0;   // иначе всё сразу в конечном виде
        ValueMemory.Clear();
        App.ApplyTheme(theme == "dark" ? ThemeMode.Dark : ThemeMode.Light);
        // --add own|empty|pick|site|port|server|link|bad|edit: сервер, который умеет добавлять, и открытый лист
        var add = Option(args, "add");
        var fixtureState = state switch { "bad" => FixtureState.Bad, "offline" => FixtureState.Offline, _ => FixtureState.Ok };
        /* --lang en: экраны на английском, данные - демо, у него названия переведены */
        var lang = Option(args, "lang");
        if (lang.Length > 0) L.Use(lang);
        Func<string, string?> load = lang.Length > 0 ? FixtureRyndaData.DemoFile
            : name => Path.Combine(data, name + ".json") is var path && File.Exists(path) ? File.ReadAllText(path) : null;
        var fixture = new FixtureRyndaData(load, fixtureState)
        {
            Editor = add.Length > 0 ? new SampleEditor(add == "bad") : null,
            Watched = add.Length == 0 ? null : new WatchesResponse(add == "empty" ? [] : SampleEditor.Items, true),
            IsEmptyInstall = add == "empty",
        };
        var temp = Path.Combine(Path.GetTempPath(), "rynda-snap-" + Guid.NewGuid().ToString("N"));
        if (lang.Length > 0) new SettingsStore(temp).Save(new Rynda.Client.AppSettings { Language = lang });
        using var services = App.BuildServices(new SettingsStore(temp), s =>
        {
            s.AddSingleton<IRyndaData>(fixture);
            s.AddSingleton<IAccount>(new FixtureAccount(signedIn: screen != "login"));
            /* --screen login --tab new: введён код подключения, сервер просит придумать пароль */
            if (screen == "login" && Option(args, "tab") == "new")
                s.AddSingleton(sp => new LoginViewModel(sp.GetRequiredService<IAccount>(), sp.GetRequiredService<AppSession>(), new Rynda.Client.ClientOptions(),
                    _ => Task.FromResult(new Rynda.Client.FoundServer(new Uri("https://192.168.1.5:8790/rynda/api/"), "0", "0", new PairInfo("2.0.0", true)))) { Address = "x" });
        });
        if (screen == "login" && Option(args, "tab") == "new") services.GetRequiredService<LoginViewModel>().SubmitCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        App.Services = services;
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<AppSession>();
        if (extra.Scale != 100) session.SetScale(extra.Scale);
        if (screen == "help") shell.IsHelpOpen = true;
        else if (screen == "certs")
        {
            shell.Session.Navigator.Select(Section.Servers);
            shell.Session.Navigator.Push(services.GetRequiredService<CertsViewModel>());
        }
        else if (screen != "login") shell.Session.Navigator.Select(screen == "server" ? Section.Servers : screen == "base" ? Section.Bases : Enum.Parse<Section>(screen, ignoreCase: true));

        var (width, height) = device == "phone" ? (390, 800) : (1040, 700);
        if (device != "phone" && int.TryParse(Option(args, "width"), out var wide) && wide > 0) width = wide;
        if (int.TryParse(Option(args, "height"), out var tall) && tall > 0) height = tall;
        var window = new Avalonia.Controls.Window
        {
            Width = width, Height = height, Content = new ShellView { DataContext = shell },
            RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        window.Show();
        // Данные загружаем так же, как приложение при старте: обновить, потом дождаться экрана
        session.RefreshAsync().GetAwaiter().GetResult();
        if (shell.Page is ScreenViewModel page) page.ReloadAsync().GetAwaiter().GetResult();
        if (shell.Page is ServicesViewModel list)
        {
            if (svc.Length > 0 && list.Groups.SelectMany(g => g.Rows).FirstOrDefault(r => r.Key == svc) is { } row)
            {
                list.Open(row);
                if (shell.Page is ScreenViewModel detail) detail.ReloadAsync().GetAwaiter().GetResult();
            }
            else if (menu && device == "phone") list.IsServerSheetOpen = true;
        }
        else if (shell.Page is SitesViewModel sites && query.Length > 0) sites.Query = query;
        if (screen == "base")
        {
            var list2 = services.GetRequiredService<BasesViewModel>();
            list2.Open(list2.Rows[0]);
            if (shell.Page is ScreenViewModel opened2) opened2.ReloadAsync().GetAwaiter().GetResult();
        }
        if (screen == "server")
        {
            // Экран сервера открывается нажатием на карточку: открываем так же, из списка
            var sid = Option(args, "sid");
            var serversList = services.GetRequiredService<ServersViewModel>();
            var opened = serversList.OpenServer(sid.Length > 0 ? sid : "dorm");
            if (motion >= 0)
            {
                // Первый показ тяжёлый (разметка, графики) и съел бы всю анимацию: прогреваем, возвращаемся и открываем снова
                Motion.Reduced = true;
                opened.ReloadAsync().GetAwaiter().GetResult();
                for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
                session.Navigator.Pop();
                for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
                Motion.Reduced = false;
                opened = serversList.OpenServer(sid.Length > 0 ? sid : "dorm");
            }
            if (motion < 0) opened.ReloadAsync().GetAwaiter().GetResult();   // при съёмке анимации тяжёлую загрузку пропускаем: она съест время
            if (motion >= 0)
            {
                for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }   // разложить экран
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < motion)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Thread.Sleep(8);
                }
            }
        }
        OpenExtras(services, screen, extra).GetAwaiter().GetResult();
        if (add is not ("" or "own" or "empty")) SampleEditor.Show(services.GetRequiredService<AddViewModel>(), add);
        // --menu на компьютере: открыть меню выбора сервера у чипа («Сервисы», «История»)
        if (menu && device != "phone" && window.GetVisualDescendants().OfType<Avalonia.Controls.Button>().FirstOrDefault(b => b.Name == "ServerChip") is { } chip)
        {
            chip.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        }
        for (var i = 0; i < (motion >= 0 ? 1 : 5); i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        if (scroll > 0)
        {
            foreach (var sv in window.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>())
                if (sv.Extent.Height > sv.Viewport.Height) { sv.Offset = new Vector(0, scroll); break; }
            for (var i = 0; i < 3; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
        }
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(file, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        window.Close();
        try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
    }
}

/* Приложение для снимков: тот же App.axaml (темы, шрифты, стили), но Skia с настоящей отрисовкой и без окна */
public class SnapApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
