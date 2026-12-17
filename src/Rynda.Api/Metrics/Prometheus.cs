using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Rynda.Api.Metrics;

public sealed class PrometheusOptions
{
    /* Адрес Prometheus. По умолчанию - на этом же сервере */
    public string Url { get; set; } = "http://127.0.0.1:9090/";
    /* Токен, если Prometheus закрыт */
    public string? Token { get; set; }
    /* Метка, по которой различаются серверы. Не задана - определяется сама: server, если она есть, иначе instance */
    public string? ServerLabel { get; set; }
    /* Код сервера, на котором работает сам Prometheus: к нему относятся цели с адресом 127.0.0.1 */
    public string? Server { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}

/* Prometheus не ответил или ответил ошибкой — 502 «попробуйте позже» (ErrorHandler), а не 500 */
public sealed class PrometheusUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/* Один ряд ответа: метки и значение (или точки графика). NaN и ±Inf — «нет значения» (null), а не число */
public sealed record PromSample(IReadOnlyDictionary<string, string> Labels, double? Value);
public sealed record PromSeries(IReadOnlyDictionary<string, string> Labels, IReadOnlyList<(DateTimeOffset At, double? Value)> Points);

/* Клиент HTTP API Prometheus — только чтение: /api/v1/query и /api/v1/query_range */
public sealed class PrometheusClient(HttpClient http, IOptions<PrometheusOptions> options)
{
    public async Task<IReadOnlyList<PromSample>> QueryAsync(string promql, CancellationToken ct)
    {
        using var doc = await GetAsync($"api/v1/query?query={Uri.EscapeDataString(promql)}", ct);
        return Parse(() => doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray()
            .Select(r => new PromSample(Labels(r), Number(r.GetProperty("value")[1]))).ToList());
    }

    /* Ответ не того вида (прокси отдал {} или другая версия Prometheus) — «мониторинг недоступен», а не 500 */
    internal static T Parse<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException
            or ArgumentException or OverflowException)
        {
            throw new PrometheusUnavailableException(Tr($"Prometheus ответил не в том виде: {e.Message}"), e);
        }
    }

    public async Task<IReadOnlyList<PromSeries>> QueryRangeAsync(string promql, DateTimeOffset from, DateTimeOffset to, TimeSpan step,
        CancellationToken ct, int? lookbackSeconds = null)
    {
        if (lookbackSeconds is <= 0) throw new ArgumentOutOfRangeException(nameof(lookbackSeconds));
        var q = $"api/v1/query_range?query={Uri.EscapeDataString(promql)}&start={from.ToUnixTimeSeconds()}&end={to.ToUnixTimeSeconds()}"
            + $"&step={(int)step.TotalSeconds}";
        if (lookbackSeconds is { } seconds) q += $"&lookback_delta={seconds.ToString(CultureInfo.InvariantCulture)}s";
        using var doc = await GetAsync(q, ct);
        return Parse(() => doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray()
            .Select(r => new PromSeries(Labels(r), r.GetProperty("values").EnumerateArray()
                .Select(v => (DateTimeOffset.FromUnixTimeMilliseconds((long)(v[0].GetDouble() * 1000)), Number(v[1]))).ToList()))
            .ToList());
    }

    internal async Task<JsonDocument> GetAsync(string relative, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, relative);
        if (options.Value.Token is { Length: > 0 } t) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new PrometheusUnavailableException(Tr($"Prometheus не ответил: {e.Message}"), e);
        }
        using (resp)
        {
            var body = await resp.Content.ReadAsStreamAsync(ct);
            JsonDocument doc;
            /* Не JSON — чаще всего ответил не Prometheus, а прокси перед ним: в журнал — код */
            try { doc = await JsonDocument.ParseAsync(body, cancellationToken: ct); }
            catch (JsonException e) { throw new PrometheusUnavailableException(Tr($"Prometheus ответил не JSON (HTTP {(int)resp.StatusCode}{(resp.StatusCode == System.Net.HttpStatusCode.Forbidden ? Tr(" — прокси не пускает адрес этого сервера?") : "")})"), e); }
            var ok = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("status", out var st)
                && st.ValueKind == JsonValueKind.String && st.GetString() == "success";
            if (!resp.IsSuccessStatusCode || !ok)
            {
                var error = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e)
                    ? e.ToString() : $"HTTP {(int)resp.StatusCode}";
                doc.Dispose();
                throw new PrometheusUnavailableException(Tr($"Prometheus вернул ошибку: {error}"));
            }
            return doc;
        }
    }

    static IReadOnlyDictionary<string, string> Labels(JsonElement r) =>
        r.GetProperty("metric").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");

    static double? Number(JsonElement v) =>
        double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
}
