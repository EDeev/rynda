using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Notifications;

public sealed class NotificationsHub : Hub;

public static class NotificationsEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapHub<NotificationsHub>("/hub").RequireAuthorization(Policies.Full);
        api.MapPut("/devices/current/push", Register).RequireAuthorization(Policies.Full);
        api.MapGet("/notifications/{id:long}", GetNotification).RequireAuthorization(Policies.Full);
    }

    static async Task<IResult> Register(PushRegistrationRequest request, ClaimsPrincipal user, RyndaDb db, CancellationToken ct)
    {
        if (!string.Equals(user.FindFirstValue(DeviceTokenAuthentication.PlatformClaim), "android", StringComparison.OrdinalIgnoreCase))
            return Problems.Of(400, "push_platform_unsupported", "Нужен Android", "FCM можно подключить на Android.");

        if (request.FcmToken is { } token && (token.Length is 0 or > 4096 || token.Any(c => c is < '!' or > '~')))
            return Problems.Of(400, "invalid_fcm_token", "Некорректный токен FCM", "Получите новый токен в приложении Android.");

        var id = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var rows = await db.Devices.FromSql($"SELECT * FROM devices WHERE id = {id} AND revoked_at IS NULL FOR UPDATE")
                .ToListAsync(ct);
            if (rows.SingleOrDefault() is not { } device) return Results.Unauthorized();

            var saved = NotificationPreferences.ReadPush(device.Push);
            device.FcmToken = request.FcmToken;
            device.Push = NotificationPreferences.Serialize(new PushPreferences(request.Firing ?? saved.Firing,
                request.Resolved ?? saved.Resolved));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_devices_active_fcm_token" })
        {
            return Problems.Of(409, "fcm_token_in_use", "Токен FCM уже используется", "Этот токен закреплён за другим действующим входом.");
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
