using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Rynda.Core;

namespace Rynda.Client;

/* Ошибки API — по смыслу для приложения, а не по HTTP-коду:
   - ApiUnavailableException — до данных сейчас не дотянуться (нет сети, сервер лежит, база или Prometheus недоступны):
     показать сохранённое и повторить позже;
   - SignInRequiredException — вход больше не действует (токена нет, отозван): попросить войти заново;
   - PasswordChangeRequiredException — вход с временным паролем: сначала сменить пароль;
   - ApiException — остальное (неверный пароль, неверный запрос): показать текст ошибки человеку. */
public class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public class ApiUnavailableException(string message, Exception? inner = null, bool retryable = true) : Exception(message, inner)
{
    /* Повторять ли сразу: обрыв — да; «слишком много запросов» — нет, сервер просил подождать */
    public bool Retryable { get; } = retryable;
}
public sealed class PartialSilenceCreationException(string message, IReadOnlyList<Guid> confirmedIds)
    : ApiUnavailableException(message, retryable: false)
{
    public IReadOnlyList<Guid> ConfirmedIds { get; } = confirmedIds;
}
public sealed class SignInRequiredException(string code, string message) : ApiException(401, code, message);
public sealed class PasswordChangeRequiredException(string message) : ApiException(403, "password_change_required", message);

/* Выход: отозван ли токен на сервере или только забыт на этом устройстве (нет связи) */
public enum LogoutResult { Revoked, LocalOnly, NotSignedIn }

/* Клиент API Rynda — одна библиотека для окна, телефона и командной строки. Запросы на чтение при обрыве соединения
   повторяются дважды с паузой (0,5 и 1,5 с): короткий сбой сети не превращается в «нет связи». Таймаут не повторяется —
   иначе без сети команда ждала бы почти минуту. Запросы, которые меняют данные (вход, смена пароля), не повторяются —
   второй вход завёл бы второе устройство */
public sealed class ApiClient(HttpClient http, ITokenStore tokens)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly JsonSerializerOptions StrictJson = new(Json)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };
    static readonly string[] Unavailable = ["db_unavailable", "prometheus_unavailable", "api_unavailable"];
    static readonly TimeSpan[] Retries = [TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500)];

    /* HttpClient для API: адрес — из настроек (ClientOptions уже проверил: только HTTPS, без логина в адресе) */
    public static HttpClient CreateHttp(ClientOptions options, HttpMessageHandler? handler = null, string client = "app")
    {
        /* Перенаправления — запрещены: иначе тело входа (пароль) ушло бы по адресу из Location. Ответ — до 4 МБ:
           ответы API маленькие, огромный — ошибка или чужой сервер */
        var h = new HttpClient(handler ?? Handler(options.Pin))
        {
            BaseAddress = options.ApiBase, Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Rynda", AppInfo.Version == AppInfo.UnknownVersion ? "0" : AppInfo.Version));
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue($"({client})"));
        h.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue(Language));   // сервер отвечает на языке устройства
        return h;
    }

    /* Соединения с API - только отсюда. Сервер без домена показывает свой сертификат: верим ему, если отпечаток ключа тот, что был в
       коде подключения. Обычный сертификат (у сервера появился домен) годится и при записанном отпечатке */
    internal static SocketsHttpHandler Handler(string? pin)
    {
        var h = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false };
        if (pin is not null)
            h.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == SslPolicyErrors.None
                || certificate is X509Certificate2 c && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ConnectCode.PinOf(c)), Encoding.ASCII.GetBytes(pin));
        return h;
    }

    /* Подошёл ли код из мастера и нужно ли придумать пароль */
    public async Task<PairInfo> CheckCodeAsync(string code, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "auth/pair/check", new PairCheckRequest(code), retry: false, ct);
        return await ReadAsync<PairInfo>(r, ct);
    }

    /* Вход по коду; токен сохраняется, как после обычного входа */
    public async Task<LoginResponse> PairAsync(string code, string? password, string deviceName, string platform, Guid? installationId, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "auth/pair", new PairRequest(code, password, deviceName, platform, installationId), retry: false, ct);
        var login = await ReadAsync<LoginResponse>(r, ct);
        tokens.Set(login.Token);
        return login;
    }

    public bool SignedIn => tokens.Get() is not null;

    public async Task<LoginResponse> LoginAsync(string password, string deviceName, string platform, Guid? installationId,
        CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "auth/login", new LoginRequest(password, deviceName, platform, installationId), retry: false, ct);
        var login = await ReadAsync<LoginResponse>(r, ct);
        tokens.Set(login.Token);
        return login;
    }

    /* Выход — токен забывается на устройстве в любом случае, даже если до API не дотянуться: «я вышел» должно
       значить «на этом устройстве больше не входит». Но результат честный: LocalOnly — на сервере устройство ещё
       действует (его стоит отозвать с другого устройства, когда будет связь) */
    public async Task<LogoutResult> LogoutAsync(CancellationToken ct = default)
    {
        if (!SignedIn)
        {
            tokens.Clear();   // файл старого формата или нечитаемый токен — тоже убрать
            return LogoutResult.NotSignedIn;
        }
        try
        {
            (await SendAsync(HttpMethod.Post, "auth/logout", null, retry: false, ct)).Dispose();
            return LogoutResult.Revoked;
        }
        catch (SignInRequiredException) { return LogoutResult.Revoked; }   // токен уже не действовал
        catch (ApiUnavailableException) { return LogoutResult.LocalOnly; }
        finally { tokens.Clear(); }
    }

    public async Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Post, "auth/password", new PasswordRequest(current, @new), retry: false, ct)).Dispose();

    public async Task SetPushAsync(PushRegistrationRequest registration, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Put, "devices/current/push", registration, retry: false, ct)).Dispose();

    public async Task<NotificationEvent> NotificationAsync(long id, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, FormattableString.Invariant($"notifications/{id}"), null, retry: false, ct);
        return await ReadAsync<NotificationEvent>(response, ct);
    }

    /* Уведомления на телефон: каким путём уходят, включить сервис Rynda, прислать пробное */
    public Task<PushInfo> PushAsync(CancellationToken ct = default) => GetAsync<PushInfo>("settings/push", ct, StrictJson);

    public async Task<PushInfo> SetPushRelayAsync(bool on, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Put, "settings/push", new PushModeRequest(on), retry: false, ct);
        return await ReadAsync<PushInfo>(r, ct);
    }

    public async Task<string?> TestPushAsync(CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "settings/push/test", null, retry: false, ct);
        return (await ReadAsync<PushTestResult>(r, ct)).Problem;
    }

    public Task<MeResponse> MeAsync(CancellationToken ct = default) => GetAsync<MeResponse>("me", ct);
    public Task<ServersResponse> ServersAsync(CancellationToken ct = default) => GetAsync<ServersResponse>("servers", ct, StrictJson);
    public Task<ServicesResponse> ServicesAsync(CancellationToken ct = default) => GetAsync<ServicesResponse>("services", ct, StrictJson);
    public Task<IReadOnlyList<CertInfo>> CertsAsync(CancellationToken ct = default) => GetAsync<IReadOnlyList<CertInfo>>("certs", ct, StrictJson);

    public Task<IncidentsResponse> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) =>
        GetAsync<IncidentsResponse>(IncidentsPath(filter), ct, StrictJson);

    public Task<IncidentDetailResponse> IncidentAsync(long id, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        return IncidentDetailAsync(FormattableString.Invariant($"incidents/{id}"), ct);
    }

    public Task<IncidentDetailResponse> IncidentForEventAsync(long eventId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        return IncidentDetailAsync(FormattableString.Invariant($"incidents/by-event/{eventId}"), ct);
    }

    async Task<IncidentDetailResponse> IncidentDetailAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await IncidentSnapshotAsync(path, ct); }
            catch (ApiException e) when (e is { Status: 409, Code: "incident_changed" })
            {
                if (attempt > 0)
                    throw new ApiUnavailableException(Tr("Инцидент меняется во время загрузки — повторите позже"), e, retryable: false);
            }
        }
    }

    async Task<IncidentDetailResponse> IncidentSnapshotAsync(string path, CancellationToken ct)
    {
        var first = await GetAsync<IncidentDetailResponse>(path, ct, StrictJson);
        if (first.NextCursor is null) return first;

        var timeline = new List<IncidentTimelineEvent>(first.Timeline);
        var gaps = new List<IncidentGap>(first.Coverage.Gaps);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var page = first;
        while (page.NextCursor is { } next)
        {
            if (string.IsNullOrWhiteSpace(next) || !visited.Add(next))
                throw new ApiUnavailableException(Tr("API вернул неверный курсор страницы инцидента"), retryable: false);
            page = await GetAsync<IncidentDetailResponse>($"{path}?cursor={Uri.EscapeDataString(next)}", ct, StrictJson);
            if (page.At != first.At || page.Incident != first.Incident || page.RequestedId != first.RequestedId
                || page.Coverage.MonitoringSince != first.Coverage.MonitoringSince
                || page.Coverage.LastObservedAt != first.Coverage.LastObservedAt)
                throw new ApiUnavailableException(Tr("API вернул несогласованные страницы инцидента"), retryable: false);
            timeline.AddRange(page.Timeline);
            gaps.AddRange(page.Coverage.Gaps);
        }

        if (timeline.Any(item => item is null) || gaps.Any(gap => gap is null))
            throw new ApiUnavailableException(MonitoringResponseValidation.Incomplete, retryable: false);

        return first with
        {
            Timeline = timeline,
            Coverage = first.Coverage with
            {
                Gaps = gaps.Distinct().OrderBy(g => g.From).ThenBy(g => g.To).ThenBy(g => g.Reason, StringComparer.Ordinal).ToArray(),
            },
            NextCursor = null,
        };
    }

    internal static string IncidentsPath(IncidentFilter? filter)
    {
        if (filter is null) return "incidents";

        var query = new List<string>();
        void Add(string key, string value) => query.Add($"{key}={Uri.EscapeDataString(value)}");
        if (filter.Since is { } since) Add("since", since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        if (filter.Until is { } until) Add("until", until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        if (filter.Server is { } server) Add("server", server);
        if (filter.Service is { } service) Add("service", service.Trim());
        if (filter.Open is { } open) Add("open", open ? "true" : "false");
        return query.Count == 0 ? "incidents" : "incidents?" + string.Join('&', query);
    }

    public async Task<CatalogResponse> CatalogAsync(CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await CatalogSnapshotAsync(ct); }
            catch (ApiException e) when (e is { Status: 409, Code: "catalog_changed" })
            {
                if (attempt > 0)
                    throw new ApiUnavailableException(Tr("Каталог меняется во время загрузки — повторите позже"), e, retryable: false);
            }
        }
    }

    async Task<CatalogResponse> CatalogSnapshotAsync(CancellationToken ct)
    {
        const string path = "catalog/page?status=true";
        var first = await GetAsync<CatalogPage>(path, ct, StrictJson);
        if (first.NextOffset is null) return new(first.Cursor, first.Groups, first.Items);

        var groups = new List<CatalogGroupEntry>(first.Groups);
        var items = new List<CatalogItemEntry>(first.Items);
        var offset = 0;
        var page = first;
        while (page.NextOffset is { } next)
        {
            if (next <= offset) throw new ApiUnavailableException(Tr("API вернул неверную позицию страницы каталога"), retryable: false);
            offset = next;
            var continuation = FormattableString.Invariant($"{path}&offset={offset}&cursor={first.Cursor}");
            page = await GetAsync<CatalogPage>(continuation, ct, StrictJson);
            if (page.Cursor != first.Cursor)
                throw new ApiUnavailableException(Tr("API вернул страницу другой версии каталога"), retryable: false);
            groups.AddRange(page.Groups);
            items.AddRange(page.Items);
        }
        return new(first.Cursor, groups, items);
    }

    public Task<AlertsResponse> AlertsAsync(CancellationToken ct = default) => GetAsync<AlertsResponse>("alerts", ct, StrictJson);
    public Task<AlertHistoryResponse> AlertHistoryAsync(int days, CancellationToken ct = default) =>
        GetAsync<AlertHistoryResponse>($"alerts/history?days={days.ToString(CultureInfo.InvariantCulture)}", ct, StrictJson);
    public Task<AlertRulesResponse> AlertRulesAsync(CancellationToken ct = default) => GetAsync<AlertRulesResponse>("alerts/rules", ct, StrictJson);
    public Task<IReadOnlyList<AlertSilence>> SilencesAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<AlertSilence>>("alerts/silences", ct, StrictJson);

    public async Task<CreatedSilences> CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, "alerts/silences", request, retry: false, ct);
        var result = await ReadAsync<CreatedSilences>(r, ct, StrictJson);
        if (result.Ids.Count == 0 || result.Ids.Any(id => !Guid.TryParseExact(id, "D", out _)))
            throw new ApiUnavailableException(Tr("API не подтвердил создание заглушки её идентификатором"));
        return result;
    }

    public async Task<ExtendedSilence> ExtendSilenceAsync(Guid id, ExtendSilenceRequest request, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Post, $"alerts/silences/{id}/extend", request, retry: false, ct);
        var result = await ReadAsync<ExtendedSilence>(r, ct, StrictJson);
        if (!Guid.TryParseExact(result.Id, "D", out _))
            throw new ApiUnavailableException(Tr("API не подтвердил продление заглушки её идентификатором"));
        return result;
    }

    public async Task RemoveSilenceAsync(Guid id, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Delete, $"alerts/silences/{id}", null, retry: false, ct);
        if (r.StatusCode != HttpStatusCode.NoContent)
            throw new ApiUnavailableException(Tr("API не подтвердил снятие заглушки"));
    }

    public Task<SeriesResponse> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) =>
        GetAsync<SeriesResponse>($"servers/{Uri.EscapeDataString(server)}/series?metric={Name(metric)}&range={Name(range)}", ct);

    /* Список серверов для правки и сама правка — PATCH не повторяется при обрыве (как и всё, что меняет данные) */
    public Task<ServerListResponse> ServerListAsync(CancellationToken ct = default) => GetAsync<ServerListResponse>("settings/servers", ct);

    public async Task<ServerListResponse> EditServerAsync(string name, ServerEditRequest edit, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Patch, $"settings/servers/{Uri.EscapeDataString(name)}", edit, retry: false, ct);
        return await ReadAsync<ServerListResponse>(r, ct);
    }

    /* Убрать сервер: API удаляет запись, если мониторинг сервер уже не видит, иначе скрывает. Что сделано — по ответу */
    public async Task<ServerListResponse> RemoveServerAsync(string name, CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Delete, $"settings/servers/{Uri.EscapeDataString(name)}", null, retry: false, ct);
        return await ReadAsync<ServerListResponse>(r, ct);
    }

    // ---------- то, за чем следит сама Rynda ----------

    public Task<WatchesResponse> WatchesAsync(CancellationToken ct = default) => GetAsync<WatchesResponse>("watches", ct, StrictJson);

    /* Проверка ничего не меняет, но и не повторяется: на той стороне она длится до десятка секунд */
    public Task<CheckResult> CheckAsync(CheckRequest request, CancellationToken ct = default) => WriteAsync<CheckResult>(HttpMethod.Post, "watches/check", request, ct);

    /* У новой записи свой номер: повтор после обрыва связи не создаст вторую */
    public Task<WatchEntry> AddWatchAsync(NewWatch request, CancellationToken ct = default) => WriteAsync<WatchEntry>(HttpMethod.Post, "watches", request, ct);
    public Task<WatchEntry> EditWatchAsync(Guid id, EditWatch edit, CancellationToken ct = default) => WriteAsync<WatchEntry>(HttpMethod.Patch, $"watches/{id}", edit, ct);

    public async Task RemoveWatchAsync(Guid id, long version, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Delete, FormattableString.Invariant($"watches/{id}?version={version}"), null, retry: false, ct)).Dispose();

    /* С какого адреса Rynda приходит к этой цели; null - сервер не знает */
    public async Task<string?> SourceAsync(string target, CancellationToken ct = default) =>
        (await GetAsync<SourceResponse>("watches/source?target=" + Uri.EscapeDataString(target), ct)).Address;

    /* Ряд проверки: time - время ответа, мс; connections - занятые соединения базы */
    public Task<SeriesResponse> WatchSeriesAsync(Guid id, string metric, ChartRange range, CancellationToken ct = default) =>
        GetAsync<SeriesResponse>($"watches/{id}/series?metric={metric}&range={Name(range)}", ct);

    /* Всё добавленное в виде rynda.yml */
    public async Task<string> ExportAsync(CancellationToken ct = default)
    {
        using var r = await SendAsync(HttpMethod.Get, "watches/export", null, retry: true, ct);
        return await r.Content.ReadAsStringAsync(ct);
    }

    public Task<PrometheusInfo> PrometheusAsync(CancellationToken ct = default) => GetAsync<PrometheusInfo>("settings/prometheus", ct, StrictJson);

    // ---------- ссылки каталога ----------

    public Task<CatalogGroupEntry> AddGroupAsync(string code, string title, int sort, CancellationToken ct = default) =>
        WriteAsync<CatalogGroupEntry>(HttpMethod.Post, "catalog/groups", new { id = Guid.NewGuid(), code, title, sort }, ct);

    public Task<CatalogItemEntry> AddLinkAsync(Guid id, Guid groupId, string title, string url, int sort, CancellationToken ct = default) =>
        WriteAsync<CatalogItemEntry>(HttpMethod.Post, "catalog/items", new { id, groupId, title, url, sort }, ct);

    public Task<CatalogItemEntry> EditLinkAsync(Guid id, long version, Guid groupId, string title, string url, CancellationToken ct = default) =>
        WriteAsync<CatalogItemEntry>(HttpMethod.Patch, $"catalog/items/{id}", new { version, groupId, title, url }, ct);

    public async Task RemoveLinkAsync(Guid id, long version, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Delete, FormattableString.Invariant($"catalog/items/{id}?version={version}"), null, retry: false, ct)).Dispose();

    async Task<T> WriteAsync<T>(HttpMethod method, string path, object body, CancellationToken ct)
    {
        using var r = await SendAsync(method, path, body, retry: false, ct);
        return await ReadAsync<T>(r, ct);
    }

    /* Устройства, вошедшие в аккаунт, и отзыв чужого («потерял телефон») */
    public Task<IReadOnlyList<DeviceInfo>> DevicesAsync(CancellationToken ct = default) => GetAsync<IReadOnlyList<DeviceInfo>>("auth/devices", ct);

    public async Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Delete, $"auth/devices/{id}", null, retry: false, ct)).Dispose();

    public static string Name(ChartMetric m) => m.ToString().ToLowerInvariant();
    public static string Name(ChartRange r) => r switch { ChartRange.Hour => "1h", ChartRange.Day => "24h", ChartRange.Week => "7d", _ => "30d" };

    async Task<T> GetAsync<T>(string path, CancellationToken ct, JsonSerializerOptions? options = null)
    {
        using var r = await SendAsync(HttpMethod.Get, path, null, retry: true, ct);
        return await ReadAsync<T>(r, ct, options);
    }

    /* Ответ 200, но не тот (страница-заглушка, HTML прокси, пустое тело) — «нет связи с API», а не падение */
    static async Task<T> ReadAsync<T>(HttpResponseMessage r, CancellationToken ct, JsonSerializerOptions? options = null)
    {
        try
        {
            return await r.Content.ReadFromJsonAsync<T>(options ?? Json, ct)
                ?? throw new ApiUnavailableException(Tr("API прислал пустой ответ — возможно, его обновляют"));
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new ApiUnavailableException(Tr("API ответил не тем, что ожидалось — возможно, по адресу не API или его обновляют"), e);
        }
    }

    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, bool retry, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(method, path);
                if (body is not null) req.Content = JsonContent.Create(body, options: Json);
                if (tokens.Get() is { } t) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
                var resp = await http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return resp;
                using (resp) throw await ErrorAsync(resp, ct);
            }
            catch (Exception e) when (retry && attempt < Retries.Length && Transient(e, ct))
            {
                await Task.Delay(Retries[attempt], ct);
            }
            catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                throw new ApiUnavailableException(e is TaskCanceledException ? Tr("API не ответил вовремя") : Tr($"Нет связи с API: {e.Message}"), e);
            }
        }
    }

    static bool Transient(Exception e, CancellationToken ct) => e is HttpRequestException || e is ApiUnavailableException { Retryable: true };

    static async Task<Exception> ErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        ProblemResponse? p = null;
        try { p = await resp.Content.ReadFromJsonAsync<ProblemResponse>(Json, ct); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { }
        var status = (int)resp.StatusCode;
        var code = p?.Code ?? $"http_{status}";
        var text = p?.Detail ?? p?.Title ?? Tr($"API ответил {status}");
        if (status == 503 && code == "alertmanager_unavailable" && p?.Extensions is { } extensions &&
            extensions.TryGetValue("outcomeUnknown", out var unknown) && unknown.ValueKind == JsonValueKind.True &&
            extensions.TryGetValue("confirmedIds", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            var confirmed = new List<Guid>();
            foreach (var value in values.EnumerateArray())
                if (value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out var id)) confirmed.Add(id);
            if (confirmed.Count > 0) return new PartialSilenceCreationException(text, confirmed);
        }
        /* 429 от самого API (неверные пароли) — его объяснение как есть: вход точно не выполнен. 429 от ограничения
           частоты Caddy — «подождите», без немедленных повторов */
        if (resp.StatusCode == HttpStatusCode.TooManyRequests && code != "too_many_attempts")
            return new ApiUnavailableException(resp.Headers.RetryAfter?.Delta is { } d
                ? Tr($"слишком много запросов — подождите {Math.Ceiling(d.TotalSeconds)} с") : Tr("слишком много запросов — подождите минуту"),
                retryable: false);
        /* Перенаправления запрещены (тело входа ушло бы по чужому адресу) — подсказать, что адрес API неверный */
        if (status is >= 300 and < 400)
            return new ApiException(status, "redirect", Tr($"API перенаправляет на {resp.Headers.Location} — проверьте адрес API (--api или настройки)"));
        return code switch
        {
            /* Любой 5xx — «до данных сейчас не дотянуться» (показать сохранённое), кроме «пароль не задан»: это не
               перебой, повторять бессмысленно */
            _ when Unavailable.Contains(code) || (status >= 500 && code != "password_not_set") => new ApiUnavailableException(text),
            "auth_required" or "token_invalid" => new SignInRequiredException(code, text),
            "password_change_required" => new PasswordChangeRequiredException(text),
            _ => new ApiException(status, code, text),
        };
    }
}
