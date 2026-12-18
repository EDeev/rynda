using System.Net;
using System.Text.Json.Serialization;

namespace Rynda.Core;

/* За чем Rynda следит сама: то, что человек добавил в приложении, командой или в rynda.yml. Сайты и порты проверяет API,
   показатели сервера Prometheus берёт у службы на самом сервере (node_exporter) */
[JsonConverter(typeof(JsonStringEnumConverter<WatchKind>))]
public enum WatchKind
{
    [JsonStringEnumMemberName("site")] Site,
    [JsonStringEnumMemberName("port")] Port,
    [JsonStringEnumMemberName("server")] Server,
    [JsonStringEnumMemberName("database")] Database,
}

/* Необязательное: какого кода ответа ждать, какое слово искать на странице, как часто проверять */
public sealed record WatchOptions(int? Status = null, string? Word = null, int? EverySeconds = null)
{
    public const int MinEvery = 15, MaxEvery = 240, DefaultEvery = 60;   // реже пяти минут Prometheus считает ряд пропавшим
}

/* Последняя проверка: отвечает ли, за сколько, что не так - словами */
public sealed record WatchState(bool Up, double? Ms, string? Problem, DateTimeOffset At, DatabaseState? Database = null);

/* Managed - запись из rynda.yml: в приложении её видно, а меняется она в файле. Server - код сервера (только у серверов).
   Found - база, которую Rynda нашла в Prometheus по экспортёру (postgres_exporter и подобные): её не добавляли, и убрать её
   можно только вместе с экспортёром. Target у неё - адрес экспортёра. Такие записи приходят и с Managed: приложения 2.0
   не знают Found и покажут их только для просмотра */
public sealed record WatchEntry(Guid Id, WatchKind Kind, string Title, string Target, WatchOptions Options, string? Server,
    bool Managed, long Version, WatchState? State = null, DatabaseOptions? Database = null, bool HasPassword = false, bool Found = false);

/* Connected - спрашивает ли Prometheus у Rynda список целей: без этого у добавленного не будет ни графиков, ни алертов.
   null - служба только запустилась, ещё не известно. FileProblem - почему не прочитался rynda.yml */
public sealed record WatchesResponse(IReadOnlyList<WatchEntry> Items, bool? Connected, string? FileProblem = null);

/* Password уходит на сервер и обратно не возвращается. В правке null - оставить прежний */
public sealed record NewWatch(Guid? Id, WatchKind Kind, string? Target, string? Title, WatchOptions? Options = null, string? Server = null,
    DatabaseOptions? Database = null, string? Password = null);
public sealed record EditWatch(long Version, string? Title = null, string? Target = null, WatchOptions? Options = null,
    DatabaseOptions? Database = null, string? Password = null);

/* Проверка до сохранения - по шагам: где сломалось и что сделать */
[JsonConverter(typeof(JsonStringEnumConverter<StepState>))]
public enum StepState
{
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("warn")] Warn,
    [JsonStringEnumMemberName("bad")] Bad,
}

public sealed record CheckStep(StepState State, string Text, string? Hint = null);

/* WatchId - проверка при правке: пароль можно не вводить, возьмётся сохранённый (если адрес и имя прежние) */
public sealed record CheckRequest(WatchKind Kind, string? Target, WatchOptions? Options = null, DatabaseOptions? Database = null,
    string? Password = null, Guid? WatchId = null);

/* С какого адреса Rynda приходит к этой цели - для команды, которая создаёт пользователя, и для файрвола */
public sealed record SourceResponse(string? Address);

/* Target - адрес, приведённый к полному виду; Title - название, которое удалось узнать; Server - код для нового сервера */
public sealed record CheckResult(bool Ok, string Target, IReadOnlyList<CheckStep> Steps, string? Title = null, string? Server = null);

/* Связь с Prometheus - для настроек приложения. Host - только имя, без пути и токена */
public sealed record PrometheusInfo(string Host, bool SameServer, bool Ok, int Servers, int Sites, bool? Connected, DateTimeOffset? AskedAt);

/* Адреса так, как их набирает человек, - к одному виду. Одни правила у API, командной строки и rynda.yml.
   Не годится - ArgumentException со словами для человека */
public static class WatchTargets
{
    public const int MaxTitle = 100, MaxWord = 200, NodePort = 9100;

    public static string Normalize(WatchKind kind, string? text) => kind switch
    {
        WatchKind.Site => Site(text),
        WatchKind.Port or WatchKind.Database => HostPort(text, null),
        _ => HostPort(text, NodePort),
    };

    public static string Database(DatabaseType type, string? text) => HostPort(text, DatabaseKind.Of(type).Port);

    public static bool HasScheme(string? text) => text?.Contains("://", StringComparison.Ordinal) == true;

    public static string Site(string? text)
    {
        var typed = Typed(text, Tr("Введите адрес сайта, например example.org"));
        if (!HasScheme(typed)) typed = "https://" + typed;
        if (!Uri.TryCreate(typed, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || !IsHost(u.IdnHost))
            throw new ArgumentException(Tr("Это не похоже на адрес сайта. Пример: example.org"));
        if (u.UserInfo.Length > 0) throw new ArgumentException(Tr("Логин и пароль в адресе не нужны: адрес виден в Prometheus."));
        if (u.Query.Length > 0 || u.Fragment.Length > 0 || typed.Contains('?') || typed.Contains('#'))
            throw new ArgumentException(Tr("Адрес нужен без знаков ? и #: то, что после них, было бы видно в Prometheus."));
        var full = u.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return full.Length <= 2000 ? full : throw new ArgumentException(Tr("Адрес слишком длинный."));
    }

    public static string HostPort(string? text, int? defaultPort)
    {
        var typed = Typed(text, defaultPort is null ? Tr("Введите адрес и порт, например 192.168.1.5:22") : Tr("Введите адрес, например 192.168.1.10"));
        if (HasScheme(typed)) typed = typed[(typed.IndexOf("://", StringComparison.Ordinal) + 3)..];
        typed = typed.TrimEnd('/');
        string host;
        string? port = null;
        if (typed.StartsWith('['))
        {
            var end = typed.IndexOf(']');
            if (end < 0) throw Bad(defaultPort);
            host = typed[1..end];
            if (typed.Length > end + 1) port = typed[end + 1] == ':' ? typed[(end + 2)..] : throw Bad(defaultPort);
        }
        else if (typed.Count(c => c == ':') > 1) host = typed;      // IPv6 без скобок: порта в нём нет
        else if (typed.Split(':') is [var h, var p]) (host, port) = (h, p);
        else host = typed;
        int number;
        if (port is null) number = defaultPort ?? throw new ArgumentException(Tr("Не хватает порта: укажите его через двоеточие, например 192.168.1.5:22"));
        else if (!int.TryParse(port, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number) || number is < 1 or > 65535)
            throw new ArgumentException(Tr("Порт - число от 1 до 65535."));
        if (!IsHost(host)) throw Bad(defaultPort);
        return (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ip}]" : host.ToLowerInvariant()) + ":" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /* "192.168.1.5:22" - узел и порт отдельно; узел IPv6 без скобок */
    public static (string Host, int Port) Split(string hostPort)
    {
        var colon = hostPort.LastIndexOf(':');
        return (hostPort[..colon].Trim('[', ']'), int.Parse(hostPort[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture));
    }

    public static string Title(string? text, string fallback)
    {
        var t = string.IsNullOrWhiteSpace(text) ? fallback : text.Trim();
        if (t.Length > MaxTitle || t.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))
            throw new ArgumentException(Tr($"Название - до {MaxTitle} знаков, без управляющих и невидимых символов."));
        return t;
    }

    /* Название, пока своего не дали: адрес без схемы и хвостового "/" */
    public static string DefaultTitle(WatchKind kind, string target) =>
        Shorten(kind == WatchKind.Site && Uri.TryCreate(target, UriKind.Absolute, out var u) ? (u.Authority + u.AbsolutePath).TrimEnd('/')
            : kind == WatchKind.Server ? Split(target).Host : target);

    /* Группа ссылок, когда её не назвали. Заведённая на одном языке остаётся той же и на другом */
    public const string LinksRussian = "Ссылки" /* ru */, LinksEnglish = "Links";
    public static string LinksGroup => IsEnglish ? LinksEnglish : LinksRussian;

    public static T? FindGroup<T>(IEnumerable<T> groups, Func<T, string> title, string name) where T : class
    {
        var all = groups.ToList();
        return all.FirstOrDefault(g => string.Equals(title(g), name, StringComparison.OrdinalIgnoreCase))
            ?? (name is LinksRussian or LinksEnglish ? all.FirstOrDefault(g => title(g) is LinksRussian or LinksEnglish) : null);
    }

    public static string Shorten(string s) => s.Length <= MaxTitle ? s : s[..(MaxTitle - 3)] + "...";

    public static WatchOptions Options(WatchKind kind, WatchOptions? o)
    {
        if (o is null) return new WatchOptions();
        if (kind != WatchKind.Site && (o.Status, o.Word) is not (null, null or ""))
            throw new ArgumentException(Tr("Код ответа и слово на странице бывают только у сайта."));
        if (o.Status is < 100 or > 599) throw new ArgumentException(Tr("Код ответа - число от 100 до 599, например 200."));
        if (o.EverySeconds is < WatchOptions.MinEvery or > WatchOptions.MaxEvery)
            throw new ArgumentException(Tr($"Проверять можно раз в {WatchOptions.MinEvery}-{WatchOptions.MaxEvery} секунд."));
        var word = string.IsNullOrWhiteSpace(o.Word) ? null : o.Word.Trim();
        if (word is { Length: > MaxWord } || word?.Any(char.IsControl) == true) throw new ArgumentException(Tr($"Слово на странице - до {MaxWord} знаков в одну строку."));
        return new WatchOptions(o.Status, word, kind != WatchKind.Server && o.EverySeconds == WatchOptions.DefaultEvery ? null : o.EverySeconds);
    }

    static string Typed(string? text, string empty)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) throw new ArgumentException(empty);
        return t.Length <= 2000 && !t.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '"' || c == '@' && !HasScheme(t))
            ? t : throw new ArgumentException(Tr("В адресе лишние знаки."));
    }

    static ArgumentException Bad(int? defaultPort) => new(defaultPort is null
        ? Tr("Это не похоже на адрес с портом. Пример: 192.168.1.5:22") : Tr("Это не похоже на адрес. Пример: 192.168.1.10"));

    static bool IsHost(string host) => host.Length is > 0 and <= 253 && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;
}
