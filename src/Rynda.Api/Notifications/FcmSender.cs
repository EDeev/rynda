using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Data;
using Rynda.Core;
using Rynda.Push;

namespace Rynda.Api.Notifications;

/* Отправить уведомление на телефон. key - ключ телефона для закрытого текста; нет - уходит только номер события, за текстом телефон
   придёт сам */
internal interface IPushSender
{
    Task<FcmResult> SendAsync(string token, byte[]? key, NotificationEvent message, int ttlSeconds, CancellationToken ct);
}

/* Каким путём: свой Firebase, если он настроен; иначе через сервис Rynda, если человек согласился; иначе никаким.
   Что пошло не так в последний раз, видно в настройках приложения */
internal sealed class PushRoute(IOptions<FirebaseOptions> firebase, RelayState relay, IServiceScopeFactory scopes)
{
    public const string SettingKey = "push.relay";

    public bool IsDirect => firebase.Value.ServiceAccountFile is { Length: > 0 };

    public async Task<string> ModeAsync(RyndaDb db, CancellationToken ct) => IsDirect ? "direct"
        : await db.Settings.AsNoTracking().AnyAsync(s => s.Key == SettingKey && s.Value == "true", ct) ? "relay" : "off";

    public async Task SetRelayAsync(RyndaDb db, bool on, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO settings (key, value, version, updated_at) VALUES ({SettingKey}, {(on ? "true" : "false")}::jsonb, 1, now())
            ON CONFLICT (key) DO UPDATE SET value = excluded.value, version = settings.version + 1, updated_at = now()
            """, ct);

    public string? Problem => relay.Problem;

    public async Task<string> ModeAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await ModeAsync(scope.ServiceProvider.GetRequiredService<RyndaDb>(), ct);
    }
}

/* Последняя неудача отправки; удачная её снимает */
internal sealed class RelayState
{
    public string? Problem { get; private set; }
    public void Report(FcmResult r) => Problem = r.Disposition switch { FcmDisposition.Delivered => null, FcmDisposition.Unregistered => Problem, _ => r.Why };
}

internal sealed class PushSender(PushRoute route, FcmClient firebase, RelayClient relay, RelayState state, ILogger<PushSender> log) : IPushSender
{
    public async Task<FcmResult> SendAsync(string token, byte[]? key, NotificationEvent message, int ttlSeconds, CancellationToken ct)
    {
        var mode = await route.ModeAsync(ct);
        if (mode == "off") return new(FcmDisposition.Drop, Why: Tr("уведомления на телефон выключены"));
        var text = key is null ? null : PushEnvelope.Seal(key, message, RelayApi.MaxSealed);
        FcmResult result;
        /* Номер события - для приложений старше 2.0 и на случай, если текст на телефоне не откроется: тогда он спросит у своего сервера */
        if (mode == "relay") result = await relay.SendAsync(new RelayMessage(token, ttlSeconds, text, message.Id), ct);
        else
        {
            var data = new Dictionary<string, string> { ["id"] = message.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (text is not null) data["e"] = text;
            result = await firebase.SendAsync(token, data, ttlSeconds, ct);
        }
        state.Report(result);
        if (result.Disposition is FcmDisposition.Retry or FcmDisposition.Drop) log.LogWarning("Уведомление {EventId} на телефон не ушло: {Why}", message.Id, result.Why);
        return result;
    }
}

internal sealed class RelayOptions
{
    public string Url { get; set; } = RelayApi.Url;
}

/* Сервис уведомлений Rynda. Ключ установки берётся один раз и лежит в базе рядом с другими секретами; не подошёл - берётся новый */
internal sealed class RelayClient(IHttpClientFactory clients, IServiceScopeFactory scopes, IOptions<RelayOptions> options)
{
    public const string HttpClientName = "rynda-relay", SecretKey = "relay.key";
    readonly SemaphoreSlim registering = new(1, 1);

    Uri At(string path) => new(new Uri(options.Value.Url.TrimEnd('/') + "/"), path);

    /* null - отвечает */
    public async Task<string?> HealthAsync(CancellationToken ct)
    {
        using var http = clients.CreateClient(HttpClientName);
        try
        {
            using var r = await http.GetAsync(At("health"), ct);
            return r.IsSuccessStatusCode ? null : Tr($"сервис уведомлений ответил {(int)r.StatusCode}");
        }
        catch (Exception e) when (IsNetwork(e, ct)) { return Silent.Why; }
    }

    /* Ключ из базы или новый. spent - ключ, который только что не подошёл */
    public async Task<(string? Key, FcmResult Failure)> KeyAsync(string? spent, CancellationToken ct)
    {
        await registering.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
            var saved = await db.AuthSecrets.AsNoTracking().Where(s => s.Key == SecretKey).Select(s => s.Value).SingleOrDefaultAsync(ct);
            if (saved is not null && JsonDocument.Parse(saved).RootElement.GetString() is { } known && known != spent) return (known, default);
            using var http = clients.CreateClient(HttpClientName);
            try
            {
                using var r = await http.PostAsync(At(RelayApi.Register), null, ct);
                if (!r.IsSuccessStatusCode) return (null, await FailureAsync(r, ct));
                var key = (await r.Content.ReadFromJsonAsync(RelayJson.Default.RelayKey, ct))!.Key;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO auth_secrets (key, value, updated_at) VALUES ({SecretKey}, {JsonSerializer.Serialize(key)}::jsonb, now())
                    ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()
                    """, ct);
                return (key, default);
            }
            catch (Exception e) when (IsNetwork(e, ct)) { return (null, Silent); }
        }
        finally { registering.Release(); }
    }

    static FcmResult Silent => new(FcmDisposition.Retry, Why: Tr("сервис уведомлений не отвечает"));
    static bool IsNetwork(Exception e, CancellationToken ct) => !ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException;

    public async Task<FcmResult> SendAsync(RelayMessage message, CancellationToken ct)
    {
        string? spent = null;
        for (var attempt = 0; ; attempt++)
        {
            var (key, failure) = await KeyAsync(spent, ct);
            if (key is null) return failure;
            using var http = clients.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, At(RelayApi.Push)) { Content = JsonContent.Create(message, RelayJson.Default.RelayMessage) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            try
            {
                using var r = await http.SendAsync(request, ct);
                if (r.IsSuccessStatusCode) return new(FcmDisposition.Delivered);
                if (r.StatusCode != HttpStatusCode.Unauthorized || attempt > 0) return await FailureAsync(r, ct);
                spent = key;   // секрет на посреднике сменился: взять новый ключ и повторить один раз
            }
            catch (Exception e) when (IsNetwork(e, ct)) { return Silent; }
        }
    }

    static async Task<FcmResult> FailureAsync(HttpResponseMessage r, CancellationToken ct)
    {
        RelayProblem? p = null;
        try { p = await r.Content.ReadFromJsonAsync(RelayJson.Default.RelayProblem, ct); }
        catch (Exception e) when (e is JsonException or HttpRequestException) { }
        var wait = r.Headers.RetryAfter?.Delta ?? TimeSpan.Zero;
        return p?.Code switch
        {
            "unregistered" => new(FcmDisposition.Unregistered, Why: p.Detail),
            "limit" => new(FcmDisposition.Retry, wait, Tr("слишком много уведомлений за час, сервис их придержал")),
            "blocked" => new(FcmDisposition.Drop, Why: Tr("сервис уведомлений отключил эту установку")),
            "invalid" => new(FcmDisposition.Drop, Why: p.Detail),
            _ => new(FcmDisposition.Retry, wait, Tr($"сервис уведомлений ответил {(int)r.StatusCode}")),
        };
    }
}
