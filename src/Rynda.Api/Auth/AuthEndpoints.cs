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
        auth.MapPost("/pair/check", PairCheck).AllowAnonymous();
        auth.MapPost("/pair", Pair).AllowAnonymous();
        auth.MapPost("/logout", Logout).RequireAuthorization(Policies.Device);
        auth.MapPost("/password", ChangePassword).RequireAuthorization(Policies.Device);
        auth.MapGet("/devices", Devices);                 // политика по умолчанию: пароль уже постоянный
        auth.MapDelete("/devices/{id:guid}", Revoke);
        api.MapGet("/me", Me).RequireAuthorization(Policies.Device);
    }

    static Guid DeviceId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    /* Управляющие символы (в том числе \0 — PostgreSQL его в тексте не принимает) — сразу 400, а не ошибка базы */
    static bool Clean(string s) => !s.Any(char.IsControl);

    static IResult TooMany(TimeSpan wait, bool code = false) => Problems.Of(429, "too_many_attempts", Tr("Слишком много попыток"),
        code ? Tr($"Код вводили неверно слишком часто — вход закрыт примерно на {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} мин.")
            : Tr($"Пароль вводили неверно слишком часто — вход закрыт примерно на {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} мин."),
        http => http.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString());

    static IResult NotSet() => Problems.Of(503, "password_not_set", Tr("Пароль ещё не задан"),
        Tr("На сервере выполните sudo rynda-setup code и введите полученный код вместо адреса."));

    static IResult WrongPassword() =>
        Problems.Of(401, "wrong_password", Tr("Неверный пароль"), Tr("Пароль не подошёл — проверьте раскладку и попробуйте ещё раз."));

    static async Task<IResult> Login(LoginRequest req, RyndaDb db, PasswordStore store, PasswordHasher hasher,
        LoginThrottle throttle, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(req.Password) || req.Password.Length > MaxPasswordLength)
            return Problems.BadRequest(Tr("Нужен пароль."));
        if (BadDevice(req.DeviceName, req.Platform, out var name, out var platform) is { } bad) return bad;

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
            return Problems.Of(401, "temporary_password_expired", Tr("Временный пароль истёк"),
                Tr("Временный пароль действует сутки. На сервере задайте новый: sudo rynda-setup password."));

        var now = time.GetUtcNow();
        var (device, token) = NewDevice(name, platform, req.InstallationId, now);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            /* Пароль могли сменить, пока шла проверка: под блокировкой строки пароля убеждаемся, что он тот же — иначе
               вход старым паролем выдал бы токен уже после смены, и этот токен пережил бы отзыв всех устройств */
            var locked = await store.GetLockedAsync(forUpdate: false, ct);
            if (locked?.Hash != stored.Hash) return WrongPassword();
            await AddDeviceAsync(db, device, now, ct);
            await tx.CommitAsync(ct);
        }
        return Results.Ok(new LoginResponse(token, device.Id, stored.Temporary));
    }

    static IResult? BadDevice(string? typedName, string? typedPlatform, out string name, out string platform)
    {
        (name, platform) = (typedName?.Trim() ?? "", typedPlatform?.Trim().ToLowerInvariant() ?? "");
        if (name.Length is 0 or > 100 || !Clean(name))
            return Problems.BadRequest(Tr("Нужно название устройства (до 100 знаков) — по нему устройство узнаётся в списке."));
        return platform.Length is 0 or > 30 || !Clean(platform) ? Problems.BadRequest(Tr("Нужна платформа устройства (android, linux, windows, web, cli…).")) : null;
    }

    static (Device Device, string Token) NewDevice(string name, string platform, Guid? installation, DateTimeOffset now)
    {
        var token = DeviceTokens.New();
        return (new Device
        {
            Id = Guid.NewGuid(), Name = name, Platform = platform, TokenHash = DeviceTokens.Hash(token), InstallationId = installation,
            CreatedAt = now, LastSeenAt = now,
        }, token);
    }

    /* Повторный вход той же установки приложения (стёрлось хранилище токена) заменяет прежнюю запись: в списке не
       копятся одинаковые «телефоны» с живыми, но потерянными токенами. Сравнение — по идентификатору установки,
       а не по названию: два ноутбука «Ubuntu» друг друга не выкидывают */
    static async Task AddDeviceAsync(RyndaDb db, Device device, DateTimeOffset now, CancellationToken ct)
    {
        if (device.InstallationId is { } installation)
            await db.Devices.Where(d => d.InstallationId == installation && d.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now), ct);
        db.Devices.Add(device);
        await db.SaveChangesAsync(ct);
    }

    // ---------- подключение по коду ----------

    static IResult WrongCode() => Problems.Of(401, "wrong_code", Tr("Код не подошёл"),
        Tr("Код действует 15 минут и один раз. Новый покажет команда на сервере: sudo rynda-setup code."));

    /* Код верный - вернётся он; иначе - готовый отказ. Счётчик неудач свой: перебор кода не закрывает вход по паролю */
    static async Task<(StoredCode? Code, IResult? Refusal)> VerifyCodeAsync(string? typed, PairingCodes codes, PasswordHasher hasher, LoginThrottle throttle, CancellationToken ct)
    {
        if (await codes.GetAsync(ct) is not { } stored) return (null, WrongCode());
        using var attempt = throttle.TryBegin(LoginThrottle.Pairing, stored.CreatedAt, out var wait);
        if (attempt is null) return (null, TooMany(wait, code: true));
        if (ConnectCode.Clean(typed) is { Length: ConnectCode.CodeLength } code && await hasher.VerifyAsync(code, stored.Hash, ct)) return (stored, null);
        attempt.Failed();
        await Task.Delay(throttle.Options.FailureDelayMs, ct);
        return (null, WrongCode());
    }

    static async Task<IResult> PairCheck(PairCheckRequest req, PairingCodes codes, PasswordStore store, PasswordHasher hasher, LoginThrottle throttle, CancellationToken ct)
    {
        var (_, refusal) = await VerifyCodeAsync(req.Code, codes, hasher, throttle, ct);
        return refusal ?? Results.Ok(new PairInfo(AppInfo.Version, await store.GetAsync(ct) is not { Temporary: false }));
    }

    /* Вход по коду. Постоянного пароля ещё нет - его придумывают здесь же; есть - код заменяет его, пароль не спрашивается */
    static async Task<IResult> Pair(PairRequest req, RyndaDb db, PairingCodes codes, PasswordStore store, PasswordHasher hasher,
        LoginThrottle throttle, TimeProvider time, CancellationToken ct)
    {
        if (BadDevice(req.DeviceName, req.Platform, out var name, out var platform) is { } bad) return bad;
        var (code, refusal) = await VerifyCodeAsync(req.Code, codes, hasher, throttle, ct);
        if (code is null) return refusal!;
        var first = await store.GetAsync(ct) is not { Temporary: false };
        if (first && req.Password is not { Length: >= MinPasswordLength and <= MaxPasswordLength })
            return Problems.Of(400, "weak_password", Tr("Слишком короткий пароль"), Tr($"Пароль — от {MinPasswordLength} до {MaxPasswordLength} знаков."));
        var hash = first ? await hasher.HashAsync(req.Password!, ct) : null;

        var now = time.GetUtcNow();
        var (device, token) = NewDevice(name, platform, req.InstallationId, now);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await codes.UseAsync(code, ct)) return WrongCode();
        if (hash is not null)
        {
            if (await store.GetLockedAsync(forUpdate: true, ct) is { Temporary: false }) return WrongCode();   // пароль успели задать с другого устройства
            await store.SetAsync(hash, temporary: false, ct);
            await db.Devices.Where(d => d.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now), ct);
        }
        await AddDeviceAsync(db, device, now, ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new LoginResponse(token, device.Id, false));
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
            return Problems.BadRequest(Tr("Нужен текущий пароль."));
        if (string.IsNullOrEmpty(req.New) || req.New.Length < MinPasswordLength || req.New.Length > MaxPasswordLength)
            return Problems.Of(400, "weak_password", Tr("Слишком короткий пароль"),
                Tr($"Новый пароль — от {MinPasswordLength} до {MaxPasswordLength} знаков."));
        if (req.New == req.Current)
            return Problems.Of(400, "same_password", Tr("Пароль не изменился"), Tr("Новый пароль должен отличаться от текущего."));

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
            return Problems.Of(403, "wrong_password", Tr("Неверный текущий пароль"), Tr("Текущий пароль не подошёл — пароль не изменён."));
        }
        /* Истёкший временный пароль не сменить и с уже выданного токена — иначе срок действия ничего бы не значил */
        if (stored.Expired(time.GetUtcNow()))
            return Problems.Of(401, "temporary_password_expired", Tr("Временный пароль истёк"),
                Tr("Временный пароль действует сутки. На сервере задайте новый: sudo rynda-setup password."));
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
            ? Problems.Of(404, "device_not_found", Tr("Устройство не найдено"), Tr("Такого устройства нет или оно уже отозвано."))
            : Results.NoContent();
    }

    static IResult Me(ClaimsPrincipal user) => Results.Ok(new MeResponse(
        DeviceId(user), user.Identity!.Name!, user.FindFirstValue(DeviceTokenAuthentication.PlatformClaim)!,
        user.FindFirstValue(DeviceTokenAuthentication.PasswordClaim) != "permanent"));
}
