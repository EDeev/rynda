using System.Globalization;
using System.Net;
using System.Text;
using Rynda.Push;

namespace Rynda.Relay;

public sealed class RelayService(Keys keys, FcmClient firebase, RelayLimits limits, TimeProvider time, ILogger<RelayService> log)
{
    static readonly TimeSpan Hour = TimeSpan.FromHours(1), Day = TimeSpan.FromDays(1);
    readonly Window installationHour = new(limits.PerInstallationHour, Hour, time), installationDay = new(limits.PerInstallationDay, Day, time),
        phoneHour = new(limits.PerPhoneHour, Hour, time), newByAddress = new(limits.NewPerAddressDay, Day, time), newTotal = new(limits.NewPerDay, Day, time),
        complaints = new(1, Hour, time);
    readonly SemaphoreSlim slots = new(32);
    long delivered, retried, dropped, unregistered, limited, refused, registered;

    static IResult Problem(int status, string code, string detail) => Results.Json(new RelayProblem(code, detail), RelayJson.Default.RelayProblem, statusCode: status);

    IResult Wait(HttpContext http, int status, string code, string detail, TimeSpan wait)
    {
        http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return Problem(status, code, detail);
    }

    public IResult Register(HttpContext http)
    {
        if ((newByAddress.Take(Sender(http)) ?? newTotal.Take("")) is { } wait)
        {
            Interlocked.Increment(ref limited);
            return Wait(http, 429, "limit", "Слишком много новых установок. Повторите позже.", wait);
        }
        Interlocked.Increment(ref registered);
        return Results.Json(new RelayKey(keys.New()), RelayJson.Default.RelayKey, statusCode: 201);
    }

    /* Кто спрашивает: перед нами Caddy, настоящий адрес дописан им в конец. У IPv6 человеку выдают сеть /64 целиком */
    static string Sender(HttpContext http)
    {
        var text = http.Request.Headers["X-Forwarded-For"].LastOrDefault()?.Split(',')[^1].Trim();
        var address = IPAddress.TryParse(text, out var ip) ? ip : http.Connection.RemoteIpAddress ?? IPAddress.None;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.GetAddressBytes() is { Length: 16 } six ? Convert.ToHexString(six, 0, 8) : address.ToString();
    }

    /* В памяти вместо токена телефона - короткий отпечаток: и места меньше, и самих токенов у нас нет */
    static string Short(string token) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)), 0, 12);

    public async Task<IResult> PushAsync(HttpContext http, RelayMessage message)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (keys.Read(header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null) is not { } id)
            return Refuse(401, "invalid_key", "Ключ установки не подошёл. Возьмите новый.");
        if (keys.IsBlocked(id)) return Refuse(403, "blocked", "Эта установка отключена от сервиса уведомлений.");
        if (message.Token is not { Length: > 0 and <= 4096 } token || token.Any(c => c is < '!' or > '~') || message.Ttl is < 0 or > 86400
            || message.Sealed is null && message.Id is null || message.Id is <= 0
            || message.Sealed is { } s && (s.Length is 0 or > RelayApi.MaxSealed || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '='))))
            return Refuse(400, "invalid", "Нужны token, ttl и хотя бы одно из полей: sealed, id.");

        if ((installationHour.Take(id) ?? installationDay.Take(id) ?? phoneHour.Take(Short(token))) is { } wait)
        {
            Interlocked.Increment(ref limited);
            if (complaints.Take(id) is null) log.LogWarning("Установка {Id} превысила предел уведомлений", id);
            return Wait(http, 429, "limit", "Слишком много уведомлений за час. Остальные придут позже или не придут вовсе.", wait);
        }

        if (!await slots.WaitAsync(TimeSpan.FromSeconds(5), http.RequestAborted)) return Wait(http, 503, "unavailable", "Сервис уведомлений занят.", TimeSpan.FromSeconds(30));
        FcmResult result;
        try
        {
            var data = new Dictionary<string, string>();
            if (message.Sealed is { } text) data["e"] = text;
            if (message.Id is { } number) data["id"] = number.ToString(CultureInfo.InvariantCulture);
            result = await firebase.SendAsync(token, data, message.Ttl, http.RequestAborted);
        }
        finally { slots.Release(); }
        switch (result.Disposition)
        {
            case FcmDisposition.Delivered:
                Interlocked.Increment(ref delivered);
                return Results.NoContent();
            case FcmDisposition.Unregistered:
                Interlocked.Increment(ref unregistered);
                return Problem(410, "unregistered", "Телефон больше не принимает уведомления.");
            case FcmDisposition.Drop:
                Interlocked.Increment(ref dropped);
                return Problem(422, "invalid", "Firebase не принял уведомление.");
            default:
                Interlocked.Increment(ref retried);
                if (complaints.Take("") is null) log.LogWarning("Firebase не принимает уведомления: {Why}", result.Why);
                return Wait(http, 503, "unavailable", "Firebase сейчас не принимает уведомления.", result.RetryAfter);
        }

        IResult Refuse(int status, string code, string detail)
        {
            Interlocked.Increment(ref refused);
            return Problem(status, code, detail);
        }
    }

    public string Metrics()
    {
        var b = new StringBuilder("# TYPE rynda_relay_push_total counter\n");
        foreach (var (name, value) in new[] { ("delivered", delivered), ("retry", retried), ("dropped", dropped), ("unregistered", unregistered), ("limited", limited), ("refused", refused) })
            b.Append(CultureInfo.InvariantCulture, $"rynda_relay_push_total{{result=\"{name}\"}} {value}\n");
        b.Append(CultureInfo.InvariantCulture, $"# TYPE rynda_relay_registered_total counter\nrynda_relay_registered_total {registered}\n");
        b.Append(CultureInfo.InvariantCulture, $"# TYPE rynda_relay_active_installations gauge\nrynda_relay_active_installations {installationDay.Active}\n");
        return b.ToString();
    }
}
