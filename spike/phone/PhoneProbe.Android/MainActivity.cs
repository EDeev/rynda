using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.Gms.Tasks;
using global::Android.OS;
using Avalonia.Android;
using Firebase.Messaging;

namespace PhoneProbe.Android;

[Activity(
    Label = "Rynda · проба",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    /* Фоновая служба (ProbeService) уже проверена; сейчас проверяем FCM — без неё. true — включить обратно */
    const bool StartProbeService = false;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        /* Android 13+ спрашивает разрешение на уведомления; на Android 10 владельца оно дано и так */
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            RequestPermissions(["android.permission.POST_NOTIFICATIONS"], 1);
        if (StartProbeService)
            StartForegroundService(new Intent(this, typeof(ProbeService)));
        /* Токен устройства — в журнал: по нему скрипт с ноутбука шлёт сообщение именно этому телефону */
        FirebaseMessaging.Instance.GetToken().AddOnCompleteListener(new TokenListener(this));
    }

    sealed class TokenListener(Context ctx) : Java.Lang.Object, IOnCompleteListener
    {
        public void OnComplete(global::Android.Gms.Tasks.Task task) =>
            FcmService.Log(ctx, task.IsSuccessful ? "FCM токен: " + task.Result : "FCM токен не получен: " + task.Exception?.Message);
    }
}
