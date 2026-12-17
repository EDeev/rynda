using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rynda.Core;

/* Код подключения из мастера установки: адрес сервера, одноразовый код на 15 минут и, если сертификат у сервера свой,
   отпечаток его ключа. Одной строкой, которую можно скопировать или набрать: "192.168.1.5:8790#4K7M-92XD-...".
   Для QR - та же строка ссылкой, её открывает и обычная камера телефона */
public sealed record ConnectCode(string Address, string Code, string? Pin)
{
    const string LinkStart = "rynda://connect/";
    /* Без похожих друг на друга знаков; набрали O вместо нуля или I вместо единицы - поймём (алфавит Крокфорда) */
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int CodeLength = 8, PinLength = 16;

    public string Text => $"{Address}#{Groups(Code + Pin)}";
    public string Link => LinkStart + Text;

    static string Groups(string s) => string.Join('-', s.Chunk(4).Select(c => new string(c)));

    public static string NewCode() => RandomNumberGenerator.GetString(Alphabet, CodeLength);

    /* 80 бит отпечатка открытого ключа: подобрать другой ключ с таким же началом нельзя, а набрать руками ещё можно.
       Ключа, а не сертификата: при переезде на другой адрес сертификат выпускается заново с тем же ключом */
    public static string PinOf(X509Certificate2 certificate)
    {
        var hash = SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo());
        var (text, bits, value) = (new char[PinLength], 0, 0);
        for (int i = 0, n = 0; i < PinLength; i++)
        {
            if (bits < 5) (value, bits) = (value << 8 | hash[n++], bits + 8);
            text[i] = Alphabet[value >> (bits - 5) & 31];
            bits -= 5;
            value &= (1 << bits) - 1;
        }
        return new string(text);
    }

    /* Обычный адрес без кода - null. Код есть, но набран не целиком - ArgumentException словами */
    public static ConnectCode? Parse(string? text)
    {
        var typed = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (typed.StartsWith(LinkStart, StringComparison.OrdinalIgnoreCase)) typed = typed[LinkStart.Length..];
        var at = typed.IndexOf('#', StringComparison.Ordinal);
        if (at < 0) return null;
        if (at == 0) throw new ArgumentException(Tr("В коде нет адреса сервера. Скопируйте строку из мастера целиком."), nameof(text));
        var code = Clean(typed[(at + 1)..]);
        if (code is null || code.Length is not (CodeLength or CodeLength + PinLength))
            throw new ArgumentException(Tr("Код набран не целиком. Скопируйте строку из мастера вместе с адресом."), nameof(text));
        return new ConnectCode(typed[..at].TrimEnd('/'), code[..CodeLength], code.Length > CodeLength ? code[CodeLength..] : null);
    }

    /* Приводит набранное к алфавиту; null - есть посторонние знаки */
    public static string? Clean(string? code)
    {
        var s = string.Concat((code ?? "").Where(c => c != '-' && !char.IsWhiteSpace(c))).ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return s.All(c => Alphabet.Contains(c, StringComparison.Ordinal)) ? s : null;
    }
}
