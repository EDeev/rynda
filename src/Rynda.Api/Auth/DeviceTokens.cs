using System.Security.Cryptography;
using System.Text;

namespace Rynda.Api.Auth;

/* Токен устройства: «rynda_» + 256 случайных бит в base64url. Префикс — чтобы токен узнавался в журналах и сканерами
   секретов. В базе — только SHA-256: украденная копия базы не даёт войти. Медленный хеш здесь не нужен — 256 случайных
   бит не перебрать, а проверка токена идёт на каждом запросе */
public static class DeviceTokens
{
    public const string Prefix = "rynda_";
    const int Bytes = 32;
    static readonly int Length = Prefix.Length + (Bytes * 8 + 5) / 6;   // 6 + 43

    public static string New() => Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(Bytes))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /* Явный мусор отсекается без обращения к базе */
    public static bool LooksValid(string token) =>
        token.Length == Length && token.StartsWith(Prefix, StringComparison.Ordinal)
        && token.AsSpan(Prefix.Length).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") < 0;
}
