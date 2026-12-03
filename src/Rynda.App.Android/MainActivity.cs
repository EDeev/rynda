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
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public partial class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        OpenNotification(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        OpenNotification(intent);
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
