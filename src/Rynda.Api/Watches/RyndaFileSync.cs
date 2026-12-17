using Rynda.Config;

namespace Rynda.Api.Watches;

public sealed class ConfigFileOptions
{
    /* Где лежит rynda.yml. Файла может не быть: тогда всё добавляется в приложении */
    public string Path { get; set; } = "/etc/rynda/rynda.yml";
}

/* Следит за rynda.yml: применяет при запуске и после каждой правки. С ошибкой файл не применяется вовсе - прежние записи
   работают дальше, а причина видна в приложении и в журнале. Файл убрали - убираются и записи из него */
public sealed class RyndaFileSync(IServiceScopeFactory scopes, WatchList list, Microsoft.Extensions.Options.IOptions<ConfigFileOptions> options,
    ILogger<RyndaFileSync> log) : BackgroundService
{
    static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    string? applied;   // что применили в последний раз; null - ещё ничего
    string? problem;   // что не так с тем, что прочитали в последний раз
    bool missed;       // в прошлый раз файла уже не было

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SyncAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning(e, "rynda.yml не применился, повторим"); }
            try { await Task.Delay(Every, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task SyncAsync(CancellationToken ct)
    {
        string text;
        try { text = File.Exists(options.Value.Path) ? await File.ReadAllTextAsync(options.Value.Path, ct) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem(Tr($"Файл {options.Value.Path} не читается: {e.Message}"));
            return;
        }
        /* Файл пропал: может быть, его как раз переписывают. Убираем записи, только если его нет и в следующий раз */
        var gone = !File.Exists(options.Value.Path);
        if (gone && applied is { Length: > 0 } && !missed)
        {
            missed = true;
            return;
        }
        missed = false;
        if (text == applied)
        {
            list.FileProblem = problem;   // файл снова читается - прежняя жалоба на доступ больше не верна
            return;
        }
        RyndaFileContent content;
        try { content = RyndaFile.Parse(text); }
        catch (RyndaFileException e)
        {
            applied = text;   // не повторять одно и то же в журнал; поправят файл - текст будет другим
            Problem(problem = Tr($"В {Path.GetFileName(options.Value.Path)} ошибка, записи из него не обновлены. {string.Join(" ", e.Problems.Take(3))}"));
            return;
        }
        using var scope = scopes.CreateScope();
        try
        {
            var changes = await scope.ServiceProvider.GetRequiredService<WatchService>().ApplyAsync(content, ct);
            if (changes > 0) log.LogInformation("Применён {File}: изменений {Count}", options.Value.Path, changes);
            list.FileProblem = problem = null;
            applied = text;
        }
        catch (WatchException e) { applied = text; Problem(problem = Tr($"{Path.GetFileName(options.Value.Path)} не применён. {e.Message}")); }
    }

    void Problem(string text)
    {
        if (list.FileProblem != text) log.LogWarning("{Problem}", text);
        list.FileProblem = text;
    }
}
