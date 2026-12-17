using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

/* Подставной редактор для снимков листа "Добавить": проверка отвечает сразу, ничего не записывается */
sealed class SampleEditor(bool bad) : IEditor
{
    static readonly DateTimeOffset At = new(2026, 12, 2, 7, 0, 0, TimeSpan.Zero);
    public static readonly IReadOnlyList<WatchEntry> Items =
    [
        new(Guid.NewGuid(), WatchKind.Site, "Мой сайт", "https://example.org/", new(), null, false, 1, new WatchState(true, 142, null, At)),
        new(Guid.NewGuid(), WatchKind.Site, "Магазин", "https://shop.example.org/", new(), null, true, 1, new WatchState(false, null, "порт 443 не отвечает", At)),
        new(Guid.NewGuid(), WatchKind.Database, "Основная", "192.168.1.5:5432", new(), null, false, 1, new WatchState(true, 4, null, At, new(18, 100, 2576980378, null, "PostgreSQL 18.1")), new DatabaseOptions(DatabaseType.PostgreSql, "rynda"), true),
        new(Guid.NewGuid(), WatchKind.Database, "Магазин", "203.0.113.20:3306", new(), null, true, 1, new WatchState(false, null, "имя или пароль не подошли", At), new DatabaseOptions(DatabaseType.MySql, "rynda"), true),
        new(Guid.NewGuid(), WatchKind.Port, "SSH домашнего сервера", "192.168.1.5:22", new(), null, false, 1, new WatchState(true, 3, null, At)),
    ];

    public static void Show(AddViewModel m, string mode)
    {
        if (mode == "edit") { m.Edit(Items[0]); return; }
        m.Open(mode switch { "pick" => null, "port" => AddKind.Port, "server" => AddKind.Server, "link" => AddKind.Link, "db" => AddKind.Database, _ => AddKind.Site });
        if (mode == "pick") return;
        m.Address = mode switch { "port" => "192.168.1.5:22", "server" => "192.168.1.10", "link" => "hosting.example.com", "db" => "192.168.1.5", _ => "example.org" };
        if (mode != "link") m.CheckCommand.Execute(null);
    }

    public Task<CheckResult> CheckAsync(CheckRequest request, CancellationToken ct = default) => Task.FromResult(bad
        ? new CheckResult(false, "https://example.org/", [new(StepState.Ok, "Адрес найден"), new(StepState.Bad, "Порт 443 не отвечает", "Проверьте, что сервер включён и порт открыт в файрволе.")])
        : request.Kind switch
        {
            WatchKind.Site => new CheckResult(true, "https://example.org/", [new(StepState.Ok, "Адрес найден"), new(StepState.Ok, "Страница открылась за 142 мс"), new(StepState.Ok, "Сертификат действует до 14.03.2027")], "Мой сайт"),
            WatchKind.Port => new CheckResult(true, "192.168.1.5:22", [new(StepState.Ok, "Порт 22 отвечает за 3 мс")]),
            WatchKind.Database => new CheckResult(true, "192.168.1.5:5432", [new(StepState.Ok, "Порт 5432 отвечает"), new(StepState.Ok, "Имя и пароль подошли"), new(StepState.Ok, "PostgreSQL 18.1, соединений 18 из 100, размер 2,4 ГБ")]),
            _ => new CheckResult(true, "192.168.1.10:9100", [new(StepState.Ok, "Служба на сервере отвечает"), new(StepState.Ok, "Вижу 4 ядра, 8 ГБ памяти, диск 120 ГБ")], Server: "home"),
        });

    public Task AddAsync(NewWatch request, CancellationToken ct = default) => Task.CompletedTask;
    public Task EditAsync(WatchEntry entry, EditWatch edit, CancellationToken ct = default) => Task.CompletedTask;
    public Task RemoveAsync(WatchEntry entry, CancellationToken ct = default) => Task.CompletedTask;
    public Task SaveLinkAsync(Guid id, CatalogItemEntry? item, string url, string title, string? group, CancellationToken ct = default) => Task.CompletedTask;
    public Task RemoveLinkAsync(CatalogItemEntry item, CancellationToken ct = default) => Task.CompletedTask;
    public Task RenameServerAsync(string code, string title, CancellationToken ct = default) => Task.CompletedTask;
    public Task HideServerAsync(string code, CancellationToken ct = default) => Task.CompletedTask;
    public Task<string?> SourceAsync(string target, CancellationToken ct = default) => Task.FromResult<string?>("192.168.1.5");
    public Task<string> ExportAsync(CancellationToken ct = default) => Task.FromResult("");
    public Task<PushInfo> PushAsync(CancellationToken ct = default) => Task.FromResult(new PushInfo("relay", null, true));
    public Task<PrometheusInfo> PrometheusAsync(CancellationToken ct = default) => Task.FromResult(new PrometheusInfo("127.0.0.1", true, true, 4, 12, true, At));
}
