using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Auth;
using Rynda.Api.Data;

namespace Rynda.Api;

/* Вход по токену устройства (docs/api-design.md §2): заголовок Authorization: Bearer <токен>, в базе — SHA-256 токена.
   Токен отозван (выход, «потерял телефон», смена пароля на другом устройстве) — 401, приложение просит войти заново. */
public sealed class DeviceTokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TimeProvider time)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "DeviceToken";
    public const string PasswordClaim = "rynda:password";   // temporary | permanent
    public const string PlatformClaim = "rynda:platform";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        /* Открытые адреса (/health, /auth/login) токен не проверяют вовсе — без обращения к базе: мусорный заголовок
           их не ломает, а /health отвечает, даже когда база лежит */
        if (Context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null) return AuthenticateResult.NoResult();

        string? header = Request.Headers.Authorization;
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = header["Bearer ".Length..].Trim();
        if (!DeviceTokens.LooksValid(token)) return AuthenticateResult.Fail(Tr("Токен не похож на токен Rynda"));

        var db = Context.RequestServices.GetRequiredService<RyndaDb>();
        var hash = DeviceTokens.Hash(token);
        var device = await db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.TokenHash == hash && d.RevokedAt == null, Context.RequestAborted);
        if (device is null) return AuthenticateResult.Fail(Tr("Токен не найден или отозван"));

        var password = await Context.RequestServices.GetRequiredService<PasswordStore>().GetAsync(Context.RequestAborted);

        /* «Когда устройство было на связи» — в списке устройств; пишем не чаще раза в минуту, а не на каждый запрос */
        var now = time.GetUtcNow();
        if (device.LastSeenAt is null || now - device.LastSeenAt > TimeSpan.FromMinutes(1))
            await db.Devices.Where(d => d.Id == device.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), Context.RequestAborted);

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, device.Id.ToString()),
            new Claim(ClaimTypes.Name, device.Name),
            new Claim(PlatformClaim, device.Platform),
            /* Пароль не задан или временный — пока не сменён, доступны только /me, смена пароля и выход */
            new Claim(PasswordClaim, password is { Temporary: false } ? "permanent" : "temporary"),
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return Request.Headers.Authorization.Count == 0
            ? Problems.WriteAsync(Context, 401, "auth_required", Tr("Нужен вход"),
                Tr("Войдите в приложении Rynda (POST /auth/login) — дальше запросы идут с токеном устройства."))
            : Problems.WriteAsync(Context, 401, "token_invalid", Tr("Вход больше не действует"),
                Tr("Токен устройства неверный или отозван (выход, смена пароля, отзыв устройства) — войдите заново."));
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        Problems.WriteAsync(Context, 403, "password_change_required", Tr("Смените временный пароль"),
            Tr("Вход выполнен с временным паролем: сначала задайте постоянный (POST /auth/password), потом откроется остальное."));
}

public static class Policies
{
    /* Вошедшее устройство — даже с временным паролем: /me, смена пароля, выход */
    public const string Device = "device";

    /* Всё остальное (политика по умолчанию): вошедшее устройство и пароль уже постоянный */
    public static AuthorizationPolicy Full { get; } = new AuthorizationPolicyBuilder(DeviceTokenAuthentication.SchemeName)
        .RequireAuthenticatedUser().RequireClaim(DeviceTokenAuthentication.PasswordClaim, "permanent").Build();

    public static AuthorizationPolicy AnyDevice { get; } = new AuthorizationPolicyBuilder(DeviceTokenAuthentication.SchemeName)
        .RequireAuthenticatedUser().Build();
}
