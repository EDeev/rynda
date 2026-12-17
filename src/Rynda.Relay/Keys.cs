using System.Buffers.Text;
using System.Security.Cryptography;

namespace Rynda.Relay;

/* Ключи установок не хранятся: в ключе номер и подпись секретом посредника. Список на диске - только отозванные номера, по
   одному в строке. Потерялся секрет - прежние ключи перестанут подходить, и установки сами возьмут новые */
public sealed class Keys
{
    const string Prefix = "rk1_";
    const int IdSize = 10, SignatureSize = 16;
    readonly byte[] secret;
    readonly string blockedFile;
    readonly TimeProvider time;
    readonly Lock gate = new();
    HashSet<string> blocked = [];
    DateTimeOffset checkedAt;
    DateTime writtenAt;

    public Keys(string directory, TimeProvider time)
    {
        this.time = time;
        blockedFile = Path.Combine(directory, "blocked.txt");
        var file = Path.Combine(directory, "relay.secret");
        if (!File.Exists(file))
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var f = new FileStream(file, options);
            f.Write(RandomNumberGenerator.GetBytes(32));
        }
        secret = File.ReadAllBytes(file);
        if (secret.Length != 32) throw new InvalidOperationException($"Секрет посредника повреждён: {file}");
    }

    public string New()
    {
        Span<byte> key = stackalloc byte[IdSize + SignatureSize];
        RandomNumberGenerator.Fill(key[..IdSize]);
        Sign(key[..IdSize], key[IdSize..]);
        return Prefix + Base64Url.EncodeToString(key);
    }

    /* Номер установки; null - ключ не наш */
    public string? Read(string? key)
    {
        if (key is null || !key.StartsWith(Prefix, StringComparison.Ordinal) || key.Length > 64) return null;
        Span<byte> raw = stackalloc byte[48], expected = stackalloc byte[SignatureSize];
        if (!Base64Url.TryDecodeFromChars(key.AsSpan(Prefix.Length), raw, out var size) || size != IdSize + SignatureSize) return null;
        Sign(raw[..IdSize], expected);
        return CryptographicOperations.FixedTimeEquals(expected, raw[IdSize..size]) ? Convert.ToHexStringLower(raw[..IdSize]) : null;
    }

    void Sign(ReadOnlySpan<byte> id, Span<byte> signature)
    {
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(secret, id, full);
        full[..SignatureSize].CopyTo(signature);
    }

    /* Файл перечитывается сам, не чаще раза в десять секунд */
    public bool IsBlocked(string id)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            if (now - checkedAt >= TimeSpan.FromSeconds(10))
            {
                checkedAt = now;
                var written = File.Exists(blockedFile) ? File.GetLastWriteTimeUtc(blockedFile) : default;
                if (written != writtenAt)
                {
                    blocked = written == default ? [] : File.ReadLines(blockedFile).Select(l => l.Split('#')[0].Trim().ToLowerInvariant()).Where(l => l.Length > 0).ToHashSet();
                    writtenAt = written;
                }
            }
            return blocked.Contains(id);
        }
    }
}
