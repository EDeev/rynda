using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

namespace Rynda.Api.Notifications;

internal interface IFirebaseAccessToken
{
    Task<string> GetAsync(CancellationToken ct);
}

internal sealed class FirebaseServiceAccount(IOptions<FirebaseOptions> options) : IFirebaseAccessToken
{
    GoogleCredential? credential;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var file = options.Value.ServiceAccountFile;
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            throw new InvalidOperationException("Firebase:ServiceAccountFile must be an absolute path.");

        // GoogleCredential кеширует и обновляет OAuth-токен сервисного аккаунта.
        credential ??= (await CredentialFactory.FromFileAsync(file, "service_account", ct))
            .CreateScoped("https://www.googleapis.com/auth/firebase.messaging");
        return await ((ITokenAccess)credential).GetAccessTokenForRequestAsync(cancellationToken: ct);
    }
}

internal enum FcmDisposition { Delivered, Retry, Drop, Unregistered }
internal readonly record struct FcmResult(FcmDisposition Disposition, TimeSpan RetryAfter = default);

internal interface IFcmSender
{
    Task<FcmResult> SendAsync(string token, long eventId, string ttl, CancellationToken ct);
}

internal sealed class FcmSender(IHttpClientFactory clients, IFirebaseAccessToken access, IOptions<FirebaseOptions> options,
    TimeProvider time, ILogger<FcmSender> logger) : IFcmSender
{
    public const string HttpClientName = "firebase-messaging";

    public async Task<FcmResult> SendAsync(string token, long eventId, string ttl, CancellationToken ct)
    {
        var project = options.Value.ProjectId;
        if (string.IsNullOrWhiteSpace(project) || project.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            logger.LogWarning("Отправка FCM отложена: настройте Firebase:ProjectId");
            return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        string bearer;
        try
        {
            bearer = await access.GetAsync(timeout.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Ошибки поставщика учётных данных могут содержать конфигурацию аккаунта.
            logger.LogWarning("Отправка FCM отложена: не получен токен сервисного аккаунта ({ErrorType})", e.GetType().Name);
            return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5));
        }

        using var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"v1/projects/{project}/messages:send")
        {
            Content = JsonContent.Create(new { message = new { token, data = new { id = eventId.ToString(CultureInfo.InvariantCulture) },
                android = new { priority = "high", ttl } } }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode) return new(FcmDisposition.Delivered);

            logger.LogWarning("FCM отклонил уведомление {EventId}, HTTP {Status}", eventId, (int)response.StatusCode);
            var serverDelay = response.Headers.RetryAfter?.Delta ??
                response.Headers.RetryAfter?.Date - time.GetUtcNow() ?? TimeSpan.Zero;
            if (response.StatusCode is HttpStatusCode.TooManyRequests)
                return new(FcmDisposition.Retry, serverDelay > TimeSpan.FromMinutes(1) ? serverDelay : TimeSpan.FromMinutes(1));
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout)
                return new(FcmDisposition.Retry, serverDelay);

            if (response.StatusCode == HttpStatusCode.NotFound && await IsUnregisteredAsync(response, timeout.Token))
                return new(FcmDisposition.Unregistered);

            // Ошибка конфигурации может быть исправлена до истечения записи доставки. Токен устройства сохраняем.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return new(FcmDisposition.Retry, TimeSpan.FromMinutes(5));

            return new(FcmDisposition.Drop);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning("Временный сбой FCM при отправке уведомления {EventId} ({ErrorType})", eventId, e.GetType().Name);
            return new(FcmDisposition.Retry);
        }
    }

    static async Task<bool> IsUnregisteredAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var envelope = await response.Content.ReadFromJsonAsync<FcmErrorEnvelope>(ct);
            return envelope?.Error?.Details?.Any(d => d?.ErrorCode == "UNREGISTERED") == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    sealed record FcmErrorEnvelope(FcmError? Error);
    sealed record FcmError(FcmErrorDetail?[]? Details);
    sealed record FcmErrorDetail(string? ErrorCode);
}
