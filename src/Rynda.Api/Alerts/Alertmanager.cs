using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rynda.Core;

namespace Rynda.Api.Alerts;

public sealed class AlertmanagerOptions
{
    public string? Url { get; set; }
    public string? Token { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}

public sealed class AlertmanagerUnavailableException(string message) : Exception(message);

public sealed class Alertmanager(HttpClient http, IOptions<AlertmanagerOptions> options)
{
    public Task<JsonDocument> GetAsync(string path, CancellationToken ct) => ReadJsonAsync(HttpMethod.Get, path, null, ct);

    internal async Task<JsonDocument?> GetSilenceAsync(Guid id, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"api/v2/silence/{id:D}", null, ct);
        return response.StatusCode == HttpStatusCode.NotFound ? null : ReadJson(response);
    }

    internal async Task<bool> DeleteSilenceAsync(Guid id, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"api/v2/silence/{id:D}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        CheckStatus(response);
        return true;
    }

    internal async Task<string> SaveSilenceAsync(SilenceWrite silence, CancellationToken ct)
    {
        using var content = JsonContent.Create(silence);
        using var doc = await ReadJsonAsync(HttpMethod.Post, "api/v2/silences", content, ct);
        return Parse(() => ReadId(doc.RootElement, "silenceID"));
    }

    async Task<JsonDocument> ReadJsonAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, content, ct);
        return ReadJson(response);
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, RequestUri(path)) { Content = content };
        if (!string.IsNullOrEmpty(options.Value.Token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.Timeout);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        }
        catch (HttpRequestException)
        {
            throw new AlertmanagerUnavailableException(Tr("Alertmanager не ответил."));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AlertmanagerUnavailableException(Tr("Alertmanager не ответил вовремя."));
        }
    }

    Uri RequestUri(string path)
    {
        var value = options.Value;
        /* Токен нужен не всем: Alertmanager обычно стоит на этом же сервере. С токеном открытым текстом - только к своему компьютеру */
        if (value.Token?.Any(c => c <= ' ' || c >= 127) == true
            || value.Timeout <= TimeSpan.Zero || value.Timeout.TotalMilliseconds > uint.MaxValue - 1
            || !Uri.TryCreate(value.Url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.Scheme == Uri.UriSchemeHttp && (endpoint.IsLoopback || string.IsNullOrEmpty(value.Token)))
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new AlertmanagerUnavailableException(Tr("Alertmanager не настроен."));

        const string silence = "api/v2/silence/";
        if (path is not ("api/v2/alerts" or "api/v2/silences" or "api/v2/status")
            && !(path.StartsWith(silence, StringComparison.Ordinal) && Guid.TryParseExact(path.AsSpan(silence.Length), "D", out _)))
            throw new InvalidOperationException(Tr("Неизвестный адрес Alertmanager."));
        return new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/" + path);
    }

    static void CheckStatus(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new AlertmanagerUnavailableException(Tr($"Alertmanager ответил HTTP {(int)response.StatusCode}."));
    }

    static JsonDocument ReadJson(HttpResponseMessage response)
    {
        CheckStatus(response);
        using var body = response.Content.ReadAsStream();
        return Parse(() => JsonDocument.Parse(body));
    }

    internal static T Parse<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentException or OverflowException)
        {
            throw new AlertmanagerUnavailableException(Tr("Не удалось разобрать ответ Alertmanager."));
        }
    }

    internal static string ReadId(JsonElement value, string field) =>
        Guid.TryParseExact(value.GetProperty(field).GetString(), "D", out var id) && id != Guid.Empty ? id.ToString("D")
            : throw new FormatException(Tr("Неверный идентификатор Alertmanager."));
}

internal sealed record SilenceWrite(IReadOnlyList<SilenceMatcher> Matchers, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    string CreatedBy, string Comment, [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Id = null);
