using System.Security.Cryptography;
using System.Text;

namespace Rynda.Api.Watches;

public sealed class SecretsOptions
{
    /* Файл с ключом. Не задан - secret.key в папке состояния службы (StateDirectory у systemd), а без неё - в папке данных */
    public string? KeyFile { get; set; }
}

public sealed class SecretsException(string message, Exception? inner = null) : Exception(message, inner);

/* Пароли баз в таблице лежат зашифрованными (AES-256-GCM), ключ - отдельно, в файле на сервере: украденная копия базы Rynda
   без него паролей не даёт. Шифротекст привязан к записи: подставить его в чужую строку не выйдет */
public sealed class SecretBox(Microsoft.Extensions.Options.IOptions<SecretsOptions> options)
{
    const byte Format = 1;
    const int NonceSize = 12, TagSize = 16, KeySize = 32;
    readonly Lock gate = new();
    byte[]? key;

    string KeyFile => options.Value.KeyFile ?? Path.Combine(
        Environment.GetEnvironmentVariable("STATE_DIRECTORY")?.Split(':')[0] is { Length: > 0 } state ? state
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "rynda-api"), "secret.key");

    public byte[] Seal(Guid id, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var box = new byte[1 + NonceSize + TagSize + plain.Length];
        box[0] = Format;
        var nonce = box.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(Key(create: true), TagSize);
        aes.Encrypt(nonce, plain, box.AsSpan(1 + NonceSize + TagSize), box.AsSpan(1 + NonceSize, TagSize), id.ToByteArray());
        return box;
    }

    public string Open(Guid id, byte[] box)
    {
        if (box.Length < 1 + NonceSize + TagSize || box[0] != Format) throw new SecretsException(Tr("Сохранённый пароль повреждён: введите его заново."));
        var plain = new byte[box.Length - 1 - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(Key(create: false), TagSize);
            aes.Decrypt(box.AsSpan(1, NonceSize), box.AsSpan(1 + NonceSize + TagSize), box.AsSpan(1 + NonceSize, TagSize), plain, id.ToByteArray());
        }
        catch (CryptographicException e) { throw new SecretsException(Tr("Ключ паролей на сервере сменился: введите пароль базы заново."), e); }
        return Encoding.UTF8.GetString(plain);
    }

    byte[] Key(bool create)
    {
        lock (gate)
        {
            if (key is not null) return key;
            var path = KeyFile;
            try
            {
                if (!File.Exists(path))
                {
                    if (!create) throw new SecretsException(Tr($"Нет файла с ключом паролей {path}: верните его из копии или введите пароль базы заново."));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    /* Через CreateNew: две службы, запущенные разом, не затрут ключ друг другу */
                    var fresh = RandomNumberGenerator.GetBytes(KeySize);
                    var only = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                    if (!OperatingSystem.IsWindows()) only.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using var f = new FileStream(path, only);
                    f.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(fresh) + "\n"));
                    f.Flush(flushToDisk: true);
                    return key = fresh;
                }
                var saved = Convert.FromBase64String(File.ReadAllText(path).Trim());
                return saved.Length == KeySize ? key = saved : throw new SecretsException(Tr($"Файл с ключом паролей повреждён: {path}"));
            }
            catch (FormatException e) { throw new SecretsException(Tr($"Файл с ключом паролей повреждён: {path}"), e); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SecretsException(Tr($"Ключ паролей негде хранить: {path} недоступен ({e.Message}). Укажите другое место в Secrets__KeyFile."), e);
            }
        }
    }
}
