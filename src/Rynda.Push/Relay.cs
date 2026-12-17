using System.Text.Json.Serialization;

namespace Rynda.Push;

/* Язык посредника. Он передаёт уведомление в Firebase за установку, у которой нет своего ключа Firebase, и не видит, что внутри:
   текст зашифрован ключом телефона (Rynda.Core.PushEnvelope) */
public static class RelayApi
{
    public const string Url = "https://lightearth.ru/rynda/push/";
    public const string Register = "v1/installations", Push = "v1/push";

    /* Уведомление Firebase - не больше 4 КБ вместе с именами полей */
    public const int MaxSealed = 3600;
}

/* Ключ установки: выдаётся один раз и дальше предъявляется с каждым уведомлением */
public sealed record RelayKey(string Key);

/* Token - адрес телефона в Firebase. Sealed - зашифрованный текст, у приложения старше 2.0 его нет. Id - номер события: по нему телефон
   берёт текст у своего сервера, если закрытый не пришёл или не открылся */
public sealed record RelayMessage(string? Token, int Ttl, string? Sealed = null, long? Id = null);

/* Code: unregistered, invalid_key, blocked, limit, invalid, unavailable */
public sealed record RelayProblem(string Code, string Detail);

[JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RelayKey)), JsonSerializable(typeof(RelayMessage)), JsonSerializable(typeof(RelayProblem))]
public sealed partial class RelayJson : JsonSerializerContext;
