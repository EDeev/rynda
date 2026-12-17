using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Что показала одна проверка. Failure - где сломалось, Text и Hint - словами для человека */
public sealed record ProbeResult(bool Up, double Seconds)
{
    public ProbeFailure Failure { get; init; }
    /* Итог проверки общий для всех, а язык у каждого свой: текст складывается, когда его читают */
    public Func<string>? Say { get; init; }
    public string? Problem => Say?.Invoke();
    public string? Hint { get; init; }
    public int? Status { get; init; }
    public DateTimeOffset? CertExpiresAt { get; init; }
    public string? PageTitle { get; init; }
    public string? Url { get; init; }
    /* Для сервера: что ответила его служба */
    public string? NodeName { get; init; }
    public string? Hardware { get; init; }
    /* Для базы: показатели; IsAdmin - вход с правами администратора, для наблюдения это лишнее */
    public DatabaseState? Database { get => Note is null ? field : field! with { Note = Note() }; init; }
    public Func<string>? Note { get; init; }
    public bool IsAdmin { get; init; }
}

public enum ProbeFailure { None, Dns, Connect, Tls, Http, Status, Word, NotNode, Login, Busy }

/* Проверка сайта, порта или службы на сервере. Всё ограничено временем и размером: чужой сайт может отвечать вечно */
public sealed partial class Prober(IResolver resolver)
{
    readonly DatabaseProber databases = new(resolver);

    public Task<ProbeResult> RunAsync(string target, DatabaseAccess access, TimeSpan timeout, CancellationToken ct) => databases.RunAsync(target, access, timeout, ct);

    static Prober() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);   // windows-1251 и другие старые кодировки

    const int MaxPage = 1024 * 1024, MaxMetrics = 8 * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public Task<ProbeResult> RunAsync(WatchKind kind, string target, WatchOptions options, TimeSpan? timeout = null, CancellationToken ct = default) => kind switch
    {
        WatchKind.Site => SiteAsync(target, options, timeout ?? Timeout, ct),
        WatchKind.Port => PortAsync(target, timeout ?? Timeout, ct),
        WatchKind.Server => NodeAsync(target, timeout ?? Timeout, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), Tr("У базы свой вход: нужны имя и пароль")),
    };

    internal sealed class StageException(ProbeFailure failure, Func<string> problem, string? hint, Exception? inner = null) : Exception(problem(), inner)
    {
        public ProbeFailure Failure => failure;
        public Func<string> Say => problem;
        public string? Hint => hint;
    }

    async Task<ProbeResult> PortAsync(string target, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var limit = Limit(timeout, ct);
        try
        {
            var (host, port) = WatchTargets.Split(target);
            using var socket = await ConnectAsync(host, port, limit.Token);
            return new ProbeResult(true, clock.Elapsed.TotalSeconds);
        }
        catch (Exception e) when (Explain(e, target, timeout, ct) is { } failed) { return failed with { Seconds = clock.Elapsed.TotalSeconds }; }
    }

    async Task<ProbeResult> SiteAsync(string url, WatchOptions options, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var limit = Limit(timeout, ct);
        DateTimeOffset? cert = null;
        int? status = null;
        try
        {
            using var handler = Handler(c => cert = cert is { } known && known < c ? known : c);
            using var http = Client(handler);
            using var r = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            status = (int)r.StatusCode;
            var page = await ReadAsync(r, MaxPage, limit.Token);
            var seconds = clock.Elapsed.TotalSeconds;
            var result = new ProbeResult(true, seconds) { Status = status, CertExpiresAt = cert, PageTitle = PageTitle(r, page), Url = r.RequestMessage?.RequestUri?.AbsoluteUri };
            if (options.Status is { } wanted ? status != wanted : !r.IsSuccessStatusCode)
                return result with { Up = false, Failure = ProbeFailure.Status, Say = () => Tr($"сайт ответил кодом {status}") + (options.Status is { } w ? Tr($", а ждали {w}") : ""),
                    Hint = status switch
                    {
                        401 or 403 => Tr("Сайт открывается, но просит войти. Если так и должно быть, укажите этот код в поле \"Ждать код ответа\"."),
                        404 => Tr("Сервер отвечает, а такой страницы на нём нет. Проверьте адрес."),
                        >= 500 => Tr("Веб-сервер работает, а сам сайт за ним нет. Посмотрите его журнал."),
                        _ => Tr("Если этот код для сайта обычный, укажите его в поле \"Ждать код ответа\"."),
                    } };
            if (options.Word is { } word && !Decode(r, page).Contains(word, StringComparison.OrdinalIgnoreCase))
                return result with { Up = false, Failure = ProbeFailure.Word, Say = () => Tr($"на странице нет слова \"{word}\""),
                    Hint = Tr("Страница открылась, но слова на ней нет. Проверьте, что оно написано так же, как на сайте, и есть в исходном коде страницы.") };
            return result;
        }
        catch (Exception e) when (Explain(e, url, timeout, ct) is { } failed)
        {
            return failed with { Seconds = clock.Elapsed.TotalSeconds, Status = status, CertExpiresAt = cert };
        }
    }

    async Task<ProbeResult> NodeAsync(string target, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var limit = Limit(timeout, ct);
        var again = Tr("Выполните на сервере команду ещё раз: она ставит службу, которая отдаёт показатели.");
        try
        {
            using var handler = Handler(_ => { });
            using var http = Client(handler);
            using var r = await http.GetAsync($"http://{target}/metrics", HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var text = r.IsSuccessStatusCode ? Encoding.UTF8.GetString(await ReadAsync(r, MaxMetrics, limit.Token)) : "";
            var seconds = clock.Elapsed.TotalSeconds;
            if (!text.Contains("node_cpu_seconds_total", StringComparison.Ordinal))
                return new ProbeResult(false, seconds) { Failure = ProbeFailure.NotNode, Say = () => Tr("на этом порту отвечает другая служба"), Hint = again };
            return new ProbeResult(true, seconds) { NodeName = NodeName().Match(text) is { Success: true } m ? m.Groups[1].Value : null, Hardware = Hardware(text) };
        }
        catch (Exception e) when (Explain(e, target, timeout, ct) is { } failed)
        {
            return failed with { Seconds = clock.Elapsed.TotalSeconds, Hint = failed.Failure == ProbeFailure.Connect ? again + await FirewallAsync(target) : failed.Hint };
        }
    }

    /* Команда для файрвола - с адресом, с которого к тому серверу приходит Rynda. Пакеты при этом не уходят: соединение UDP
       только выбирает, какой из своих адресов подошёл бы */
    async Task<string> FirewallAsync(string target)
    {
        var port = WatchTargets.Split(target).Port;
        return await SourceAsync(resolver, target, CancellationToken.None) is { } from ? Tr($" Если на нём включён файрвол, откройте порт для Rynda: sudo ufw allow from {from} to any port {port} proto tcp")
            : Tr($" Если на нём включён файрвол, откройте порт {port} для сервера с Rynda.");
    }

    /* С какого своего адреса Rynda приходит к этой цели; null - не узнать */
    internal static async Task<string?> SourceAsync(IResolver resolver, string target, CancellationToken ct)
    {
        var (host, port) = WatchTargets.Split(target);
        try
        {
            using var limit = Limit(TimeSpan.FromSeconds(3), ct);
            var address = IPAddress.TryParse(host, out var ip) ? ip : (await resolver.ResolveAsync(host, limit.Token)).FirstOrDefault();
            if (address is null) return null;
            using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(address, port);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch (Exception e) when (e is SocketException or ArgumentException or OperationCanceledException) { return null; }
    }

    [GeneratedRegex("""^node_uname_info\{[^}\n]*nodename="([^"\n]{1,200})"[^\n]*$""", RegexOptions.Multiline)] private static partial Regex NodeName();
    [GeneratedRegex("""^node_cpu_seconds_total\{cpu="([^"\n]+)",mode="idle"\}""", RegexOptions.Multiline)] private static partial Regex Cpu();
    [GeneratedRegex(@"^node_memory_MemTotal_bytes ([0-9.e+]+)", RegexOptions.Multiline)] private static partial Regex Memory();
    [GeneratedRegex("""^node_filesystem_size_bytes\{[^}\n]*mountpoint="/"[^}\n]*\} ([0-9.e+]+)""", RegexOptions.Multiline)] private static partial Regex Disk();

    /* "4 ядра, 8 ГБ памяти, диск 120 ГБ" */
    static string? Hardware(string text)
    {
        static double? Number(Match m) => m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
        static string Gb(double bytes) => Math.Max(1, Math.Round(bytes / (1024.0 * 1024 * 1024))).ToString("0", CultureInfo.InvariantCulture);
        var parts = new List<string>();
        var cores = Cpu().Matches(text).Select(m => m.Groups[1].Value).Distinct().Count();
        if (cores > 0) parts.Add($"{cores} {(cores % 10 == 1 && cores % 100 != 11 ? Tr("ядро") : cores % 10 is >= 2 and <= 4 && cores % 100 is < 12 or > 14 ? Tr("ядра") : Tr("ядер"))}");
        if (Number(Memory().Match(text)) is { } ram) parts.Add(Tr($"{Gb(ram)} ГБ памяти"));
        if (Number(Disk().Match(text)) is { } disk) parts.Add(Tr($"диск {Gb(disk)} ГБ"));
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    // ---------- соединение ----------

    static CancellationTokenSource Limit(TimeSpan timeout, CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(timeout);
        return source;
    }

    Task<Socket> ConnectAsync(string host, int port, CancellationToken ct) => ConnectAsync(resolver, host, port, ct);

    internal static async Task<Socket> ConnectAsync(IResolver resolver, string host, int port, CancellationToken ct)
    {
        IPAddress[] addresses;
        try { addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await resolver.ResolveAsync(host, ct); }
        catch (Exception e) when (e is SocketException or ArgumentException)
        {
            throw new StageException(ProbeFailure.Dns, () => Tr($"адрес {host} не найден"), Tr("Проверьте, нет ли опечатки, и что домен направлен на сервер."), e);
        }
        if (addresses.Length == 0) throw new StageException(ProbeFailure.Dns, () => Tr($"адрес {host} не найден"), Tr("У домена нет ни одного адреса."));
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                /* У имени несколько адресов - на каждый своя доля времени: молчащий IPv6 не съест весь срок */
                using var share = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (addresses.Length > 1) share.CancelAfter(TimeSpan.FromSeconds(4));
                await socket.ConnectAsync(new IPEndPoint(address, port), share.Token);
                return socket;
            }
            catch (Exception e) when (e is SocketException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                socket.Dispose();
                last = e;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        var refused = last is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
        throw new StageException(ProbeFailure.Connect, () => refused ? Tr($"порт {port} закрыт") : Tr($"порт {port} не отвечает"),
            refused ? Tr("Сервер в сети, но на этом порту никто не слушает. Проверьте, что служба запущена.") : Tr("Проверьте, что сервер включён и порт открыт в файрволе."), last);
    }

    /* Свой обработчик на каждую проверку: соединения не переиспользуются, время - честное, как у нового посетителя */
    SocketsHttpHandler Handler(Action<DateTimeOffset> onCertificate) => new()
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = true, MaxAutomaticRedirections = 5, MaxResponseHeadersLength = 64,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = async (context, ct) =>
            new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct), ownsSocket: true),
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
            {
                if (certificate is X509Certificate2 leaf) onCertificate(new DateTimeOffset(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero));
                if (errors == SslPolicyErrors.None) return true;
                var expired = chain?.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.NotTimeValid)) == true;
                throw errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
                    ? new StageException(ProbeFailure.Tls, () => Tr("сертификат выдан другому адресу"), Tr("Выпустите сертификат на этот домен или проверьте адрес."))
                    : new StageException(ProbeFailure.Tls, () => expired ? Tr("сертификат сайта истёк") : Tr("браузеры не доверяют сертификату сайта"),
                        expired ? Tr("Обновите сертификат на сервере.") : Tr("Сертификат самоподписанный, или сервер не отдаёт его цепочку целиком."));
            },
        },
    };

    static HttpClient Client(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Rynda", AppInfo.Version == AppInfo.UnknownVersion ? "0" : AppInfo.Version));
        http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return http;
    }

    static async Task<byte[]> ReadAsync(HttpResponseMessage r, int limit, CancellationToken ct)
    {
        await using var stream = await r.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var part = new byte[16 * 1024];
        while (buffer.Length < limit && await stream.ReadAsync(part, ct) is > 0 and var read) buffer.Write(part, 0, (int)Math.Min(read, limit - buffer.Length));
        return buffer.ToArray();
    }

    /* null - не наша ошибка (запрос отменил тот, кто спрашивал, или сбой в коде) */
    static ProbeResult? Explain(Exception e, string target, TimeSpan timeout, CancellationToken outer)
    {
        if (outer.IsCancellationRequested) return null;
        for (var x = e; x is not null; x = x.InnerException)
            if (x is StageException s) return new ProbeResult(false, 0) { Failure = s.Failure, Say = s.Say, Hint = s.Hint };
        return e switch
        {
            OperationCanceledException => new ProbeResult(false, 0) { Failure = ProbeFailure.Connect, Say = () => Tr($"нет ответа за {timeout.TotalSeconds:0} с"),
                Hint = Tr("Адрес есть, но ответа не дождались. Проверьте, что служба запущена и порт открыт в файрволе.") },
            HttpRequestException { InnerException: AuthenticationException } => new ProbeResult(false, 0) { Failure = ProbeFailure.Tls, Say = () => Tr("не удалось установить защищённое соединение"),
                Hint = Tr("Порт открыт, но по https он не отвечает. Если сайт работает без сертификата, укажите адрес с http.") },
            HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => new ProbeResult(false, 0) { Failure = ProbeFailure.Http, Say = () => Tr("сайт перенаправляет по кругу или отвечает слишком большим заголовком") },
            HttpRequestException or IOException or SocketException or InvalidOperationException => new ProbeResult(false, 0) { Failure = ProbeFailure.Http, Say = () => Tr("соединение оборвалось"),
                Hint = Tr("Порт открыт, но ответ не похож на ответ сайта. Проверьте адрес и порт.") },
            _ => null,
        };
    }

    // ---------- страница ----------

    [GeneratedRegex(@"<title[^>]*>([^<]{1,500})</title>", RegexOptions.IgnoreCase)] private static partial Regex TitleTag();
    [GeneratedRegex(@"<meta[^>]+charset\s*=\s*[""']?([A-Za-z0-9_-]{2,40})", RegexOptions.IgnoreCase)] private static partial Regex MetaCharset();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    static string Decode(HttpResponseMessage r, byte[] page)
    {
        var name = r.Content.Headers.ContentType?.CharSet?.Trim('"', '\'')
            ?? (MetaCharset().Match(Encoding.Latin1.GetString(page, 0, Math.Min(page.Length, 4096))) is { Success: true } m ? m.Groups[1].Value : null);
        try { return (name is null ? Encoding.UTF8 : Encoding.GetEncoding(name)).GetString(page); }
        catch (ArgumentException) { return Encoding.UTF8.GetString(page); }
    }

    static string? PageTitle(HttpResponseMessage r, byte[] page)
    {
        if (r.Content.Headers.ContentType?.MediaType is not ("text/html" or "application/xhtml+xml")) return null;
        if (TitleTag().Match(Decode(r, page)) is not { Success: true } m) return null;
        var title = string.Concat(Spaces().Replace(WebUtility.HtmlDecode(m.Groups[1].Value), " ").Where(c => !char.IsControl(c)
            && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))).Trim();
        return title.Length == 0 ? null : WatchTargets.Shorten(title);
    }
}

/* Имя - в адреса. Отдельно, чтобы в проверках не зависеть от настоящего DNS */
public interface IResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

public sealed class SystemResolver : IResolver
{
    /* На Linux начатый запрос к DNS не отменяется: ждём его не дольше своего срока */
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct).WaitAsync(ct);
}
