using System.Globalization;
using System.Text;
using Rynda.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Rynda.Config;

public sealed record FileWatch(WatchKind Kind, string Target, string Title, WatchOptions Options, string? Server,
    DatabaseOptions? Database = null, string? PasswordFile = null);
public sealed record FileLink(string Url, string Title, string Group);
public sealed record RyndaFileContent(IReadOnlyList<FileWatch> Watches, IReadOnlyList<FileLink> Links);

/* Ошибки - все сразу и с номером строки: файл правят руками */
public sealed class RyndaFileException(IReadOnlyList<string> problems) : Exception(string.Join("\n", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/* rynda.yml. Разделы sites, ports, servers, databases, links; незнакомое слово - ошибка, а не молчаливый пропуск: опечатка в
   "statsu" иначе означала бы, что сайт проверяется не так, как написано */
public static class RyndaFile
{
    public const int MaxBytes = 512 * 1024, MaxItems = 1000;
    public static string LinksGroup => WatchTargets.LinksGroup;

    public static RyndaFileContent Parse(string text)
    {
        var problems = new List<string>();
        var watches = new List<FileWatch>();
        var links = new List<FileLink>();
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) throw new RyndaFileException([Tr($"Файл больше {MaxBytes / 1024} КБ.")]);
        var yaml = new YamlStream();
        try { yaml.Load(new StringReader(text)); }
        catch (YamlException e) { throw new RyndaFileException([Tr($"Строка {e.Start.Line}: не разобрать YAML. Проверьте отступы и двоеточия.")]); }
        /* Сначала число документов: пустой первый, а записи во втором - это ошибка в файле, а не просьба всё убрать */
        if (yaml.Documents.Count > 1) throw new RyndaFileException([Tr("В файле несколько документов (разделитель ---), нужен один.")]);
        if (yaml.Documents.Count == 0 || IsEmpty(yaml.Documents[0].RootNode)) return new([], []);
        if (yaml.Documents[0].RootNode is not YamlMappingNode root)
            throw new RyndaFileException([Tr("В начале файла нужны разделы: sites, ports, servers, databases, links.")]);

        var seen = new Dictionary<(WatchKind, string), long>();
        foreach (var (key, value) in root.Children)
        {
            var section = (key as YamlScalarNode)?.Value;
            if (section is not ("sites" or "ports" or "servers" or "databases" or "links"))
            {
                problems.Add(Line(key) + Tr($"раздел \"{section}\" незнаком. Бывают sites, ports, servers, databases и links."));
                continue;
            }
            if (IsEmpty(value)) continue;
            if (value is not YamlSequenceNode list) { problems.Add(Line(value) + Tr($"в разделе {section} нужен список: каждая запись с новой строки и дефиса.")); continue; }
            foreach (var node in list.Children)
            {
                if (node is not YamlMappingNode map) { problems.Add(Line(node) + Tr("у записи нужны поля, например: - url: https://example.org")); continue; }
                if (watches.Count + links.Count >= MaxItems) throw new RyndaFileException([Tr($"Записей больше {MaxItems}.")]);
                try
                {
                    if (section == "links") links.Add(Link(map));
                    else
                    {
                        var w = Watch(section, map);
                        if (!seen.TryAdd((w.Kind, w.Target), node.Start.Line)) throw new ArgumentException(Tr($"{w.Target} уже есть в строке {seen[(w.Kind, w.Target)]}."));
                        watches.Add(w);
                    }
                }
                catch (ArgumentException e) { problems.Add(Line(node) + e.Message); }
            }
        }
        var repeated = links.GroupBy(l => l.Url, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null) problems.Add(Tr($"Ссылка {repeated.Key} записана дважды."));
        return problems.Count > 0 ? throw new RyndaFileException(problems) : new(watches, links);
    }

    static FileWatch DatabaseOf(YamlMappingNode map)
    {
        var f = Fields(map, ["name", "type", "address", "user", "password_file", "database", "tls", "warn_connections", "every"], ("password", Tr("пароль в файле не хранят: положите его в отдельный файл и укажите password_file.")));
        if (!DatabaseKind.TryParse(f.GetValueOrDefault("type"), out var type)) throw new ArgumentException(Tr("в поле type нужен вид базы: postgresql, mysql, mariadb, redis или valkey."));
        var target = WatchTargets.Database(type, f.GetValueOrDefault("address") ?? throw new ArgumentException(Tr("у записи нет поля address.")));
        var tls = f.GetValueOrDefault("tls") switch { null or "auto" => DatabaseTls.Auto, "require" => DatabaseTls.Require, "verify" => DatabaseTls.Verify, _ => throw new ArgumentException(Tr("tls - auto, require или verify.")) };
        var options = DatabaseKind.Check(new DatabaseOptions(type, f.GetValueOrDefault("user"), f.GetValueOrDefault("database"), tls, Number(f, "warn_connections") ?? DatabaseOptions.DefaultWarn));
        var password = f.GetValueOrDefault("password_file");
        if (password is not null && !password.StartsWith('/')) throw new ArgumentException(Tr("password_file - полный путь к файлу на сервере Rynda, например /etc/rynda/pg-password."));
        return new(WatchKind.Database, target, WatchTargets.Title(f.GetValueOrDefault("name"), DatabaseKind.Of(type).Short + " " + target),
            WatchTargets.Options(WatchKind.Database, new WatchOptions(EverySeconds: Every(f.GetValueOrDefault("every")))), null, options, password);
    }

    static FileWatch Watch(string section, YamlMappingNode map)
    {
        if (section == "databases") return DatabaseOf(map);
        var kind = section switch { "sites" => WatchKind.Site, "ports" => WatchKind.Port, _ => WatchKind.Server };
        var address = kind == WatchKind.Site ? "url" : "address";
        string[] known = kind switch
        {
            WatchKind.Site => [address, "name", "status", "word", "every"],
            WatchKind.Port => [address, "name", "every"],
            _ => [address, "name", "code", "every"],
        };
        var f = Fields(map, known);
        var target = WatchTargets.Normalize(kind, f.GetValueOrDefault(address) ?? throw new ArgumentException(Tr($"у записи нет поля {address}.")));
        var options = WatchTargets.Options(kind, new WatchOptions(Number(f, "status"), f.GetValueOrDefault("word"), Every(f.GetValueOrDefault("every"))));
        var code = f.GetValueOrDefault("code");
        if (code is not null && !ServerCodes.IsValid(code)) throw new ArgumentException(Tr("code - строчные латинские буквы, цифры, точка, _ и -."));
        return new(kind, target, WatchTargets.Title(f.GetValueOrDefault("name"), WatchTargets.DefaultTitle(kind, target)), options, code);
    }

    static FileLink Link(YamlMappingNode map)
    {
        var f = Fields(map, ["url", "name", "group"]);
        var url = (f.GetValueOrDefault("url") ?? throw new ArgumentException(Tr("у ссылки нет поля url."))).Trim();
        if (!WatchTargets.HasScheme(url)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0 || !u.IsWellFormedOriginalString() || url.Length > 2000)
            throw new ArgumentException(Tr("url - адрес с http или https, без логина и пароля."));
        return new(url, WatchTargets.Title(f.GetValueOrDefault("name"), WatchTargets.Shorten(u.Host)),
            WatchTargets.Title(f.GetValueOrDefault("group"), LinksGroup));
    }

    static Dictionary<string, string> Fields(YamlMappingNode map, string[] known, params (string Name, string Why)[] refused)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in map.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? "";
            if (refused.FirstOrDefault(r => r.Name == name).Why is { } why) throw new ArgumentException(why);
            if (!known.Contains(name)) throw new ArgumentException(Tr($"поле \"{name}\" незнакомо. Бывают: {string.Join(", ", known)}."));
            if (value is not YamlScalarNode scalar) throw new ArgumentException(Tr($"в поле {name} нужно одно значение."));
            if (!IsEmpty(scalar)) result[name] = scalar.Value!;
        }
        return result;
    }

    static int? Number(Dictionary<string, string> f, string name) => !f.TryGetValue(name, out var v) ? null
        : int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new ArgumentException(Tr($"{name} - число."));

    /* "30s", "2m" или просто секунды */
    static int? Every(string? v)
    {
        if (v is null) return null;
        var unit = v[^1] switch { 's' => 1, 'm' => 60, _ => 0 };
        return int.TryParse(unit == 0 ? v : v[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 86400
            ? n * Math.Max(unit, 1) : throw new ArgumentException(Tr("every - как часто проверять: 30s или 2m."));
    }

    static bool IsEmpty(YamlNode node) => node is YamlScalarNode { Value: null or "" } or YamlScalarNode { Style: ScalarStyle.Plain, Value: "~" or "null" };
    static string Line(YamlNode node) => Tr($"Строка {node.Start.Line}: ");

    /* Выгрузка: то же, что понимает Parse. Строки - всегда в двойных кавычках, чтобы "yes", "1.0" и двоеточия остались строками */
    public static string Write(RyndaFileContent content)
    {
        var b = new StringBuilder(Tr("# Что наблюдает Rynda. Положите файл в /etc/rynda/rynda.yml на сервере, где она установлена.\n"));
        void Section(string name, IEnumerable<(string Key, string? Value)[]> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            b.Append('\n').Append(name).Append(":\n");
            foreach (var item in list)
            {
                var first = true;
                foreach (var (key, value) in item)
                {
                    if (value is null) continue;
                    b.Append(first ? "  - " : "    ").Append(key).Append(": ").Append(value).Append('\n');
                    first = false;
                }
            }
        }
        string? Every(WatchOptions o) => o.EverySeconds is { } s ? s % 60 == 0 ? $"{s / 60}m" : $"{s}s" : null;
        IEnumerable<FileWatch> Of(WatchKind k) => content.Watches.Where(w => w.Kind == k);
        Section("sites", Of(WatchKind.Site).Select(w => new (string, string?)[] { ("url", Quote(w.Target)), ("name", Quote(w.Title)),
            ("status", w.Options.Status?.ToString(CultureInfo.InvariantCulture)), ("word", w.Options.Word is { } word ? Quote(word) : null), ("every", Every(w.Options)) }));
        Section("ports", Of(WatchKind.Port).Select(w => new (string, string?)[] { ("address", Quote(w.Target)), ("name", Quote(w.Title)), ("every", Every(w.Options)) }));
        Section("servers", Of(WatchKind.Server).Select(w => new (string, string?)[] { ("address", Quote(w.Target)), ("name", Quote(w.Title)),
            ("code", w.Server is { } c ? Quote(c) : null), ("every", Every(w.Options)) }));
        Section("databases", Of(WatchKind.Database).Select(w => (Watch: w, Db: w.Database!)).Select(x => new (string, string?)[] { ("name", Quote(x.Watch.Title)), ("type", DatabaseKind.Of(x.Db.Type).Code),
            ("address", Quote(x.Watch.Target)), ("user", x.Db.User is { } u ? Quote(u) : null), ("database", x.Db.Name is { } n ? Quote(n) : null),
            ("password_file", x.Watch.PasswordFile is { } file ? Quote(file) : null),
            /* Пароля в выгрузке нет: вместо него - подсказка, куда его положить */
            ("# password_file", x.Watch.PasswordFile is null ? Tr("/etc/rynda/..., в нём одна строка с паролем") : null),
            ("tls", x.Db.Tls == DatabaseTls.Auto ? null : x.Db.Tls.ToString().ToLowerInvariant()),
            ("warn_connections", x.Db.WarnPercent == DatabaseOptions.DefaultWarn ? null : x.Db.WarnPercent.ToString(CultureInfo.InvariantCulture)), ("every", Every(x.Watch.Options)) }));
        Section("links", content.Links.Select(l => new (string, string?)[] { ("url", Quote(l.Url)), ("name", Quote(l.Title)), ("group", Quote(l.Group)) }));
        return b.ToString();
    }

    static string Quote(string s)
    {
        var b = new StringBuilder("\"");
        foreach (var c in s)
            if (c is '"' or '\\') b.Append('\\').Append(c);
            else if (char.IsControl(c)) b.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
            else b.Append(c);
        return b.Append('"').ToString();
    }
}
