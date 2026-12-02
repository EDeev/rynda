using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using Tmds.DBus.Protocol;

namespace Spike;

/* Уведомление рабочего стола на Linux — прямой вызов org.freedesktop.Notifications.Notify по D-Bus.
   Готовая библиотека DesktopNotifications.Avalonia заброшена (тянет Avalonia 0.10), а вызов — одна функция */
static class Notify
{
    static DBusConnection? conn;

    public static async Task<uint> Send(string summary, string body)
    {
        if (conn == null)
        {
            conn = new DBusConnection(DBusAddress.Session!);
            await conn.ConnectAsync();
        }
        MessageBuffer msg;
        using (var w = conn.GetMessageWriter())
        {
            w.WriteMethodCallHeader(destination: "org.freedesktop.Notifications", path: "/org/freedesktop/Notifications",
                                    @interface: "org.freedesktop.Notifications", member: "Notify", signature: "susssasa{sv}i");
            w.WriteString("Rynda");          // app_name
            w.WriteUInt32(0);                 // replaces_id: 0 — новое уведомление
            w.WriteString("dialog-warning");  // значок из темы
            w.WriteString(summary);
            w.WriteString(body);
            w.WriteArray(Array.Empty<string>());   // actions
            var hints = w.WriteDictionaryStart();
            w.WriteDictionaryEnd(hints);
            w.WriteInt32(-1);                 // срок показа — как решит оболочка
            msg = w.CreateMessage();
        }
        return await conn.CallMethodAsync(msg, (m, _) => m.GetBodyReader().ReadUInt32(), null);
    }
}

class App : Application
{
    public static string[] Args = [];
    Window? window;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
        {
            /* Закрытие окна не завершает приложение: живём в трее, как будет жить Rynda на ноутбуке */
            d.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var status = new TextBlock { Margin = new(16), Text = "Rynda · проба трея. Закройте окно — значок останется в трее." };
            window = new Window { Title = "Rynda · трей", Width = 520, Height = 160, Content = status };

            var menu = new NativeMenu();
            var alert = new NativeMenuItem("Тестовый алерт");
            alert.Click += async (_, _) => status.Text = await SendAlert();
            var show = new NativeMenuItem("Показать окно");
            show.Click += (_, _) => { window.Show(); window.Activate(); };
            var quit = new NativeMenuItem("Выход");
            quit.Click += (_, _) => d.Shutdown();
            menu.Items.Add(alert);
            menu.Items.Add(show);
            menu.Items.Add(quit);

            var tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://TrayProbe/icon.ico"))),
                ToolTipText = "Rynda · проба",
                Menu = menu,
            };
            tray.Clicked += (_, _) => { window.Show(); window.Activate(); };
            TrayIcon.SetIcons(this, [tray]);

            window.Show();
            /* С ключом --alert сразу шлём уведомление: так проверку можно запустить из терминала */
            if (Array.IndexOf(Args, "--alert") >= 0)
                _ = SendAlert().ContinueWith(t => Console.WriteLine(t.Result));
        }
        base.OnFrameworkInitializationCompleted();
    }

    static async Task<string> SendAlert()
    {
        try
        {
            var id = await Notify.Send("Проблема · spb", "Тестовый алерт Rynda: CPU 95 % дольше 5 минут");
            return $"уведомление отправлено, id {id}";
        }
        catch (Exception e)
        {
            return "уведомление не ушло: " + e.Message;
        }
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
