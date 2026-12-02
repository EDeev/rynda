using System;
using System.IO;
using global::Android.App;
using global::Android.Content;
using Firebase.Messaging;

namespace PhoneProbe.Android;

/* Проба FCM для T03: сообщение от сервера (здесь — скрипт на ноутбуке, в Rynda — API на dorm) будит приложение даже в
   глубоком сне, без своей фоновой службы. Приходит data-сообщение — показываем уведомление сами и пишем в журнал:
   по журналу видно, когда сообщение пришло относительно отправки. */
[Service(Exported = false)]
[IntentFilter(["com.google.firebase.MESSAGING_EVENT"])]
public class FcmService : FirebaseMessagingService
{
    public const string AlertChannel = "rynda-alerts";

    public override void OnMessageReceived(RemoteMessage message)
    {
        var data = message.Data;
        var title = data.TryGetValue("title", out var t) ? t : "Rynda";
        var body = data.TryGetValue("body", out var b) ? b : "";
        var sent = data.TryGetValue("sent", out var s) ? s : "?";
        Log(this, $"FCM пришло: «{title}» (отправлено {sent}, приоритет {message.Priority}/{message.OriginalPriority})");

        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(AlertChannel, "Алерты", NotificationImportance.High));
        nm.Notify(Environment.TickCount, new Notification.Builder(this, AlertChannel)
            .SetContentTitle(title)
            .SetContentText(body)
            .SetSmallIcon(Resource.Drawable.Icon)
            .SetAutoCancel(true)
            .Build());
    }

    public override void OnNewToken(string token) => Log(this, "FCM токен: " + token);

    /* Журнал — в доступной adb папке приложения: из него же скрипт отправки берёт токен устройства */
    public static void Log(Context ctx, string line)
    {
        try
        {
            var path = Path.Combine(ctx.GetExternalFilesDir(null)!.AbsolutePath, "fcm-log.txt");
            File.AppendAllText(path, $"{DateTime.Now:dd.MM HH:mm:ss} {line}\n");
        }
        catch { /* журнал только для пробы */ }
    }
}
