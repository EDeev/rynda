using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Rynda.Core;

/* Язык текстов для человека. В коде текст написан по-русски и обёрнут в Tr: он же - ключ словаря Lang/en.json. Нет перевода -
   остаётся русский. У подстановок ключ - строка с {0}, {1}: порядок слов в переводе может быть своим.
   Полноту словаря и то, что строки обёрнуты, проверяет LanguageTests */
public static class L
{
    public const string Russian = "ru", English = "en";

    static readonly AsyncLocal<string?> scoped = new();
    static string usual = Russian;
    static readonly Lazy<Dictionary<string, string>> english = new(() =>
    {
        using var file = typeof(L).Assembly.GetManifestResourceStream("en.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(file)!;
    });

    /* Язык этого запроса, а без него - приложения или службы целиком */
    public static string Language => scoped.Value ?? usual;
    public static bool IsEnglish => Language == English;

    /* "en-US", "EN" - английский; остальное - русский */
    public static string Known(string? language) => language?.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase) == true ? English : Russian;

    /* Заголовок Accept-Language: "de, en;q=0.9, ru;q=0" - знакомый язык с наибольшим весом; нет такого - null */
    public static string? FromHeader(string? header) => (header ?? "").Split(',').Select(part =>
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            var code = pieces[0].Split('-')[0].ToLowerInvariant();
            var weight = pieces.Skip(1).FirstOrDefault(p => p.StartsWith("q=", StringComparison.OrdinalIgnoreCase)) is { } q
                ? double.TryParse(q[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 0 : 1;
            return (Code: code, Weight: weight);
        }).Where(x => x.Code is Russian or English && x.Weight > 0).OrderByDescending(x => x.Weight).Select(x => x.Code).FirstOrDefault();

    public static void Use(string? language) => usual = Known(language);

    /* Даты и числа: "17 декабря" и "2,4", "17 December" и "2.4" */
    public static CultureInfo Culture => IsEnglish ? CultureInfo.InvariantCulture : russian.Value;
    static readonly Lazy<CultureInfo> russian = new(() =>
    {
        try { return CultureInfo.GetCultureInfo("ru-RU"); }
        catch (CultureNotFoundException)
        {
            /* Служба собрана без данных ОС о языках (InvariantGlobalization): от русского ей нужна запятая в числах */
            var own = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            (own.NumberFormat.NumberDecimalSeparator, own.NumberFormat.NumberGroupSeparator) = (",", "\u00a0");
            return CultureInfo.ReadOnly(own);
        }
    });
    public static string Decimal(string invariant) => IsEnglish ? invariant : invariant.Replace('.', ',');

    /* До конца текущего запроса: сервер отвечает каждому на его языке */
    public static void UseHere(string? language) => scoped.Value = language is null ? null : Known(language);

    public static string Tr(string text) => IsEnglish && english.Value.TryGetValue(text, out var found) ? found : text;

    /* Данные демо: названия серверов и сайтов, в том числе составные "Магазин · Веб-сервер" */
    public static string Sample(string text) => string.Join(" · ", text.Split(" · ").Select(p => Tr("demo:" + p) is var t && t.StartsWith("demo:", StringComparison.Ordinal) ? p : t));

    public static string Tr(Text text) => text.Finish();

    /* "5 серверов", "5 servers": само число не пишется. Ключ - три русские формы через черту, перевод - две */
    public static string Plural(long n, string one, string few, string many)
    {
        if (IsEnglish && english.Value.TryGetValue($"{one}|{few}|{many}", out var found) && found.Split('|') is { Length: 2 } forms) return Math.Abs(n) == 1 ? forms[0] : forms[1];
        var (tens, last) = (Math.Abs(n) % 100, Math.Abs(n) % 10);
        return tens is > 10 and < 20 ? many : last == 1 ? one : last is >= 2 and <= 4 ? few : many;
    }

    /* Собирает ключ и значения из $"..." */
    [InterpolatedStringHandler]
    public readonly struct Text(int literalLength, int formattedCount)
    {
        readonly StringBuilder key = new(literalLength + formattedCount * 3);
        readonly List<object?> values = new(formattedCount);

        public void AppendLiteral(string s) => key.Append(s.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
        public void AppendFormatted<T>(T value, int alignment = 0, string? format = null)
        {
            key.Append('{').Append(values.Count);
            if (alignment != 0) key.Append(',').Append(alignment);
            if (format is not null) key.Append(':').Append(format);
            key.Append('}');
            values.Add(value);
        }
        public void AppendFormatted<T>(T value, string? format) => AppendFormatted(value, 0, format);
        public void AppendFormatted(ReadOnlySpan<char> value) => AppendFormatted(value.ToString());

        internal string Finish() => string.Format(Culture, Tr(key.ToString()), [.. values]);
    }
}
