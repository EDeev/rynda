using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Rynda.Core;

namespace Rynda.Tests;

/* Английский язык: каждый текст обёрнут в Tr и есть в словаре src/Rynda.Core/Lang/en.json */
public sealed partial class LanguageTests
{
    [GeneratedRegex("[а-яёА-ЯЁ]")] private static partial Regex Cyrillic();
    [GeneratedRegex(@"\{(\d+)[^{}]*\}")] private static partial Regex Place();

    static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rynda.slnx"))) dir = dir.Parent;
        return dir!.FullName;
    }

    static IEnumerable<string> Sources(string pattern) => Directory.EnumerateFiles(Path.Combine(Root(), "src"), pattern, SearchOption.AllDirectories)
        .Where(f => !f.Contains("/obj/") && !f.Contains("/bin/") && !f.Contains("/Migrations/")).Order(StringComparer.Ordinal);

    static bool IsText(ExpressionSyntax e) => e is InterpolatedStringExpressionSyntax || e.IsKind(SyntaxKind.StringLiteralExpression);
    static IEnumerable<ExpressionSyntax> Leaves(ExpressionSyntax e) => e is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.AddExpression) ? Leaves(b.Left).Concat(Leaves(b.Right)) : [e];

    /* Тот же ключ, который в работе собирает L.Text */
    static string Key(ExpressionSyntax argument)
    {
        var leaves = Leaves(argument).ToList();
        if (leaves.All(l => l.IsKind(SyntaxKind.StringLiteralExpression))) return string.Concat(leaves.Select(l => ((LiteralExpressionSyntax)l).Token.ValueText));
        var (key, n) = (new System.Text.StringBuilder(), 0);
        foreach (var part in leaves.SelectMany(l => l is InterpolatedStringExpressionSyntax i ? i.Contents : default(SyntaxList<InterpolatedStringContentSyntax>)))
            if (part is InterpolatedStringTextSyntax t) key.Append(t.TextToken.ValueText.Replace("{{", "{").Replace("}}", "}").Replace("{", "{{").Replace("}", "}}"));
            else if (part is InterpolationSyntax hole) key.Append('{').Append(n++).Append(hole.AlignmentClause is { } a ? "," + a.Value : "").Append(hole.FormatClause is { } f ? ":" + f.FormatStringToken.ValueText : "").Append('}');
        return key.ToString();
    }

    /* Где русский текст и должен остаться русским. Строка кода - и причина */
    static readonly (string Where, string Why)[] Stays =
    [
        ("Rynda.Relay/", "посредник говорит с серверами, а не с людьми"), ("Rynda.Push/", "причины для журнала, человеку их пересказывает PushSender"),
        ("Core/AppInfo.cs", "метка, с ней сравнивают"), ("Core/L.cs", "сам механизм"), ("Setup/Ui.cs", "ответы, которые печатает человек"),
    ];

    static (List<(string Key, string Where)> Keys, List<string> Bare) Scan()
    {
        var (keys, bare) = (new List<(string, string)>(), new List<string>());
        foreach (var file in Sources("*.cs"))
        {
            var name = Path.GetRelativePath(Path.Combine(Root(), "src"), file).Replace('\\', '/');
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), new CSharpParseOptions(LanguageVersion.Preview));
            string At(SyntaxNode n) => $"{name}:{n.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            var wrapped = new HashSet<SyntaxNode>();
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var (method, args) = (call.Expression.ToString().Split('.')[^1], call.ArgumentList.Arguments);
                if (method == "Tr" && args.Count == 1 && Leaves(args[0].Expression).All(IsText))
                {
                    keys.Add((Key(args[0].Expression), At(call)));
                    foreach (var leaf in Leaves(args[0].Expression)) wrapped.Add(leaf);
                }
                if (method is "Plural" or "Count" && args.Count == 4 && args.Skip(1).All(a => a.Expression.IsKind(SyntaxKind.StringLiteralExpression)))
                {
                    keys.Add((string.Join('|', args.Skip(1).Select(a => ((LiteralExpressionSyntax)a.Expression).Token.ValueText)), At(call)));
                    foreach (var a in args.Skip(1)) wrapped.Add(a.Expression);
                }
                if (method.StartsWith("Log", StringComparison.Ordinal) && call.Expression is MemberAccessExpressionSyntax)   // журнал службы - по-русски
                    foreach (var text in call.DescendantNodes().OfType<ExpressionSyntax>().Where(IsText)) wrapped.Add(text);
            }
            if (Stays.Any(s => name.Contains(s.Where, StringComparison.Ordinal))) continue;
            foreach (var text in tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>().Where(IsText).Where(t => !wrapped.Contains(t)))
                if (text is LiteralExpressionSyntax l ? Cyrillic().IsMatch(l.Token.ValueText) : ((InterpolatedStringExpressionSyntax)text).Contents.OfType<InterpolatedStringTextSyntax>().Any(t => Cyrillic().IsMatch(t.TextToken.ValueText)))
                    if (!text.Parent!.ToFullString().Contains("ru:", StringComparison.Ordinal) && !(text.SyntaxTree.GetText().Lines[text.GetLocation().GetLineSpan().StartLinePosition.Line].ToString().Contains("/* ru */", StringComparison.Ordinal)))
                        bare.Add($"{At(text)} {text}");
        }
        foreach (var file in Sources("*.axaml"))
            foreach (var value in XDocument.Load(file).Descendants().SelectMany(e => e.Attributes().Select(a => a.Value).Concat(e.Nodes().OfType<XText>().Select(t => t.Value))).Where(v => Cyrillic().IsMatch(v)))
                if (value.StartsWith("{l:Tr '", StringComparison.Ordinal) && value.EndsWith("'}", StringComparison.Ordinal)) keys.Add((value[7..^2].Replace(@"\\", @"\"), Path.GetFileName(file)));
                else bare.Add($"{Path.GetFileName(file)} {value}");
        return (keys, bare);
    }

    static Dictionary<string, string> Dictionary() => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Root(), "src", "Rynda.Core", "Lang", "en.json")))!;

    [Fact]
    public void Every_text_is_wrapped_and_translated()
    {
        var (keys, bare) = Scan();
        var english = Dictionary();
        var missing = keys.Where(k => Cyrillic().IsMatch(k.Key) && !english.ContainsKey(k.Key)).DistinctBy(k => k.Key).ToList();
        if (Environment.GetEnvironmentVariable("RYNDA_LANG_DUMP") is { } dump)
            File.WriteAllText(dump, JsonSerializer.Serialize(missing.Select(m => new[] { m.Key, m.Where }), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.True(bare.Count == 0, $"Не обёрнуты в Tr ({bare.Count}):\n" + string.Join('\n', bare.Take(60)));
        Assert.True(missing.Count == 0, $"Нет в en.json ({missing.Count}):\n" + string.Join('\n', missing.Take(60).Select(m => $"{m.Where} {m.Key}")));
        var used = keys.Select(k => k.Key).ToHashSet();
        var extra = english.Keys.Where(k => !used.Contains(k) && !k.StartsWith("demo:", StringComparison.Ordinal)).ToList();
        Assert.True(extra.Count == 0, $"В en.json лишнее ({extra.Count}):\n" + string.Join('\n', extra.Take(40)));
    }

    /* Правила алертов на двух языках отличаются только словами, демо переведено целиком */
    [Fact]
    public void Rules_and_demo_have_both_languages()
    {
        string[] Lines(string name) => File.ReadAllLines(Path.Combine(Root(), "packaging", "server", name)).Where(l => !l.TrimStart().StartsWith('#') && !l.Contains("summary:") && !l.Contains("description:") && !l.Contains("threshold:")).ToArray();
        Assert.Equal(Lines("rynda-rules.yml"), Lines("rynda-rules.en.yml"));
        Assert.DoesNotMatch(Cyrillic(), File.ReadAllText(Path.Combine(Root(), "packaging", "server", "rynda-rules.en.yml")));
        var english = Dictionary();
        static IEnumerable<string> Texts(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Texts(p.Value)), JsonValueKind.Array => e.EnumerateArray().SelectMany(Texts),
            JsonValueKind.String => e.GetString()!.Split(" · "), _ => [],
        };
        var missing = Directory.EnumerateFiles(Path.Combine(Root(), "src", "Rynda.App", "Demo"), "*.json").SelectMany(f => Texts(JsonDocument.Parse(File.ReadAllText(f)).RootElement))
            .Where(t => Cyrillic().IsMatch(t) && !english.ContainsKey("demo:" + t)).Distinct().ToList();
        Assert.True(missing.Count == 0, string.Join('\n', missing));
    }

    [Fact]
    public void English_is_used_where_it_is_chosen()
    {
        try
        {
            L.UseHere("en-US,en;q=0.9");
            Assert.Equal(("Servers", "5 servers", "1 server"), (L.Tr("Серверы"), $"5 {L.Plural(5, "сервер", "сервера", "серверов")}", $"1 {L.Plural(1, "сервер", "сервера", "серверов")}"));
            var (port, name) = (5432, "Redis");
            Assert.Equal("something other than Redis responds on port 5432", L.Tr($"на порту {port} отвечает не {name}"));
            Assert.Equal("2.4\u00a0GB", DatabaseKind.Size(2_576_980_378));
            Assert.Equal("неизвестный текст {x}", L.Tr("неизвестный текст {x}"));
            Assert.Equal("{скобки} 5", L.Tr($"{{скобки}} {5}"));
            Assert.Equal("Shop · Web server", L.Sample("Магазин · Веб-сервер"));
        }
        finally { L.UseHere(null); }
        Assert.Equal(("Серверы", "5 серверов"), (L.Tr("Серверы"), $"5 {L.Plural(5, "сервер", "сервера", "серверов")}"));
        Assert.Equal("ru", L.Known("de"));
    }

    [Theory]
    [InlineData("en", "en"), InlineData("en-US,en;q=0.9", "en"), InlineData("de,en;q=0.9", "en"), InlineData("en;q=0,ru;q=1", "ru"), InlineData("en;q=0.5, ru;q=0.8", "ru")]
    [InlineData("de", null), InlineData("", null), InlineData(null, null), InlineData("en;q=x", null), InlineData("enx", null)]
    public void Header_chooses_the_heaviest_known_language(string? header, string? language) => Assert.Equal(language, L.FromHeader(header));

    /* Числа и даты внутри текста - по выбранному языку, а не по настройкам системы */
    [Fact]
    public void Values_follow_the_language_and_not_the_system()
    {
        var system = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("th-TH");
            var day = new DateTime(2026, 12, 17);
            L.UseHere("en");
            Assert.Equal("{2.5} 2026-12-17", L.Tr($"{{{2.5}}} {day:yyyy-MM-dd}"));
            L.UseHere("ru");
            Assert.Equal("{2,5} 2026-12-17", L.Tr($"{{{2.5}}} {day:yyyy-MM-dd}"));
        }
        finally
        {
            L.UseHere(null);
            System.Globalization.CultureInfo.CurrentCulture = system;
        }
    }

    /* Ошибка кеша проходит после удачной записи и на английском */
    [Fact]
    public void Cache_recovers_in_english()
    {
        var dir = Directory.CreateTempSubdirectory("rynda-lang").FullName;
        try
        {
            L.UseHere("en");
            var blocked = Path.Combine(dir, "cache");
            File.WriteAllText(blocked, "");   // на месте папки - файл: писать некуда
            var cache = new Rynda.Client.ResponseCache(Path.Combine(blocked, "c.db"));
            Assert.False(cache.Put("servers", 1, DateTimeOffset.UtcNow));
            Assert.StartsWith("the cache was not written", cache.LastError);
            File.Delete(blocked);
            Assert.True(cache.Put("servers", 1, DateTimeOffset.UtcNow));
            Assert.Null(cache.LastError);
        }
        finally
        {
            L.UseHere(null);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    /* В базе заголовок один на всех, читает его каждый на своём языке; чужие слова не трогаем */
    [Fact]
    public void Incident_titles_are_stored_once_and_read_in_any_language()
    {
        try
        {
            L.UseHere("en");
            var (service, node) = (Rynda.Api.Incidents.IncidentTitle.Service("postgres"), Rynda.Api.Incidents.IncidentTitle.Node("dorm"));
            Assert.Equal(("Сервис postgres недоступен", "Узел dorm недоступен"), (service, node));
            Assert.Equal(("Service postgres is down", "Node dorm is down"), (Rynda.Api.Incidents.IncidentTitle.Here(service), Rynda.Api.Incidents.IncidentTitle.Here(node)));
            Assert.Equal("Мало места на dorm", Rynda.Api.Incidents.IncidentTitle.Here("Мало места на dorm"));
        }
        finally { L.UseHere(null); }
        Assert.Equal("Узел dorm недоступен", Rynda.Api.Incidents.IncidentTitle.Here("Узел dorm недоступен"));
    }

    /* Подстановки те же, кириллицы и длинных тире нет, число форм верное */
    [Fact]
    public void Translations_are_well_formed()
    {
        var bad = new List<string>();
        foreach (var (key, text) in Dictionary())
        {
            static string[] Places(string s) => Place().Matches(s.Replace("{{", "").Replace("}}", "")).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
            if (!Places(key).SequenceEqual(Places(text))) bad.Add("подстановки: " + key);
            if (Cyrillic().IsMatch(text)) bad.Add("кириллица: " + text);
            if (text.Contains('—') || text.Contains('–') || text.Contains('«') || text.Contains('→')) bad.Add("знаки: " + text);
            if (key.Count(c => c == '|') == 2 && !key.Contains(' ') && text.Split('|').Length != 2) bad.Add("формы: " + key);
        }
        Assert.True(bad.Count == 0, string.Join('\n', bad.Take(60)));
    }
}
