using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Проверка сохранённой записи: для базы сначала достаётся пароль - расшифровывается или читается из файла на сервере */
public sealed class WatchRunner(Prober prober, SecretBox secrets)
{
    const int MaxPasswordFile = 4096;

    public Task<ProbeResult> RunAsync(Watch w, TimeSpan timeout, CancellationToken ct = default)
    {
        if (w.Kind != WatchKind.Database) return prober.RunAsync(w.Kind, w.Target, WatchService.OptionsOf(w), timeout, ct);
        string? password;
        try { password = Password(w); }
        catch (SecretsException e)
        {
            return Task.FromResult(new ProbeResult(false, 0) { Failure = ProbeFailure.Login, Say = () => Tr("пароль не прочитался"), Hint = e.Message });
        }
        return prober.RunAsync(w.Target, new DatabaseAccess(WatchService.DatabaseOf(w)!, password), timeout, ct);
    }

    public string? Password(Watch w)
    {
        if (w.SecretFile is not { } path) return w.Secret is { } box ? secrets.Open(w.Id, box) : null;
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: > MaxPasswordFile }) throw new SecretsException(Tr($"Файл {path} слишком большой для пароля."));
            return File.ReadAllText(path).TrimEnd('\r', '\n');
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SecretsException(Tr($"Файл с паролем {path} не читается: {e.Message}"), e); }
    }
}
