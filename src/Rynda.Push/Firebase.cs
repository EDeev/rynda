using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rynda.Push;

public interface IFirebaseAccessToken
{
    Task<string> GetAsync(CancellationToken ct);
}

/* Токен доступа к Firebase по ключу сервисного аккаунта: подписанное заявление меняется на токен на час
   (https://developers.google.com/identity/protocols/oauth2/service-account) */
public sealed class ServiceAccount(string? file, HttpClient http, TimeProvider time) : IFirebaseAccessToken
{
    public const string TokenUrl = "https://oauth2.googleapis.com/token";
    readonly SemaphoreSlim one = new(1, 1);
    (string Token, DateTimeOffset Until)? known;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        await one.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (known is { } k && now < k.Until) return k.Token;
            if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file)) throw new InvalidOperationException("Firebase:ServiceAccountFile - полный путь к файлу сервисного аккаунта.");
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = Assertion(await File.ReadAllTextAsync(file, ct), now),
            });
            using var response = await http.PostAsync(new Uri(TokenUrl), content, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var token = doc.RootElement.GetProperty("access_token").GetString()!;
            known = (token, now.AddSeconds(doc.RootElement.GetProperty("expires_in").GetInt32()) - TimeSpan.FromMinutes(5));
            return token;
        }
        finally { one.Release(); }
    }

    internal static string Assertion(string account, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(account);
        var (email, key) = (doc.RootElement.GetProperty("client_email").GetString(), doc.RootElement.GetProperty("private_key").GetString());
        var claims = new Dictionary<string, object>
        {
            ["iss"] = email!, ["scope"] = "https://www.googleapis.com/auth/firebase.messaging", ["aud"] = TokenUrl,
            ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = now.ToUnixTimeSeconds() + 3600,
        };
        using var body = new MemoryStream();
        using (var w = new Utf8JsonWriter(body))
        {
            w.WriteStartObject();
            foreach (var (name, value) in claims)
                if (value is long n) w.WriteNumber(name, n);
                else w.WriteString(name, (string)value);
            w.WriteEndObject();
        }
        var signed = Url("""{"alg":"RS256","typ":"JWT"}"""u8) + "." + Url(body.ToArray());
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key);
        return signed + "." + Url(rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        static string Url(ReadOnlySpan<byte> data) => System.Buffers.Text.Base64Url.EncodeToString(data);
    }
}

public enum FcmDisposition { Delivered, Retry, Drop, Unregistered }
/* Why - коротко, что не так, для журнала и экрана настроек; секретов и адресов в нём нет */
public readonly record struct FcmResult(FcmDisposition Disposition, TimeSpan RetryAfter = default, string? Why = null);

/* Одно уведомление в Firebase. data уходит телефону как есть, экран рисует приложение */
public sealed class FcmClient(HttpClient http, IFirebaseAccessToken access, string? project, TimeProvider time)
{
    public static readonly Uri Address = new("https://fcm.googleapis.com/");

    public static bool IsProject(string? project) => !string.IsNullOrWhiteSpace(project) && project.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public async Task<FcmResult> SendAsync(string token, IReadOnlyDictionary<string, string> data, int ttlSeconds, CancellationToken ct)
    {
        if (!IsProject(project)) return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5), "не настроен Firebase:ProjectId");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        string bearer;
        try { bearer = await access.GetAsync(timeout.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            /* Текст ошибки может содержать сведения об аккаунте: наружу - только её вид */
            return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5), $"не получен токен сервисного аккаунта ({e.GetType().Name})");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/projects/{project}/messages:send") { Content = new ByteArrayContent(Body(token, data, ttlSeconds)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode) return new(FcmDisposition.Delivered);
            var why = $"Firebase ответил {(int)response.StatusCode}";
            var pause = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - time.GetUtcNow() ?? TimeSpan.Zero;
            if (response.StatusCode is HttpStatusCode.TooManyRequests) return new(FcmDisposition.Retry, pause > TimeSpan.FromMinutes(1) ? pause : TimeSpan.FromMinutes(1), why);
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout) return new(FcmDisposition.Retry, pause, why);
            if (response.StatusCode == HttpStatusCode.NotFound && await IsUnregisteredAsync(response, timeout.Token)) return new(FcmDisposition.Unregistered, Why: "телефон больше не принимает уведомления");
            /* Ошибку настройки могут исправить раньше, чем истечёт срок уведомления. Токен телефона сохраняем */
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5), why);
            return new(FcmDisposition.Drop, Why: why);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        {
            return new(FcmDisposition.Retry, Why: $"Firebase не ответил ({e.GetType().Name})");
        }
    }

    static byte[] Body(string token, IReadOnlyDictionary<string, string> data, int ttlSeconds)
    {
        using var body = new MemoryStream();
        using (var w = new Utf8JsonWriter(body))
        {
            w.WriteStartObject();
            w.WriteStartObject("message");
            w.WriteString("token", token);
            w.WriteStartObject("data");
            foreach (var (name, value) in data) w.WriteString(name, value);
            w.WriteEndObject();
            w.WriteStartObject("android");
            w.WriteString("priority", "high");
            w.WriteString("ttl", Math.Max(0, ttlSeconds) + "s");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return body.ToArray();
    }

    static async Task<bool> IsUnregisteredAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.GetProperty("error").GetProperty("details").EnumerateArray().Any(detail =>
                detail.TryGetProperty("errorCode", out var code) && code.GetString() == "UNREGISTERED");
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }
}
