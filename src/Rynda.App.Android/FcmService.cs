using System.Globalization;
using Android.App;
using Android.Content;
using Firebase.Messaging;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.App.Android;

[Service(Exported = false)]
[IntentFilter(["com.google.firebase.MESSAGING_EVENT"])]
public sealed class FcmService : FirebaseMessagingService
{
    public override void OnMessageReceived(RemoteMessage message)
    {
        var data = message.Data;
        var eventId = data.TryGetValue("id", out var id) && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

        var settings = SettingsStore.ForCurrentUser().Load().Settings;   // тот же settings.json, что у окна
        Use(settings.Language);
        var options = settings.ToClientOptions();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var tokens = new AndroidTokenStore(this, options.ApiBase);
            if (tokens.Get() is null) return;
            /* Текст пришёл вместе с уведомлением, закрытый ключом этого телефона: показать его можно и без связи с сервером. Нет его
               или не открылся (сервер старше 2.0, ключ сменился) - берём по номеру события у своего сервера */
            var alert = data.TryGetValue("e", out var closed) ? PushEnvelope.Open(AndroidTokenStore.PushKey(this, options.ApiBase), closed) : null;
            if (alert is null)
            {
                if (eventId <= 0) { AndroidAlerts.LogFailure(Tr("Уведомление не открылось: ключ не подошёл")); return; }
                using var http = ApiClient.CreateHttp(options, client: "android");
                alert = new ApiClient(http, tokens).NotificationAsync(eventId, timeout.Token).GetAwaiter().GetResult();
                if (alert.Id != eventId) return;
            }
            alert = alert.Here();
            eventId = alert.Id;
            if (alert.IsTest) { AndroidAlerts.Show(this, options.ApiBase, eventId, alert.Title, alert.Body, silent: false, leads: false); return; }
#if DEBUG
            global::Android.Util.Log.Debug("Rynda", $"FCM: событие {eventId}");
#endif
            var decision = NotificationPolicy.Decide(alert, settings, DateTime.Now);
            if (decision == NotificationDecision.Drop) return;
            AndroidAlerts.Show(this, options.ApiBase, eventId, alert.Title, alert.Body, decision == NotificationDecision.ShowSilently);
        }
        catch (ApiException e) when (e.Status is 401 or 403 or 404)
        {
            /* Вход отозван, уведомления отключены или событие уже устарело. */
        }
        catch (Exception e) when (e is ApiException or ApiUnavailableException or TokenStoreException or OperationCanceledException)
        {
            AndroidAlerts.LogFailure(Tr("Не удалось получить содержимое уведомления"));
        }
    }

    [Obsolete("Firebase Cloud Messaging registration-token callback")]
    public override void OnNewToken(string token)
    {
        /* Firebase держит процесс живым, пока идёт обработка. При сбое снова регистрируем токен при открытии окна. */
        var options = SettingsStore.ForCurrentUser().Load().Settings.ToClientOptions();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            AndroidAlerts.RegisterAsync(this, options, new AndroidTokenStore(this, options.ApiBase), token, timeout.Token)
                .GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is TokenStoreException or ApiException or ApiUnavailableException or OperationCanceledException)
        {
            AndroidAlerts.LogFailure(Tr("Обновление регистрации уведомлений не завершилось"));
        }
    }
}
