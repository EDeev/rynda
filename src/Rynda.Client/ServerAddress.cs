using System.Security.Authentication;
using System.Text.Json;
using Rynda.Core;

namespace Rynda.Client;

/* Найденный сервер. Введён код подключения - вместе с ним: Pairing говорит, нужно ли придумать пароль */
public sealed record FoundServer(Uri Api, string? Pin = null, string? Code = null, PairInfo? Pairing = null)
{
    public ClientOptions Options => new() { ApiBase = Api, Pin = Pin };
    public string Host => Api.IsDefaultPort ? Api.Host : $"{Api.Host}:{Api.Port}";

    /* Вход по коду; токен ложится в хранилище этого адреса */
    public async Task PairAsync(string? password, string device, string platform, Guid installation, ITokenStore tokens, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        using var http = ApiClient.CreateHttp(Options, handler, platform);
        await new ApiClient(http, tokens).PairAsync(Code ?? throw new InvalidOperationException(Tr("Кода нет")), password, device, platform, installation, ct);
    }
}

/* Адрес сервера так, как его набирает человек: "rynda.example.org", с https:// или полный, либо код подключения из мастера
   установки. Приводится к адресу API и проверяется, что там отвечает именно Rynda, - до того, как туда уйдёт пароль */
public static class ServerAddress
{
    const string Example = "rynda.example.org";

    /* Где по набранному адресу может быть API, в порядке вероятности */
    public static IReadOnlyList<Uri> Candidates(string? text)
    {
        var typed = (text ?? "").Trim();
        if (typed.Length == 0) throw new ArgumentException(Tr($"Введите адрес сервера, например {Example}"), nameof(text));
        if (!typed.Contains("://", StringComparison.Ordinal))
            typed = (Uri.TryCreate("http://" + typed, UriKind.Absolute, out var host) && host.IsLoopback ? "http://" : "https://") + typed;
        if (!Uri.TryCreate(typed, UriKind.Absolute, out var address) || address.Host.Length == 0)
            throw new ArgumentException(Tr($"Это не похоже на адрес. Пример: {Example}"), nameof(text));
        var full = ClientOptions.Normalize(address);
        return full.AbsolutePath == "/" ? [new Uri(full, "rynda/api/")]
            : full.AbsolutePath.EndsWith("/api/", StringComparison.Ordinal) ? [full]
            : [new Uri(full, "api/"), full];
    }

    /* ArgumentException - адрес не годится, ApiUnavailableException - по нему никто не ответил или ответила не Rynda */
    public static async Task<FoundServer> FindAsync(string? text, HttpMessageHandler? handler = null, string client = "app", CancellationToken ct = default)
    {
        var code = ConnectCode.Parse(text);
        var (answered, broken, untrusted) = (false, false, false);
        /* Отпечаток бывает только у https, даже если адрес - этот же компьютер (вход через SSH-туннель) */
        var address = code is { Pin: not null } && !code.Address.Contains("://", StringComparison.Ordinal) ? "https://" + code.Address : code?.Address ?? text;
        foreach (var api in Candidates(address))
        {
            /* Чужой обработчик (в проверках) не закрываем: он ещё пригодится */
            using var http = handler is null ? ApiClient.CreateHttp(new ClientOptions { ApiBase = api, Pin = code?.Pin }, client: client)
                : new HttpClient(handler, disposeHandler: false) { BaseAddress = api };
            try
            {
                using var r = await http.GetAsync("health", ct);
                answered = true;
                broken |= (int)r.StatusCode >= 500;
                if (!await IsRyndaAsync(r, ct)) continue;
                return code is null ? new FoundServer(api)
                    : new FoundServer(api, code.Pin, code.Code, await new ApiClient(http, new MemoryTokenStore()).CheckCodeAsync(code.Code, ct));
            }
            catch (HttpRequestException e) when (e.InnerException is AuthenticationException) { untrusted = true; }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested) { }
        }
        throw new ApiUnavailableException(untrusted ? code?.Pin is not null
                ? Tr("По этому адресу отвечает другой сервер: отпечаток не совпал. Возьмите новый код: sudo rynda-setup code.")
                : Tr("Сертификату этого сервера нельзя поверить по одному адресу. Введите код подключения, его покажет на сервере команда sudo rynda-setup code.")
            : broken ? Tr("Сайт отвечает, а Rynda на нём сейчас не работает. Проверьте службу на сервере.")
            : answered
            ? Tr("По этому адресу отвечает не Rynda. Проверьте адрес.")
            : Tr("Сервер по этому адресу не отвечает. Проверьте адрес и связь."));
    }

    static async Task<bool> IsRyndaAsync(HttpResponseMessage r, CancellationToken ct)
    {
        if (!r.IsSuccessStatusCode || r.Content.Headers.ContentType?.MediaType != "application/json") return false;
        try
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("status", out var s)
                && s.ValueKind == JsonValueKind.String && s.GetString() == "ok";
        }
        catch (JsonException) { return false; }
    }
}
