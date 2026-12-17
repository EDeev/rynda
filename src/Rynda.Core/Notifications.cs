using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rynda.Core;

/* Key - ключ, которым сервер шифрует текст уведомления для этого телефона (PushEnvelope), base64. Приложение старше 2.0 его не шлёт */
public sealed record PushRegistrationRequest([property: JsonRequired] string? FcmToken,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Firing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Resolved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null);

public sealed record NotificationEvent(long Id, string Fingerprint, string AlertName, string Status,
    string? Server, string? Service, string? Severity, string Title, string Body, bool Silent,
    DateTimeOffset StartsAt, DateTimeOffset? EndsAt)
{
    /* Пробное уведомление из настроек: показывается всегда и ни к какому инциденту не ведёт */
    public const string Test = "RyndaTest";
    [JsonIgnore] public bool IsTest => AlertName == Test;

    /* Свои слова - на языке устройства; текст сбоя приходит из правила таким, каким его написали */
    public NotificationEvent Here() => IsTest ? this with { Title = Tr("Уведомления работают"), Body = Tr("Так Rynda сообщит, когда что-то сломается.") }
        : this with { Title = Status == "firing" ? Tr("Проблема") : Tr("В норме") };
}

/* Как уведомления уходят на телефон: direct - через свой Firebase, relay - через сервис Rynda, off - только пока приложение открыто.
   Problem - почему последнее не ушло; ThisDevice - этот телефон подписан */
public sealed record PushInfo(string Mode, string? Problem, bool ThisDevice);
public sealed record PushModeRequest(bool Relay);
/* Чем кончилась пробная отправка; null - ушло */
public sealed record PushTestResult(string? Problem);

/* Текст уведомления в закрытом виде: AES-256-GCM ключом, который знают только сервер человека и его телефон. Firebase и посредник
   видят, что уведомление было, но не о чём оно. Формат: 1 байт версии, 12 байт случайного числа, 16 байт подписи, текст */
public static class PushEnvelope
{
    const byte Version = 1;
    public const int KeySize = 32;
    const int NonceSize = 12, TagSize = 16, Header = 1 + NonceSize + TagSize;
    static readonly byte[] Purpose = "rynda-push-1"u8.ToArray();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(KeySize);

    /* maxLength - сколько знаков base64 влезет. Длинный текст укорачивается, а не теряется, и место для короткого найдётся всегда:
       ошибка здесь остановила бы всю очередь уведомлений */
    public static string Seal(byte[] key, NotificationEvent message, int maxLength)
    {
        static byte[] Plain(NotificationEvent m) => JsonSerializer.SerializeToUtf8Bytes(m, Json);
        static string Cut(string s, int runes) => s.Length <= runes ? s : string.Concat(s.EnumerateRunes().Take(runes));
        var room = maxLength / 4 * 3 - Header;
        var plain = Plain(message);
        /* Считаем целые знаки, а не их половинки: у эмодзи в строке два места, и "половина длины" ничего бы не отрезала */
        for (var runes = message.Body.EnumerateRunes().Count() / 2; plain.Length > room && runes > 8; runes /= 2) plain = Plain(message with { Body = Cut(message.Body, runes) + "..." });
        if (plain.Length > room)
            plain = Plain(message with { Title = Cut(message.Title, 20), Body = Cut(message.Body, 20), AlertName = Cut(message.AlertName, 20), Fingerprint = "", Server = null, Service = null,
                Severity = message.Severity is { } severity ? Cut(severity, 16) : null });   // по ней телефон решает, будить ли ночью

        var box = new byte[Header + plain.Length];
        box[0] = Version;
        RandomNumberGenerator.Fill(box.AsSpan(1, NonceSize));
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(box.AsSpan(1, NonceSize), plain, box.AsSpan(Header), box.AsSpan(1 + NonceSize, TagSize), Purpose);
        return Convert.ToBase64String(box);
    }

    /* null - не для этого телефона, повреждено или новее, чем он понимает */
    public static NotificationEvent? Open(byte[] key, string? text)
    {
        if (text is null || key.Length != KeySize) return null;
        try
        {
            var box = Convert.FromBase64String(text);
            if (box.Length <= Header || box[0] != Version) return null;
            var plain = new byte[box.Length - Header];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(box.AsSpan(1, NonceSize), box.AsSpan(Header), box.AsSpan(1 + NonceSize, TagSize), plain, Purpose);
            return JsonSerializer.Deserialize<NotificationEvent>(plain, Json);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { return null; }
    }
}
