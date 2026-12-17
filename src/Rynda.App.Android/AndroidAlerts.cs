using Android.App;
using Android.Content;
using Firebase.Messaging;
using Rynda.Client;
using Rynda.Core;
using IOnCompleteListener = Android.Gms.Tasks.IOnCompleteListener;

namespace Rynda.App.Android;

static class AndroidAlerts
{
    const string AlertChannel = "rynda-alerts";
    const string SilentChannel = "rynda-alerts-silent";
    static readonly object NotificationsLock = new();

    public static NotificationManager CreateChannels(Context context)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.CreateNotificationChannels([
            new NotificationChannel(AlertChannel, Tr("Алерты"), NotificationImportance.High),
            new NotificationChannel(SilentChannel, Tr("Тихие алерты"), NotificationImportance.Low)
        ]);
        return manager;
    }

    public static void Show(Context context, Uri api, long id, string title, string body, bool silent, bool leads = true)
    {
        if (id <= 0) return;
        var manager = CreateChannels(context);
        var channel = silent ? SilentChannel : AlertChannel;
        if (!manager.AreNotificationsEnabled() || manager.GetNotificationChannel(channel)?.Importance == NotificationImportance.None)
            return;
        var prefs = context.GetSharedPreferences("rynda-alerts", FileCreationMode.Private)!;
        var history = "shown-" + ApiFiles.Suffix(api);
        var tag = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (NotificationsLock)
        {
            var shown = (prefs.GetString(history, "") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (Array.IndexOf(shown, tag) >= 0) return;
            using var open = new Intent(context, typeof(MainActivity));
            // Данные Intent входят в идентичность PendingIntent. У каждого уведомления своя цель.
            using var route = global::Android.Net.Uri.Parse(IncidentNotificationRoute.Create(api, id));
            if (leads) open.SetData(route);   // пробное уведомление просто открывает приложение
            open.SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            using var click = PendingIntent.GetActivity(context, 0, open, PendingIntentFlags.Immutable);
            using var notification = new Notification.Builder(context, channel)
                .SetContentTitle(title)
                .SetContentText(body)
                .SetSmallIcon(Resource.Drawable.ic_stat_rynda)   // белый силуэт «Дуги»: цветной значок Android закрасил бы в квадрат
                .SetContentIntent(click)
                .SetOnlyAlertOnce(true)
                .SetAutoCancel(true)
                .Build();
            manager.Notify(tag, 0, notification);
            using var editor = prefs.Edit()!;
            editor.PutString(history, string.Join(',', shown.TakeLast(127).Append(tag)))!.Apply();
        }
    }

    public static Task<string?> GetFirebaseTokenAsync()
    {
        var completed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
#pragma warning disable CS0618 // Наш сервер доставляет по токену регистрации Firebase.
            FirebaseMessaging.Instance.GetToken().AddOnCompleteListener(new FirebaseTokenListener(completed));
#pragma warning restore CS0618
        }
        catch (Java.Lang.Exception)
        {
            // Нет сервисов Google или Firebase не настроен: остаются уведомления при открытом приложении.
            completed.TrySetException(new InvalidOperationException(Tr("Сервисы Google недоступны — фоновые уведомления отключены")));
        }
        return completed.Task;
    }

    sealed class FirebaseTokenListener(TaskCompletionSource<string?> completed) : Java.Lang.Object, IOnCompleteListener
    {
        public void OnComplete(global::Android.Gms.Tasks.Task task)
        {
            if (task.IsSuccessful) completed.TrySetResult(task.Result?.ToString());
            else completed.TrySetException(new InvalidOperationException(Tr("Не удалось получить токен уведомлений Firebase")));
        }
    }

    public static async Task RegisterAsync(Context context, ClientOptions options, ITokenStore tokens, string token, CancellationToken cancellationToken)
    {
        if (tokens.Get() is null) return;
        using var http = ApiClient.CreateHttp(options, client: "android");
        await new ApiClient(http, tokens).SetPushAsync(new PushRegistrationRequest(token, Key: Convert.ToBase64String(AndroidTokenStore.PushKey(context, options.ApiBase))), cancellationToken);
    }

    public static void LogFailure(string operation) => global::Android.Util.Log.Warn("Rynda", operation);
}
