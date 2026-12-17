using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Rynda.Api.Data;
using Rynda.Core;
using Rynda.Push;

namespace Rynda.Api.Notifications;

public sealed class NotificationsHub : Hub;

public static class NotificationsEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapHub<NotificationsHub>("/hub").RequireAuthorization(Policies.Full);
        api.MapPut("/devices/current/push", Register).RequireAuthorization(Policies.Full);
        api.MapGet("/notifications/{id:long}", GetNotification).RequireAuthorization(Policies.Full);
        api.MapGet("/settings/push", Info);
        api.MapPut("/settings/push", SetMode);
        api.MapPost("/settings/push/test", Test);
    }

    static async Task<PushInfo> InfoAsync(ClaimsPrincipal user, RyndaDb db, PushRoute route, CancellationToken ct)
    {
        var id = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        return new PushInfo(await route.ModeAsync(db, ct), route.Problem, await db.Devices.AsNoTracking().AnyAsync(d => d.Id == id && d.FcmToken != null, ct));
    }

    static async Task<IResult> Info(ClaimsPrincipal user, RyndaDb db, PushRoute route, CancellationToken ct) => Results.Ok(await InfoAsync(user, db, route, ct));

    /* Включение сразу берёт ключ у сервиса: не отвечает - скажем сейчас, а не когда что-то сломается */
    static async Task<IResult> SetMode(PushModeRequest request, ClaimsPrincipal user, RyndaDb db, PushRoute route, RelayClient relay, CancellationToken ct)
    {
        if (route.IsDirect) return Problems.Of(409, "push_direct", Tr("Уже настроено"), Tr("Уведомления уходят через свой Firebase этого сервера."));
        if (request.Relay && await relay.KeyAsync(null, ct) is { Key: null, Failure.Why: var why })
            return Problems.Of(502, "relay_unavailable", Tr("Сервис уведомлений не отвечает"), Tr($"Включить не вышло: {why}. Повторите позже."));
        await route.SetRelayAsync(db, request.Relay, ct);
        return Results.Ok(await InfoAsync(user, db, route, ct));
    }

    static async Task<IResult> Test(ClaimsPrincipal user, RyndaDb db, IPushSender sender, TimeProvider time, CancellationToken ct)
    {
        var id = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var device = await db.Devices.AsNoTracking().Where(d => d.Id == id).Select(d => new { d.FcmToken, d.PushKey }).SingleAsync(ct);
        if (device.FcmToken is null) return Results.Ok(new PushTestResult(Tr("Этот телефон ещё не подписан. Разрешите уведомления в настройках Android и откройте Rynda заново.")));
        if (device.PushKey is null) return Results.Ok(new PushTestResult(Tr("Обновите Rynda на телефоне: эта версия не умеет принимать пробное уведомление.")));
        var now = time.GetUtcNow();
        var result = await sender.SendAsync(device.FcmToken, device.PushKey, new NotificationEvent(now.ToUnixTimeMilliseconds(), "", NotificationEvent.Test, "firing", null, null, null,
            Tr("Уведомления работают"), Tr("Так Rynda сообщит, когда что-то сломается."), false, now, null), 120, ct);
        return Results.Ok(new PushTestResult(result.Disposition == FcmDisposition.Delivered ? null : Tr("Не ушло: ") + (result.Why ?? Tr("причина неизвестна"))));
    }

    static async Task<IResult> Register(PushRegistrationRequest request, ClaimsPrincipal user, RyndaDb db, CancellationToken ct)
    {
        if (!string.Equals(user.FindFirstValue(DeviceTokenAuthentication.PlatformClaim), "android", StringComparison.OrdinalIgnoreCase))
            return Problems.Of(400, "push_platform_unsupported", Tr("Нужен Android"), Tr("FCM можно подключить на Android."));

        if (request.FcmToken is { } token && (token.Length is 0 or > 4096 || token.Any(c => c is < '!' or > '~')))
            return Problems.Of(400, "invalid_fcm_token", Tr("Некорректный токен FCM"), Tr("Получите новый токен в приложении Android."));

        byte[]? key = null;
        if (request.Key is not null && ((key = new byte[PushEnvelope.KeySize]) is var buffer && (!Convert.TryFromBase64String(request.Key, buffer, out var size) || size != PushEnvelope.KeySize)))
            return Problems.Of(400, "invalid_push_key", Tr("Некорректный ключ уведомлений"), Tr("Нужны 32 байта в base64."));

        var id = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var rows = await db.Devices.FromSql($"SELECT * FROM devices WHERE id = {id} AND revoked_at IS NULL FOR UPDATE")
                .ToListAsync(ct);
            if (rows.SingleOrDefault() is not { } device) return Results.Unauthorized();

            var saved = NotificationPreferences.ReadPush(device.Push);
            device.FcmToken = request.FcmToken;
            device.PushKey = request.FcmToken is null ? null : key;
            device.Push = NotificationPreferences.Serialize(new PushPreferences(request.Firing ?? saved.Firing,
                request.Resolved ?? saved.Resolved));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_devices_active_fcm_token" })
        {
            return Problems.Of(409, "fcm_token_in_use", Tr("Токен FCM уже используется"), Tr("Этот токен закреплён за другим действующим входом."));
        }
    }

    static async Task<IResult> GetNotification(long id, ClaimsPrincipal user, RyndaDb db, TimeProvider time,
        IOptions<NotificationOptions> options, HttpContext context, CancellationToken ct)
    {
        var deviceId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var now = time.GetUtcNow();
        var cutoff = now - NotificationDispatcher.FcmLifetime;
        var pending = await (from delivery in db.AlertNotificationDeliveries.AsNoTracking()
            join device in db.Devices.AsNoTracking() on delivery.DeviceId equals device.Id
            where delivery.AlertEventId == id && device.Id == deviceId && delivery.CreatedAt > cutoff
                && device.RevokedAt == null && device.FcmToken != null
            select new { delivery.AlertEvent, device.Push }).SingleOrDefaultAsync(ct);
        if (pending is null || !NotificationPreferences.Allows(pending.Push, pending.AlertEvent.Status)) return Results.NotFound();

        context.Response.Headers.CacheControl = "no-store";
        var quietHours = await NotificationDispatcher.IsQuietAsync(db, options.Value, now, ct);
        return Results.Ok(NotificationDispatcher.MakeMessage(pending.AlertEvent, quietHours));
    }
}
