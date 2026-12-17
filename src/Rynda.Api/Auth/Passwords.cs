using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Data;

namespace Rynda.Api.Auth;

/* Стоимость Argon2id. По умолчанию — 64 МБ памяти и 3 прохода: на старом четырёхъядерном A10-7400P это доли секунды на вход — владельцу
   незаметно, а перебор украденного хеша дорог. Тесты ставят дешевле (appsettings тестов), иначе прогон шёл бы минутами */
public sealed class Argon2Options
{
    public int MemoryKiB { get; set; } = 64 * 1024;
    public int Iterations { get; set; } = 3;
    public int Parallelism { get; set; } = 1;
}

/* Хеш пароля в формате PHC: $argon2id$v=19$m=65536,t=3,p=1$<соль>$<хеш> — параметры хранятся вместе с хешем, поэтому
   смена стоимости в будущем не ломает уже сохранённый пароль.
   Хеши считаются строго по одному: пачка параллельных входов иначе заняла бы по 64 МБ каждый и уронила службу
   (потолок памяти — 400 МБ) и нагрела бы сервер. Владельцу очередь незаметна: попыток больше десяти всё равно не пустит
   ограничение (LoginThrottle) */
public sealed class PasswordHasher(IOptions<Argon2Options> options)
{
    const int SaltBytes = 16, HashBytes = 32;
    readonly SemaphoreSlim one = new(1, 1);

    public async Task<string> HashAsync(string password, CancellationToken ct = default)
    {
        var o = options.Value;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = await ComputeAsync(password, salt, o.MemoryKiB, o.Iterations, o.Parallelism, HashBytes, ct);
        return $"$argon2id$v=19$m={o.MemoryKiB},t={o.Iterations},p={o.Parallelism}${B64(salt)}${B64(hash)}";
    }

    /* Неверный формат хеша — false, а не исключение: сломанная запись в базе означает «не пускать», а не 500 */
    public async Task<bool> VerifyAsync(string password, string phc, CancellationToken ct = default)
    {
        var parts = phc.Split('$');   // "", "argon2id", "v=19", "m=…,t=…,p=…", соль, хеш
        if (parts.Length != 6 || parts[1] != "argon2id" || parts[2] != "v=19") return false;
        var prm = parts[3].Split(',').Select(p => p.Split('=')).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => int.TryParse(g.First()[1], out var v) ? v : -1);
        /* Потолок параметров: испорченная запись с m=4000000 не должна съесть всю память при каждом входе */
        if (!prm.TryGetValue("m", out var m) || !prm.TryGetValue("t", out var t) || !prm.TryGetValue("p", out var p)
            || m is <= 0 or > 256 * 1024 || t is <= 0 or > 20 || p is <= 0 or > 8) return false;   // m ≤ 256 МБ: потолок службы — 400 МБ
        byte[] salt, expected;
        try { salt = FromB64(parts[4]); expected = FromB64(parts[5]); }
        catch (FormatException) { return false; }
        if (salt.Length < 8 || expected.Length is < 16 or > 64) return false;
        var actual = await ComputeAsync(password, salt, m, t, p, expected.Length, ct);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    async Task<byte[]> ComputeAsync(string password, byte[] salt, int memoryKiB, int iterations, int parallelism, int length,
        CancellationToken ct)
    {
        await one.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                using var a = new Argon2id(Encoding.UTF8.GetBytes(password))
                {
                    Salt = salt, MemorySize = memoryKiB, Iterations = iterations, DegreeOfParallelism = parallelism,
                };
                return a.GetBytes(length);
            }, ct);
        }
        finally
        {
            /* 64 МБ на один хеш: вход бывает раз в недели, а сборщик мусора держал бы эту память за службой. Отдаём сразу */
            if (memoryKiB >= 16 * 1024) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            one.Release();
        }
    }

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');
    static byte[] FromB64(string s) => Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
}

public sealed class PasswordOptions
{
    /* Временный пароль живёт сутки: если его увидели (вывод команды, история терминала), окно для чужого входа — узкое */
    public TimeSpan TemporaryLifetime { get; set; } = TimeSpan.FromHours(24);
}

/* Пароль входа — один на все устройства: хеш, временный ли, до какого времени действует временный (docs/api-design.md §2).
   Лежит в auth_secrets, отдельно от общих настроек */
public sealed record StoredPassword(string Hash, bool Temporary, DateTimeOffset ChangedAt, DateTimeOffset? ExpiresAt)
{
    /* Временный без срока (ручная правка записи) — считается истёкшим: защита по умолчанию — «не пускать» */
    public bool Expired(DateTimeOffset now) => Temporary && (ExpiresAt is not { } e || now >= e);
}

/* Одноразовый код подключения (rynda-setup code): в базе - только хеш, живёт 15 минут, подошёл - стирается. Код даёт тот, у кого
   есть root на сервере: он и так может сбросить пароль */
public sealed record StoredCode(string Hash, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

public sealed class PairingCodes(RyndaDb db, PasswordHasher hasher, TimeProvider time)
{
    public const string Key = "pairing";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string> NewAsync(CancellationToken ct = default)
    {
        var code = Rynda.Core.ConnectCode.NewCode();
        var now = time.GetUtcNow();
        var value = JsonSerializer.Serialize(new StoredCode(await hasher.HashAsync(code, ct), now, now + Lifetime), Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth_secrets (key, value, updated_at) VALUES ({Key}, {value}::jsonb, {now})
            ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at
            """, ct);
        return code;
    }

    public async Task<StoredCode?> GetAsync(CancellationToken ct = default) =>
        await db.AuthSecrets.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(ct) is { } value
        && JsonSerializer.Deserialize<StoredCode>(value, Json) is { } code && time.GetUtcNow() < code.ExpiresAt ? code : null;

    /* Код забирает первый: внутри транзакции входа; false - его уже использовали или выдали новый */
    public async Task<bool> UseAsync(StoredCode code, CancellationToken ct = default) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM auth_secrets WHERE key = {Key} AND value->>'hash' = {code.Hash}", ct) == 1;
}

public sealed class PasswordStore(RyndaDb db, TimeProvider time, IOptions<PasswordOptions> options)
{
    public const string Key = "password";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<StoredPassword?> GetAsync(CancellationToken ct = default)
    {
        var row = await db.AuthSecrets.AsNoTracking().FirstOrDefaultAsync(s => s.Key == Key, ct);
        return row is null ? null : JsonSerializer.Deserialize<StoredPassword>(row.Value, Json);
    }

    /* Внутри транзакции: строка пароля блокируется до её конца — смена пароля, сброс и вход не перекрещиваются
       (вход, начатый со старым паролем, не успеет выдать токен после смены) */
    public async Task<StoredPassword?> GetLockedAsync(bool forUpdate, CancellationToken ct = default)
    {
        var sql = forUpdate
            ? "SELECT * FROM auth_secrets WHERE key = {0} FOR UPDATE"
            : "SELECT * FROM auth_secrets WHERE key = {0} FOR SHARE";
        var row = await db.AuthSecrets.FromSqlRaw(sql, Key).AsNoTracking().SingleOrDefaultAsync(ct);   // ключ уникален
        return row is null ? null : JsonSerializer.Deserialize<StoredPassword>(row.Value, Json);
    }

    public async Task SetAsync(string hash, bool temporary, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var value = JsonSerializer.Serialize(
            new StoredPassword(hash, temporary, now, temporary ? now + options.Value.TemporaryLifetime : null), Json);
        var row = await db.AuthSecrets.FirstOrDefaultAsync(s => s.Key == Key, ct);
        if (row is null) db.AuthSecrets.Add(new AuthSecret { Key = Key, Value = value, UpdatedAt = now });
        else { row.Value = value; row.UpdatedAt = now; }
        await db.SaveChangesAsync(ct);
    }
}
