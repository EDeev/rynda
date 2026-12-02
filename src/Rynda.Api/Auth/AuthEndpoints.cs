using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Auth;

/* Вход, выход, смена пароля, устройства — docs/api-design.md §2 */
public static class AuthEndpoints
{
    public const int MinPasswordLength = 12, MaxPasswordLength = 256;

    /* Форматы запросов и ответов — Rynda.Core (Contracts.cs): общие с клиентами */

    public static void Map(RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth");
        auth.MapPost("/login", Login).AllowAnonymous();
        auth.MapPost("/logout", Logout).RequireAuthorization(Policies.Device);
        auth.MapPost("/password", ChangePassword).RequireAuthorization(Policies.Device);
        auth.MapGet("/devices", Devices);                 // политика по умолчанию: пароль уже постоянный
        auth.MapDelete("/devices/{id:guid}", Revoke);
        api.MapGet("/me", Me).RequireAuthorization(Policies.Device);
    }

    static Guid DeviceId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /* Управляющие символы (в том числе \0 — PostgreSQL его в тексте не принимает) — сразу 400, а не ошибка базы */
    static bool Clean(string s) => !s.Any(char.IsControl);

    static IResult TooMany(TimeSpan wait) => Problems.Of(429, "too_many_attempts", "Слишком много попыток",
        $"Пароль вводили неверно слишком часто — вход закрыт примерно на {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} мин.",
        http => http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString());

    static IResult NotSet() => Problems.Of(503, "password_not_set", "Пароль ещё не задан",
        "На dorm задайте временный пароль: rynda-api-admin set-temporary-password — и войдите с ним.");

    static IResult WrongPassword() =>
        Problems.Of(401, "wrong_password", "Неверный пароль", "Пароль не подошёл — проверьте раскладку и попробуйте ещё раз.");

    static async Task<IResult> Login(LoginRequest req, RyndaDb db, PasswordStore store, PasswordHasher hasher,
        LoginThrottle throttle, TimeProvider time, CancellationToken ct)
    {
        var name = req.DeviceName?.Trim();
        var platform = req.Platform?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(req.Password) || req.Password.Length > MaxPasswordLength)
            return Problems.BadRequest("Нужен пароль.");
        if (string.IsNullOrEmpty(name) || name.Length > 100 || !Clean(name))
            return Problems.BadRequest("Нужно название устройства (до 100 знаков) — по нему устройство узнаётся в списке.");
        if (string.IsNullOrEmpty(platform) || platform.Length > 30 || !Clean(platform))
            return Problems.BadRequest("Нужна платформа устройства (android, linux, windows, web, cli…).");

        var stored = await store.GetAsync(ct);
        if (stored is null) return NotSet();
        /* Неудачи до последней смены или сброса пароля не считаются: после сброса владелец входит сразу */
        using var attempt = throttle.TryBegin(LoginThrottle.Login, stored.ChangedAt, out var wait);
        if (attempt is null) return TooMany(wait);
        if (!await hasher.VerifyAsync(req.Password, stored.Hash, ct))
        {
            attempt.Failed();
            await Task.Delay(throttle.Options.FailureDelayMs, ct);
            return WrongPassword();
        }
        if (stored.Expired(time.GetUtcNow()))
            return Problems.Of(401, "temporary_password_expired", "Временный пароль истёк",
                "Временный пароль действует сутки. На dorm задайте новый: rynda-api-admin set-temporary-password.");

        var token = DeviceTokens.New();
        var now = time.GetUtcNow();
        var device = new Device
        {
            Id = Guid.NewGuid(), Name = name, Platform = platform, TokenHash = DeviceTokens.Hash(token), InstallationId = req.InstallationId,
            CreatedAt = now, LastSeenAt = now,
        };
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            /* Пароль могли сменить, пока шла проверка: под блокировкой строки пароля убеждаемся, что он тот же — иначе
               вход старым паролем выдал бы токен уже после смены, и этот токен пережил бы отзыв всех устройств */
            var locked = await store.GetLockedAsync(forUpdate: false, ct);
            if (locked?.Hash != stored.Hash) return WrongPassword();
            /* Повторный вход той же установки приложения (стёрлось хранилище токена) заменяет прежнюю запись: в списке не
               копятся одинаковые «телефоны» с живыми, но потерянными токенами. Сравнение — по идентификатору установки,
               а не по названию: два ноутбука «Ubuntu» друг друга не выкидывают */
            if (req.InstallationId is { } installation)
                await db.Devices.Where(d => d.InstallationId == installation && d.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now), ct);
            db.Devices.Add(device);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return Results.Ok(new LoginResponse(token, device.Id, stored.Temporary));
    }

    static async Task<IResult> Logout(ClaimsPrincipal user, RyndaDb db, TimeProvider time, CancellationToken ct)
    {
        var id = DeviceId(user);
        await db.Devices.Where(d => d.Id == id && d.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, time.GetUtcNow()), ct);
        return Results.NoContent();
    }

    /* Смена пароля — временного на постоянный или постоянного на новый. Все остальные устройства выходят: если пароль
       меняют, потому что он утёк, старые входы не должны остаться. Текущее устройство остаётся в системе.
       Всё — в одной транзакции под блокировкой строки пароля: две смены одновременно не выкинут оба устройства, а
       вторая проверит «текущий» уже против нового пароля */
    static async Task<IResult> ChangePassword(PasswordRequest req, ClaimsPrincipal user, RyndaDb db, PasswordStore store,
        PasswordHasher hasher, LoginThrottle throttle, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(req.Current) || req.Current.Length > MaxPasswordLength)
            return Problems.BadRequest("Нужен текущий пароль.");
        if (string.IsNullOrEmpty(req.New) || req.New.Length < MinPasswordLength || req.New.Length > MaxPasswordLength)
            return Problems.Of(400, "weak_password", "Слишком короткий пароль",
                $"Новый пароль — от {MinPasswordLength} до {MaxPasswordLength} знаков.");
        if (req.New == req.Current)
            return Problems.Of(400, "same_password", "Пароль не изменился", "Новый пароль должен отличаться от текущего.");

        var me = DeviceId(user);
        var current = await store.GetAsync(ct);
        if (current is null) return NotSet();
        /* Перебор текущего пароля с украденного токена — свой счётчик у каждого устройства: чужой перебор входа владельцу
           смену пароля не закрывает */
        using var attempt = throttle.TryBegin(LoginThrottle.PasswordChange(me), current.ChangedAt, out var wait);
        if (attempt is null) return TooMany(wait);

        var newHash = await hasher.HashAsync(req.New, ct);   // до блокировки: строка пароля занята как можно короче
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var stored = await store.GetLockedAsync(forUpdate: true, ct);
        if (stored is null) return NotSet();
        if (!await hasher.VerifyAsync(req.Current, stored.Hash, ct))
        {
            await tx.RollbackAsync(ct);
            attempt.Failed();
            await Task.Delay(throttle.Options.FailureDelayMs, ct);
            return Problems.Of(403, "wrong_password", "Неверный текущий пароль", "Текущий пароль не подошёл — пароль не изменён.");
        }
        /* Истёкший временный пароль не сменить и с уже выданного токена — иначе срок действия ничего бы не значил */
        if (stored.Expired(time.GetUtcNow()))
            return Problems.Of(401, "temporary_password_expired", "Временный пароль истёк",
                "Временный пароль действует сутки. На dorm задайте новый: rynda-api-admin set-temporary-password.");
        await store.SetAsync(newHash, temporary: false, ct);
        await db.Devices.Where(d => d.Id != me && d.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, time.GetUtcNow()), ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    static async Task<IResult> Devices(ClaimsPrincipal user, RyndaDb db, CancellationToken ct)
    {
        var me = DeviceId(user);
        var list = await db.Devices.AsNoTracking().Where(d => d.RevokedAt == null).OrderBy(d => d.CreatedAt)
            .Select(d => new DeviceInfo(d.Id, d.Name, d.Platform, d.CreatedAt, d.LastSeenAt, d.Id == me)).ToListAsync(ct);
        return Results.Ok(list);
    }

    /* «Потерял телефон» — отозвать его токен. Отзыв своего же устройства — то же, что выход */
    static async Task<IResult> Revoke(Guid id, RyndaDb db, TimeProvider time, CancellationToken ct)
    {
        var n = await db.Devices.Where(d => d.Id == id && d.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, time.GetUtcNow()), ct);
        return n == 0
            ? Problems.Of(404, "device_not_found", "Устройство не найдено", "Такого устройства нет или оно уже отозвано.")
            : Results.NoContent();
    }

    static IResult Me(ClaimsPrincipal user) => Results.Ok(new MeResponse(
        DeviceId(user), user.Identity!.Name!, user.FindFirstValue(DeviceTokenAuthentication.PlatformClaim)!,
        user.FindFirstValue(DeviceTokenAuthentication.PasswordClaim) != "permanent"));
}
