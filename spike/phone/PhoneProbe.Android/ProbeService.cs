using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using global::Android.App;
using global::Android.Content;
using global::Android.Content.PM;
using global::Android.OS;

namespace PhoneProbe.Android;

/* Проба фона для T03: так Rynda будет держать связь с API, пока приложение свёрнуто или экран погашен.
   Постоянное уведомление «Rynda следит», раз в минуту — запрос в сеть с записью в журнал, раз в 5 минут — уведомление с
   итогом. Журнал лежит в доступной adb папке приложения: по нему видно, где оболочка телефона усыпила или убила службу. */
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public class ProbeService : Service
{
    const string WatchChannel = "rynda-watch";
    const string AlertChannel = "rynda-alerts";
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };

    Timer? timer;
    PowerManager.WakeLock? wake;
    int checks, ok;
    string log = "";

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(WatchChannel, "Rynda следит", NotificationImportance.Low));
        nm.CreateNotificationChannel(new NotificationChannel(AlertChannel, "Алерты", NotificationImportance.High));
        var watch = new Notification.Builder(this, WatchChannel)
            .SetContentTitle("Rynda следит")
            .SetContentText("Проба фоновой службы")
            .SetSmallIcon(Resource.Drawable.Icon)
            .SetOngoing(true)
            .Build();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(1, watch, ForegroundService.TypeDataSync);
        else
            StartForeground(1, watch);

        /* Частичная блокировка сна: без неё процессор засыпает вместе с экраном и таймер встаёт — а проверяем
           как раз то, доживёт ли служба до утра */
        wake ??= ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "rynda:probe");
        if (!wake.IsHeld) wake.Acquire();

        log = Path.Combine(GetExternalFilesDir(null)!.AbsolutePath, "probe-log.txt");
        Write($"старт службы (flags {flags})");
        timer ??= new Timer(_ => Check(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        return StartCommandResult.Sticky;
    }

    void Check()
    {
        var sw = Stopwatch.StartNew();
        string result;
        try
        {
            using var r = http.GetAsync("https://deev.space/").GetAwaiter().GetResult();
            result = $"HTTP {(int)r.StatusCode}";
            ok++;
        }
        catch (Exception e)
        {
            result = "ошибка: " + e.GetType().Name + " " + e.Message;
        }
        checks++;
        Write($"проверка {checks}: {result}, {sw.ElapsedMilliseconds} мс");
        if (checks % 5 == 0)
        {
            var nm = (NotificationManager)GetSystemService(NotificationService)!;
            nm.Notify(2, new Notification.Builder(this, AlertChannel)
                .SetContentTitle("Проба фона Rynda")
                .SetContentText($"проверок {checks}, успешно {ok}, последняя {DateTime.Now:HH:mm}")
                .SetSmallIcon(Resource.Drawable.Icon)
                .Build());
        }
    }

    void Write(string line)
    {
        try { File.AppendAllText(log, $"{DateTime.Now:dd.MM HH:mm:ss} {line}\n"); }
        catch { /* журнал — только для пробы; без него служба всё равно работает и шлёт уведомления */ }
    }

    public override void OnDestroy()
    {
        Write("служба остановлена (OnDestroy)");
        timer?.Dispose();
        if (wake?.IsHeld == true) wake.Release();
        base.OnDestroy();
    }
}
