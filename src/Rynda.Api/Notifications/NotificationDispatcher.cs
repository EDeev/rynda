using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Core;
using Rynda.Push;

namespace Rynda.Api.Notifications;

internal sealed class NotificationDispatcher(IServiceScopeFactory scopeFactory, IHubContext<NotificationsHub> hub,
    IOptions<NotificationOptions> options, IOptions<AlertmanagerOptions> sourceOptions, TimeProvider time,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    static readonly TimeSpan LiveLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan FcmLifetime = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!NotificationServices.WorkerEnabled(options, sourceOptions)) return;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        var unavailable = false;
        do
        {
            try
            {
                for (var i = 0; i < 24; i++)
                {
                    using var scope = scopeFactory.CreateScope();
                    if (!await DeliverNextAsync(scope.ServiceProvider, stoppingToken)) break;
                }
                if (unavailable) logger.LogInformation("Очередь уведомлений снова доступна");
                unavailable = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (!unavailable) logger.LogWarning("Обработка очереди уведомлений отложена ({ErrorType})", e.GetType().Name);
                unavailable = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<bool> DeliverNextAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<RyndaDb>();
        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Ожидающий повтор сохраняет порядок событий у одного получателя и не задерживает других.
        var ids = await db.Database.SqlQuery<long>($"""
            SELECT d.id AS "Value"
            FROM alert_notification_deliveries d
            JOIN alert_events e ON e.id = d.alert_event_id
            WHERE d.next_attempt_at <= {now}
              AND (d.delivered OR NOT EXISTS (
                SELECT 1 FROM alert_notification_deliveries earlier
                JOIN alert_events previous ON previous.id = earlier.alert_event_id
                WHERE earlier.id < d.id AND earlier.device_id IS NOT DISTINCT FROM d.device_id
                    AND NOT earlier.delivered AND previous.fingerprint = e.fingerprint))
            ORDER BY d.next_attempt_at, d.id
            LIMIT 1
            FOR UPDATE OF d SKIP LOCKED
            """).ToListAsync(ct);
        if (ids.Count == 0) return false;

        var delivery = await db.AlertNotificationDeliveries.Include(x => x.AlertEvent).SingleAsync(x => x.Id == ids[0], ct);
        var expiry = delivery.CreatedAt + (delivery.DeviceId is null ? LiveLifetime : FcmLifetime);
        if (now >= expiry)
        {
            if (delivery.DeviceId is not null && !delivery.Delivered)
                logger.LogWarning("Истёк срок доставки FCM для уведомления {EventId}", delivery.AlertEventId);
            db.AlertNotificationDeliveries.Remove(delivery);
        }
        else
        {
            var result = delivery.DeviceId is { } deviceId
                ? await SendPushAsync(db, services.GetRequiredService<IPushSender>(), deviceId, delivery.AlertEvent, expiry - now,
                    await IsQuietAsync(db, options.Value, now, ct), ct)
                : await BroadcastAsync(db, MakeMessage(delivery.AlertEvent, await IsQuietAsync(db, options.Value, now, ct)), ct);
            if (result.Disposition == FcmDisposition.Retry)
            {
                var backoff = TimeSpan.FromSeconds(10 * (1 << Math.Min(delivery.Attempts, 5)));
                var delay = result.RetryAfter > backoff ? result.RetryAfter : backoff;
                delivery.Attempts++;
                var afterAttempt = time.GetUtcNow();
                delivery.NextAttemptAt = expiry - afterAttempt > delay ? afterAttempt + delay : expiry;
            }
            else if (result.Disposition == FcmDisposition.Delivered && delivery.DeviceId is not null)
            {
                delivery.Delivered = true;
                delivery.NextAttemptAt = expiry;
            }
            else
            {
                db.AlertNotificationDeliveries.Remove(delivery);
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    static async Task<FcmResult> SendPushAsync(RyndaDb db, IPushSender sender, Guid deviceId, AlertEvent alert,
        TimeSpan remaining, bool quiet, CancellationToken ct)
    {
        var device = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId && d.RevokedAt == null)
            .Select(d => new { d.FcmToken, d.PushKey, d.Push }).SingleOrDefaultAsync(ct);
        if (device?.FcmToken is not { } token || !NotificationPreferences.Allows(device.Push, alert.Status))
            return new(FcmDisposition.Drop);

        var result = await sender.SendAsync(token, device.PushKey, MakeMessage(alert, quiet), Math.Max(0, (int)remaining.TotalSeconds), ct);
        if (result.Disposition == FcmDisposition.Unregistered)
        {
            // Пока запрос шёл в FCM, Android мог зарегистрировать новый токен.
            await db.Devices.Where(d => d.Id == deviceId && d.FcmToken == token)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.FcmToken, (string?)null), ct);
        }
        return result;
    }

    async Task<FcmResult> BroadcastAsync(RyndaDb db, NotificationEvent message, CancellationToken ct)
    {
        // Настройки Android действуют и при открытом приложении. Токен WebSocket проверяется при подключении.
        var devices = await db.Devices.AsNoTracking().Where(d => d.RevokedAt == null)
            .Select(d => new { d.Id, d.Platform, d.Push }).ToListAsync(ct);
        var ids = devices.Where(d => !d.Platform.Equals("android", StringComparison.OrdinalIgnoreCase) ||
                NotificationPreferences.Allows(d.Push, message.Status)).Select(d => d.Id.ToString()).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await hub.Clients.Users(ids).SendAsync("alert", message, timeout.Token);
            return new(FcmDisposition.Delivered);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Доставка SignalR для уведомления {EventId} отложена ({ErrorType})", message.Id, e.GetType().Name);
            return new(FcmDisposition.Retry);
        }
    }

    internal static async Task<bool> IsQuietAsync(RyndaDb db, NotificationOptions options, DateTimeOffset now, CancellationToken ct)
    {
        var quietHours = await db.Settings.AsNoTracking().Where(s => s.Key == NotificationPreferences.QuietHoursKey)
            .Select(s => s.Value).SingleOrDefaultAsync(ct);
        return NotificationPreferences.IsQuiet(quietHours, options.QuietHours, now);
    }

    internal static NotificationEvent MakeMessage(AlertEvent alert, bool silent)
    {
        var server = Clip(alert.Server, 64);
        var service = Clip(alert.Service, 96);
        var name = Clip(alert.AlertName, 96)!;
        var severity = Clip(alert.Severity, 32);
        var title = alert.Status == "firing" ? Tr("Проблема") : Tr("В норме");
        var body = string.IsNullOrWhiteSpace(alert.Summary)
            ? string.Join(" · ", new[] { name, server, service }.Where(x => !string.IsNullOrWhiteSpace(x)))
            : Clip(alert.Summary, 240)!;
        return new NotificationEvent(alert.Id, alert.Fingerprint, name, alert.Status, server, service, severity, title,
            body, silent, alert.StartsAt, alert.EndsAt);
    }

    static string? Clip(string? value, int maxRunes) => value is not null && value.Length > maxRunes
        ? string.Concat(value.EnumerateRunes().Take(maxRunes).Select(r => r.ToString()))
        : value;
}
