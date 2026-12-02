using System.Text.Json;

namespace Rynda.Client;

/* Где устройство хранит свой токен входа. Окно на телефоне — в защищённом хранилище платформы (Android Keystore —
   реализация в Rynda.App.Android, #23); здесь — общий интерфейс и файл для компьютера и командной строки (как ~/.ssh:
   права только у владельца). Токен привязан к адресу API, который его выдал: на другой адрес (--api чужого сервера)
   он не уходит */
public interface ITokenStore
{
    string? Get();
    void Set(string token);
    void Clear();
}

/* Файл токена не читается или не пишется (права, занят, только для чтения) — сказать словами, а не делать вид,
   что входа нет */
public sealed class TokenStoreException(string message, Exception inner) : Exception(message, inner);

/* Файл с токеном и адресом API, который его выдал: свой файл у каждого адреса (вход в тестовый API не затирает
   основной), права 600 (на Linux и macOS), запись через временный файл с уникальным именем — оборвавшаяся запись или
   два входа сразу не оставят половину токена */
public sealed class FileTokenStore(string directory, Uri api, string prefix = "token") : ITokenStore
{
    sealed record Saved(string Api, string Token);

    string File => Path.Combine(directory, $"{prefix}-{ApiFiles.Suffix(api)}");

    public string? Get()
    {
        Saved? s;
        try
        {
            if (!System.IO.File.Exists(File)) return null;
            s = JsonSerializer.Deserialize<Saved>(System.IO.File.ReadAllText(File), ApiClient.Json);
        }
        catch (JsonException) { return null; }   // старый или испорченный формат — войти заново
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TokenStoreException($"Файл входа не читается ({e.Message}): {File}", e);
        }
        /* Токен другого API — не наш: не отправлять его этому адресу */
        return s is { Token.Length: > 0 } && s.Api == api.AbsoluteUri ? s.Token : null;
    }

    public void Set(string token)
    {
        string? tmp = null;
        try
        {
            DataDirectory.Ensure(directory);
            tmp = $"{File}.{Guid.NewGuid():N}.tmp";
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                if (!OperatingSystem.IsWindows()) System.IO.File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(f, new Saved(api.AbsoluteUri, token), ApiClient.Json);
            }
            System.IO.File.Move(tmp, File, overwrite: true);
            tmp = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TokenStoreException($"Файл входа не записался ({e.Message}): {File}", e);
        }
        finally
        {
            /* Не дописался — временный файл с токеном не оставлять */
            if (tmp is not null) try { System.IO.File.Delete(tmp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        }
    }

    /* Файл — свой у этого API: удаляется целиком (и токен старого формата тоже) */
    public void Clear()
    {
        try { System.IO.File.Delete(File); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TokenStoreException($"Файл входа не удалился ({e.Message}): {File}", e);
        }
    }
}

public sealed class MemoryTokenStore : ITokenStore
{
    string? token;
    public string? Get() => token;
    public void Set(string t) => token = t;
    public void Clear() => token = null;
}

/* Короткий код адреса API для имён файлов: токен и кеш каждого API — в своих файлах */
public static class ApiFiles
{
    public static string Suffix(Uri api) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(api.AbsoluteUri)))[..12];
}

/* Папка данных Rynda — только владельцу (700): там токен, кеш со сведениями о серверах, настройки */
public static class DataDirectory
{
    public static void Ensure(string path)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); return; }
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // не своя папка — оставить как есть
    }
}
