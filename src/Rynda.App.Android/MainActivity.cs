using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;

namespace Rynda.App.Android;

[Activity(
    Label = "Rynda",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
/* QR из конца установки: обычная камера телефона открывает по нему сразу Rynda */
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "rynda", DataHost = "connect")]
public partial class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        TakeCode(Intent);
        OpenNotification(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (TakeCode(intent) && foreground is not null) StartForeground();
        OpenNotification(intent);
    }

    /* Открыли по ссылке с кодом подключения: сам вход - в ForegroundAsync, когда экран готов */
    bool TakeCode(Intent? intent)
    {
        if (intent?.DataString is not { } link || !link.StartsWith("rynda://connect/", StringComparison.OrdinalIgnoreCase)) return false;
        scanned = link;
        intent.SetData(null);
        return true;
    }

    static void OpenNotification(Intent? intent)
    {
        if (intent?.DataString is not { } route || App.Services is not { } services) return;
        if (services.GetRequiredService<AppSession>() is { IsDemo: true } or { IsSnapshot: true }) return;   // поверх снимка живой инцидент не открываем
        var options = services.GetRequiredService<ClientOptions>();
        if (IncidentNotificationRoute.ReadEventId(options.ApiBase, route) is not { } eventId) return;
        intent.SetData(null);
        _ = services.GetRequiredService<MainViewModel>().Incidents.OpenFromNotificationAsync(eventId);
    }
}
