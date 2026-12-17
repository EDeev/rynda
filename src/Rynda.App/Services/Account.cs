using Rynda.Client;

namespace Rynda.App.Services;

public sealed record SignInResult(bool MustChangePassword);

/* Вход в аккаунт. Окно ноутбука показывает свой экран входа; на телефоне вход делают родные диалоги Android
   (MainActivity.Account.cs), а после него токен лежит в том же TokenHolder. */
public interface IAccount
{
    bool IsSignedIn { get; }
    Task<SignInResult> SignInAsync(string password, CancellationToken ct = default);
    Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default);
    /* Вход по коду подключения на найденный сервер; password - придуманный пароль, если сервер его просит */
    Task PairAsync(FoundServer server, string? password, CancellationToken ct = default) => throw new NotSupportedException();
    Task SignOutAsync(CancellationToken ct = default);

    /* API отверг токен: забыть его на устройстве, чтобы без нового входа (и без сети) не войти «по старой памяти».
       Возвращает, почему забыть не вышло (тогда токен не используется хотя бы до перезапуска); null — забыт */
    string? ForgetToken() => null;
}

/* Хранилище, которое забывает именно отвергнутый токен: окно ноутбука подхватывает токен командной строки и стереть
   его не может (вход командной строки независим) — тогда отвергнутое значение запоминается и больше не подхватывается */
public interface ITokenRejection
{
    void Reject(string token);
}

/* Хранилище токена, которое платформа подменяет: на ноутбуке — файл (FileTokenStore), на телефоне — шифрованное
   хранилище Android. Остальной код держит один TokenHolder и не знает, что внутри. */
public sealed class TokenHolder : ITokenStore, ITokenRejection
{
    ITokenStore inner = new MemoryTokenStore();

    public void Use(ITokenStore store) => inner = store;
    public string? Get() => inner.Get();
    public void Set(string token) => inner.Set(token);
    public void Clear() => inner.Clear();

    public void Reject(string token)
    {
        if (inner is ITokenRejection rejection) rejection.Reject(token);
        else inner.Clear();
    }
}

/* Токен окна ноутбука: свой файл token, а если его нет — токен командной строки (cli-token), как раньше делал
   DesktopAlerts. Вход окна пишет в свой файл; выход стирает только его: вход командной строки окно не трогает. */
public sealed class DesktopTokenStore(string directory, Uri api) : ITokenStore, ITokenRejection
{
    readonly FileTokenStore own = new(directory, api);
    readonly FileTokenStore cli = new(directory, api, "cli-token");
    string RejectedFile => Path.Combine(directory, $"rejected-token-{ApiFiles.Suffix(api)}");

    /* Отвергнутые API токены не подхватываются — ни свой, ни командной строки (после нового входа командной строки
       в cli-token будет уже другой токен). Отметки копятся: второй отзыв не снимает запрет с первого */
    public string? Get()
    {
        var rejected = Rejected();
        if (own.Get() is { } mine && !rejected.Contains(Fingerprint(mine))) return mine;
        return cli.Get() is { } shared && !rejected.Contains(Fingerprint(shared)) ? shared : null;
    }

    public void Set(string token) => own.Set(token);
    public void Clear() => own.Clear();

    public void Reject(string token)
    {
        if (own.Get() == token) own.Clear();
        try
        {
            DataDirectory.Ensure(directory);
            var all = Rejected();
            all.Add(Fingerprint(token));
            File.WriteAllLines(RejectedFile, all.TakeLast(50));   // старые отметки не нужны: такие токены давно заменены
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TokenStoreException(Tr($"Отметка об отозванном входе не записалась ({e.Message}): {RejectedFile}"), e);
        }
    }

    /* Отметки не читаются — токен не используется: лучше спросить вход, чем принять отвергнутый */
    List<string> Rejected()
    {
        try
        {
            // Нет вовсе — отметок нет; есть, но не читается (права, не файл) — ошибка, а не «можно»
            return Path.Exists(RejectedFile)
                ? File.ReadAllLines(RejectedFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TokenStoreException(Tr($"Отметки об отозванном входе не читаются ({e.Message}): {RejectedFile}"), e);
        }
    }

    static string Fingerprint(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
}

/* Вход через API: устройство называется «<компьютер> · окно», платформа desktop */
public sealed class ApiAccount(ApiClient api, ITokenStore tokens, SettingsStore settings, ApiRyndaData? data = null) : IAccount
{
    public bool IsSignedIn
    {
        get
        {
            try { return tokens.Get() is { } token && !rejected.Contains(token); }
            catch (TokenStoreException) { return false; }
        }
    }

    public async Task<SignInResult> SignInAsync(string password, CancellationToken ct = default)
    {
        var login = await api.LoginAsync(password, Device, "desktop", Installation(), ct);
        return new SignInResult(login.MustChangePassword);
    }

    static string Device => Tr($"{Environment.MachineName} · окно");

    Guid Installation()
    {
        var configuration = settings.Load().Settings;
        if (configuration.InstallationId is { } known) return known;
        var fresh = Guid.NewGuid();
        settings.Save(configuration with { InstallationId = fresh });
        return fresh;
    }

    public Task PairAsync(FoundServer server, string? password, CancellationToken ct = default) =>
        server.PairAsync(password, Device, "desktop", Installation(), new DesktopTokenStore(Path.GetDirectoryName(settings.FilePath)!, server.Api), ct: ct);

    public Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default) =>
        api.ChangePasswordAsync(current, @new, ct);

    readonly HashSet<string> rejected = [];   // отвергнутые токены: не используются, даже если стереть их не вышло

    public string? ForgetToken()
    {
        try
        {
            if (tokens.Get() is not { } token) return null;
            rejected.Add(token);
            if (tokens is ITokenRejection rejection) rejection.Reject(token);
            else tokens.Clear();
            return null;
        }
        catch (TokenStoreException e)
        {
            return Tr($"Сохранённый вход удалить не удалось: {e.Message}");
        }
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        try { await api.LogoutAsync(ct); }
        finally { data?.ClearCache(); }   // сохранённые сведения — удалить при любом исходе
    }
}

/* Для образцов данных (снимки, тесты): по умолчанию «вошёл»; signedIn = false показывает экран входа */
public sealed class FixtureAccount(bool signedIn = true) : IAccount
{
    public bool IsSignedIn => signedIn;
    public Task<SignInResult> SignInAsync(string password, CancellationToken ct = default) => Task.FromResult(new SignInResult(false));
    public Task ChangePasswordAsync(string current, string @new, CancellationToken ct = default) => Task.CompletedTask;
    public Task SignOutAsync(CancellationToken ct = default) => Task.CompletedTask;
}
