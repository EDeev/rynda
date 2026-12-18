using System.Data;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Catalog;
using Rynda.Api.Data;
using Rynda.Api.Metrics;
using Rynda.Config;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Отказ словами: код, заголовок и пояснение уходят клиенту как есть */
public sealed class WatchException(int status, string code, string title, string detail) : Exception(detail)
{
    public string Code => code;
    public IResult Result => Problems.Of(status, code, title, Message);

    internal static WatchException Bad(string detail) => new(400, "invalid_request", Tr("Неверный запрос"), detail);
    internal static WatchException NotFound() => new(404, "watch_not_found", Tr("Запись не найдена"), Tr("Её уже убрали с другого устройства."));
    internal static WatchException Changed() => new(409, "conflict", Tr("Изменено на другом устройстве"), Tr("Запись успели изменить. Обновите данные и повторите."));
    internal static WatchException Managed() => new(409, "managed_by_file", Tr("Запись из файла"), Tr("Эта запись из rynda.yml, она меняется в файле на сервере."));
    internal static WatchException Found() => new(409, "found_in_prometheus", Tr("База из Prometheus"), Tr("Эту базу Rynda нашла в Prometheus по экспортёру. Она пропадёт из списка, когда экспортёр уберут из Prometheus."));
    internal static WatchException PasswordNeeded() => new(400, "password_needed", Tr("Нужен пароль"), Tr("Введите пароль базы ещё раз: сохранённый не отправляется на новый адрес и с другим именем."));
    internal static WatchException Exists(string title) => new(409, "watch_exists", Tr("Уже добавлено"), Tr($"Этот адрес уже есть в списке: {title}."));
}

/* Добавление, правка и удаление того, за чем следит Rynda. Все записи - под одной блокировкой таблицы: две одинаковые
   цели с двух устройств не появятся */
public sealed class WatchService(RyndaDb db, WatchList list, Prober prober, WatchRunner runner, SecretBox secrets, IResolver resolver, PromLayouts layouts, MetricsService metrics, TimeProvider time)
{
    public const int MaxWatches = 500;

    // ---------- проверка до сохранения ----------

    public async Task<CheckResult> CheckAsync(CheckRequest request, CancellationToken ct)
    {
        var (target, options) = Read(request.Kind, request.Target, request.Options, request.Database);
        if (request.Kind == WatchKind.Database)
        {
            var database = Database(request.Database);
            var password = request.Password;
            if (string.IsNullOrEmpty(password) && request.WatchId is { } id && await db.Watches.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, ct) is { } saved)
                password = SameLogin(saved, target, database) ? Password(saved) : throw WatchException.PasswordNeeded();
            var answer = await prober.RunAsync(target, new DatabaseAccess(database, password), TimeSpan.FromSeconds(12), ct);
            return new CheckResult(answer.Up, target, DatabaseSteps(target, database, answer));
        }
        /* Вместе обе попытки укладываются в срок, который ждёт приложение (15 с) */
        var result = await prober.RunAsync(request.Kind, target, options, TimeSpan.FromSeconds(8), ct);
        /* Адрес без https: сайт может работать и по http. Пробуем, только если по https не удалось соединиться */
        if (request.Kind == WatchKind.Site && !WatchTargets.HasScheme(request.Target) && result.Failure is ProbeFailure.Connect or ProbeFailure.Tls)
        {
            var plain = "http" + target["https".Length..];
            if (await prober.RunAsync(request.Kind, plain, options, TimeSpan.FromSeconds(5), ct) is { Failure: not (ProbeFailure.Connect or ProbeFailure.Dns or ProbeFailure.Http) } http)
                (target, result) = (plain, http);
        }
        var steps = Steps(request.Kind, target, result);
        string? server = null, title = result.PageTitle;
        if (request.Kind == WatchKind.Server)
        {
            server = await NewCodeAsync(result.NodeName, target, ct);
            title = null;
            if (await OtherWatcherAsync(target) is { } job)
                steps.Add(new CheckStep(StepState.Warn, Tr("Этот сервер Prometheus уже видит"), Tr($"Он есть в задании {job}. Добавлять второй раз не нужно: он уже в списке серверов.")));
        }
        return new CheckResult(result.Up, target, steps, title, server);
    }

    static List<CheckStep> Steps(WatchKind kind, string target, ProbeResult r)
    {
        var steps = new List<CheckStep>();
        void Ok(string text) => steps.Add(new CheckStep(StepState.Ok, text));
        void Bad() => steps.Add(new CheckStep(StepState.Bad, Capital(r.Problem ?? Tr("Не отвечает")), r.Hint));
        var ms = Tr($"{Math.Max(1, Math.Round(r.Seconds * 1000)):0} мс");
        if (kind == WatchKind.Site)
        {
            if (r.Failure == ProbeFailure.Dns) { Bad(); return steps; }
            Ok(Tr("Адрес найден"));
            if (r.Up) Ok(Tr($"Страница открылась за {ms}"));
            else Bad();
            if (r.CertExpiresAt is { } cert && r.Failure != ProbeFailure.Tls) Ok(Tr($"Сертификат действует до {cert.UtcDateTime:dd.MM.yyyy}"));
            else if (r.Up && target.StartsWith("http://", StringComparison.Ordinal))
                steps.Add(new CheckStep(StepState.Warn, Tr("Сайт открывается без шифрования"), Tr("По https он не ответил, поэтому проверяться будет по http.")));
            return steps;
        }
        if (!r.Up) { Bad(); return steps; }
        if (kind == WatchKind.Port) { Ok(Tr($"Порт {WatchTargets.Split(target).Port} отвечает за {ms}")); return steps; }
        Ok(Tr("Служба на сервере отвечает"));
        if (r.Hardware is { } hardware) Ok(Tr("Вижу ") + hardware);
        return steps;
    }

    static List<CheckStep> DatabaseSteps(string target, DatabaseOptions o, ProbeResult r)
    {
        var steps = new List<CheckStep>();
        var port = WatchTargets.Split(target).Port;
        if (r.Failure is not (ProbeFailure.Dns or ProbeFailure.Connect)) steps.Add(new(StepState.Ok, Tr($"Порт {port} отвечает")));
        if (!r.Up)
        {
            steps.Add(new(StepState.Bad, Capital(r.Problem ?? Tr("Не отвечает")), r.Hint));
            return steps;
        }
        steps.Add(new(StepState.Ok, o.User is null ? Tr("База отвечает") : Tr("Имя и пароль подошли")));
        if (r.Database is { Note: { } note })
            steps.Add(new(StepState.Warn, note, o.Type switch
            {
                DatabaseType.PostgreSql => Tr($"Добавить можно и так. Чтобы видеть всё, выполните: GRANT pg_monitor TO {o.User};"),
                DatabaseType.MySql when note.Contains(DatabaseProber.ReplicaState, StringComparison.Ordinal) => Tr($"Добавить можно и так. Чтобы видеть всё, дайте пользователю {o.User} права PROCESS и REPLICATION CLIENT, а в MariaDB ещё SLAVE MONITOR (все ON *.*)"),
                DatabaseType.MySql => Tr($"Добавить можно и так. Чтобы видеть всё, дайте пользователю {o.User} право PROCESS ON *.*"),
                _ => Tr($"Добавить можно и так. Чтобы видеть всё, выполните: ACL SETUSER {o.User ?? "rynda"} +info"),
            }));
        if (r.IsAdmin) steps.Add(new(StepState.Warn, Tr("Это учётная запись администратора"), Tr("Для наблюдения хватит меньших прав: безопаснее завести для Rynda отдельного пользователя.")));
        if (r.Database is { } d)
            steps.Add(new(StepState.Ok, string.Join(", ", new[] { d.Version, d.Connections is { } c ? Tr($"соединений {c}") + (d.MaxConnections is { } m ? Tr($" из {m}") : "") : null,
                d.SizeBytes is { } b ? Tr("размер ") + DatabaseKind.Size(b) : null }.OfType<string>())));
        return steps;
    }

    /* Тот же сервер и то же имя - можно взять сохранённый пароль. Иначе его пришлось бы отправить неизвестно куда */
    static bool SameLogin(Watch w, string target, DatabaseOptions o) => w.Target == target && w.DbType == o.Type && w.DbUser == o.User && (w.DbTls ?? DatabaseTls.Auto) <= o.Tls;

    string? Password(Watch w)
    {
        try { return runner.Password(w); }
        catch (SecretsException e) { throw WatchException.Bad(e.Message); }
    }

    static DatabaseOptions Database(DatabaseOptions? o)
    {
        try { return DatabaseKind.Check(o); }
        catch (ArgumentException e) { throw WatchException.Bad(e.Message); }
    }

    /* С какого адреса Rynda приходит к этой цели */
    public async Task<SourceResponse> SourceAsync(string? target)
    {
        try { return new SourceResponse(await Prober.SourceAsync(resolver, WatchTargets.HostPort(target, 9), CancellationToken.None)); }
        catch (ArgumentException e) { throw WatchException.Bad(e.Message); }
    }

    static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /* Код нового сервера: его собственное имя, а не вышло - адрес. Занят - добавляется номер. Там, где Prometheus различает
       серверы по адресу, код может быть только из адреса */
    async Task<string> NewCodeAsync(string? nodeName, string target, CancellationToken ct)
    {
        var host = WatchTargets.Split(target).Host;
        var byAddress = ServerCodes.From(target) ?? "server";
        if (await ByAddressAsync()) return byAddress;
        var wanted = nodeName is null or "localhost" ? byAddress : ServerCodes.From(nodeName.Split('.')[0]) ?? byAddress;
        var taken = (await db.Servers.AsNoTracking().Select(s => s.Name).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        if (!taken.Contains(wanted)) return wanted;
        for (var n = 2; ; n++)
            if ($"{(wanted.Length > 60 ? wanted[..60] : wanted)}-{n}" is var next && !taken.Contains(next)) return next;
    }

    /* Задание, в котором Prometheus уже опрашивает эту службу без нашего участия; null - такого нет */
    async Task<string?> OtherWatcherAsync(string target)
    {
        try { return await metrics.JobOfAsync(target); }
        catch (PrometheusUnavailableException) { return null; }
    }

    // ---------- запись ----------

    static (string Target, WatchOptions Options) Read(WatchKind kind, string? target, WatchOptions? options, DatabaseOptions? database = null)
    {
        if (!Enum.IsDefined(kind)) throw WatchException.Bad(Tr("Вид записи: site, port, server или database."));
        if (kind != WatchKind.Database && database is not null) throw WatchException.Bad(Tr("Поля базы данных бывают только у вида database."));
        try { return (kind == WatchKind.Database ? WatchTargets.Database(Database(database).Type, target) : WatchTargets.Normalize(kind, target), WatchTargets.Options(kind, options)); }
        catch (ArgumentException e) { throw WatchException.Bad(e.Message); }
    }

    static string Title(string? title, string fallback)
    {
        try { return WatchTargets.Title(title, fallback); }
        catch (ArgumentException e) { throw WatchException.Bad(e.Message); }
    }

    public async Task<(WatchEntry Entry, bool Created)> AddAsync(NewWatch request, CancellationToken ct)
    {
        var (target, options) = Read(request.Kind, request.Target, request.Options, request.Database);
        var database = request.Kind == WatchKind.Database ? Database(request.Database) : null;
        var title = Title(request.Title, WatchTargets.DefaultTitle(request.Kind, target));
        if (request.Id == Guid.Empty) throw WatchException.Bad(Tr("Нужен непустой UUID."));
        var id = request.Id ?? Guid.NewGuid();
        await using var tx = await LockAsync(ct);
        /* Повтор после обрыва связи: запись уже есть. Если в форме успели что-то поменять, сохраняется последнее */
        if (await db.Watches.SingleOrDefaultAsync(w => w.Id == id, ct) is { } mine)
        {
            if (mine.Managed) throw WatchException.Managed();
            if (mine.Kind != request.Kind) throw WatchException.Changed();
            if ((mine.Target, mine.Title, OptionsOf(mine), DatabaseOf(mine)) == (target, title, options, database) && string.IsNullOrEmpty(request.Password)) return (Entry(mine), false);
            await ChangeAsync(mine, target, title, options, database, request.Password, ct);
            await SaveAsync(tx, ct);
            _ = FirstCheckAsync(mine);
            return (Entry(mine), false);
        }
        if (await db.Watches.SingleOrDefaultAsync(w => w.Kind == request.Kind && w.Target == target, ct) is { } same) throw WatchException.Exists(same.Title);
        if (await db.Watches.CountAsync(ct) >= MaxWatches) throw WatchException.Bad(Tr($"Записей не больше {MaxWatches}."));
        var row = new Watch
        {
            Id = id, Kind = request.Kind, Title = title, Target = target, Status = options.Status, Word = options.Word,
            EverySeconds = options.EverySeconds, CreatedAt = time.GetUtcNow(),
        };
        if (row.Kind == WatchKind.Server) row.Server = await PutServerAsync(request.Server, target, title, ct);
        if (database is not null) Put(row, database, Seal(id, request.Password));
        db.Watches.Add(row);
        await SaveAsync(tx, ct);
        if (row.Server is { } code) metrics.Expect(code);
        _ = FirstCheckAsync(row);
        return (Entry(row), true);
    }

    public async Task<WatchEntry> EditAsync(Guid id, EditWatch edit, CancellationToken ct)
    {
        if ((edit.Title, edit.Target, edit.Options, edit.Database, edit.Password) is (null, null, null, null, null)) throw WatchException.Bad(Tr("Укажите, что поменять: title, target, options, database или password."));
        await using var tx = await LockAsync(ct);
        var row = await FindAsync(id, edit.Version, ct);
        var database = edit.Database ?? DatabaseOf(row);
        var (target, options) = Read(row.Kind, edit.Target ?? row.Target, edit.Options ?? OptionsOf(row), database);
        await ChangeAsync(row, target, edit.Title is null ? row.Title : Title(edit.Title, row.Title), options, database, edit.Password, ct);
        await SaveAsync(tx, ct);
        _ = FirstCheckAsync(row);
        return Entry(row);
    }

    async Task ChangeAsync(Watch row, string target, string title, WatchOptions options, DatabaseOptions? database, string? password, CancellationToken ct)
    {
        if (database is not null)
        {
            database = Database(database);
            /* Сохранённый пароль уходит только туда, куда его вводили: новый адрес, имя или ослабленное шифрование - вводят заново */
            if (string.IsNullOrEmpty(password) && row.Secret is not null && !SameLogin(row, target, database)) throw WatchException.PasswordNeeded();
            Put(row, database, string.IsNullOrEmpty(password) ? row.Secret : Seal(row.Id, password));
            list.Forget(row.Id);
        }
        if (target != row.Target)
        {
            if (await db.Watches.SingleOrDefaultAsync(w => w.Id != row.Id && w.Kind == row.Kind && w.Target == target, ct) is { } other) throw WatchException.Exists(other.Title);
            list.Forget(row.Id);
        }
        if (row.Server is { } code)
        {
            var server = await db.Servers.FindAsync([code], ct);
            /* Где серверы различаются по адресу, код - это и есть адрес: переехал сервер - переезжает и его строка, на то же место */
            if (target != row.Target && await ByAddressAsync() && ServerCodes.From(target) is { } moved && moved != code)
            {
                if (await db.Watches.AnyAsync(w => w.Server == moved, ct)) throw WatchException.Exists(moved);
                if (await db.Servers.FindAsync([moved], ct) is { } known) (known.Title, known.NeedsTitle, known.Hidden) = (title, false, false);
                else db.Servers.Add(new Server { Name = moved, Title = title, Sort = server?.Sort ?? 1 });
                if (server is not null) db.Servers.Remove(server);
                row.Server = moved;
                metrics.Forget(code);
                metrics.Expect(moved);
            }
            else if (server is not null && title != row.Title) (server.Title, server.NeedsTitle) = (title, false);
        }
        (row.Target, row.Title, row.Status, row.Word, row.EverySeconds) = (target, title, options.Status, options.Word, options.EverySeconds);
        row.Version++;
    }

    static void Put(Watch row, DatabaseOptions o, byte[]? secret) =>
        (row.DbType, row.DbUser, row.DbName, row.DbTls, row.DbWarnPercent, row.Secret) = (o.Type, o.User, o.Name, o.Tls, o.WarnPercent, secret);

    byte[]? Seal(Guid id, string? password)
    {
        if (string.IsNullOrEmpty(password)) return null;
        if (password.Length > 512) throw WatchException.Bad(Tr("Пароль - до 512 знаков."));
        try { return secrets.Seal(id, password); }
        catch (SecretsException e) { throw new WatchException(503, "secret_key_unavailable", Tr("Пароль негде сохранить"), e.Message); }
    }

    async Task<bool> ByAddressAsync() => (await layouts.GetAsync()).ServerLabel == "instance";

    public async Task RemoveAsync(Guid id, long version, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var row = await FindAsync(id, version, ct);
        db.Watches.Remove(row);
        await DropServerAsync(row.Server, ct);
        await SaveAsync(tx, ct);
        if (row.Server is { } code) metrics.Forget(code);
    }

    async Task<Watch> FindAsync(Guid id, long version, CancellationToken ct)
    {
        var row = await db.Watches.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (row is null) throw await FoundAsync(id) is not null ? WatchException.Found() : WatchException.NotFound();
        if (row.Managed) throw WatchException.Managed();
        return row.Version == version ? row : throw WatchException.Changed();
    }

    /* Строка сервера появляется сразу с названием: иначе до первого опроса человек не увидел бы, что добавилось */
    async Task<string> PutServerAsync(string? wanted, string target, string title, CancellationToken ct)
    {
        var code = wanted is { Length: > 0 } ? wanted : await NewCodeAsync(null, target, ct);
        if (!ServerCodes.IsValid(code)) throw WatchException.Bad(Tr("Код сервера - строчные латинские буквы, цифры, точка, _ и -."));
        if (await ByAddressAsync()) code = ServerCodes.From(target) ?? throw WatchException.Bad(Tr("Из этого адреса не получается код сервера."));
        if (await db.Watches.AnyAsync(w => w.Server == code, ct)) throw WatchException.Exists(code);
        if (await db.Servers.FindAsync([code], ct) is { } known) (known.Title, known.NeedsTitle, known.Hidden) = (title, false, false);
        else db.Servers.Add(new Server { Name = code, Title = title, Sort = (await db.Servers.MaxAsync(s => (int?)s.Sort, ct) ?? 0) + 1 });
        return code;
    }

    async Task DropServerAsync(string? code, CancellationToken ct)
    {
        if (code is not null && await db.Servers.FindAsync([code], ct) is { } server) db.Servers.Remove(server);
    }

    async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> LockAsync(CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE watches IN SHARE ROW EXCLUSIVE MODE", ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    async Task SaveAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        list.Invalidate();
        metrics.Invalidate();
    }

    /* Первая проверка сразу после записи, не дожидаясь Prometheus: в списке тут же видно, отвечает ли */
    async Task FirstCheckAsync(Watch row)
    {
        if (row.Kind == WatchKind.Server) return;
        try
        {
            var (result, at) = (await runner.RunAsync(row, Prober.Timeout), time.GetUtcNow());
            list.Report(row.Id, () => StateOf(result, at));
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    // ---------- чтение ----------

    public async Task<WatchesResponse> ReadAsync(CancellationToken ct)
    {
        var items = (await list.GetAsync(ct)).Select(Entry).ToList();
        items.AddRange((await FoundAsync()).Select(Entry));
        return new WatchesResponse(items, list.Connected, list.FileProblem);
    }

    /* Сколько список добавленного ждёт базы из Prometheus. Не дождался - отдаёт прежние, их загрузка продолжается для следующего раза */
    public static readonly TimeSpan FoundWait = TimeSpan.FromSeconds(4);

    /* Базы из Prometheus. Он не ответил или отвечает медленно - список того, что добавлено в Rynda, нужен всё равно, а найденные
       не пропадают: остаются из последнего удачного ответа (не старше суток), без состояния */
    async Task<IReadOnlyList<FoundDatabase>> FoundAsync()
    {
        var load = metrics.FoundDatabasesAsync();
        try
        {
            if (await Task.WhenAny(load, Task.Delay(FoundWait, time)) == load) return (await load).Items;
            _ = load.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (PrometheusUnavailableException) { }
        if (metrics.LastFound is not { } last || time.GetUtcNow() - last.At >= TimeSpan.FromDays(1)) return [];
        /* Сервер могли скрыть уже после того ответа */
        var hidden = await db.Servers.AsNoTracking().Where(s => s.Hidden).Select(s => s.Name).ToListAsync();
        return last.Items.Where(d => d.Server is null || !hidden.Contains(d.Server)).Select(d => d with { State = null }).ToList();
    }

    /* Найденная база - только для просмотра. Managed - для приложений 2.0, которые не знают Found. Код сервера не отдаём:
       приложение ищет по нему запись самого сервера, и база заняла бы её место */
    static WatchEntry Entry(FoundDatabase d) => new(d.Id, WatchKind.Database, d.Title, d.Instance, new WatchOptions(), null, Managed: true, Version: 0,
        d.State, new DatabaseOptions(d.Type), Found: true);

    /* Найденная база по номеру: для графика и для отказа в правке */
    public async Task<FoundDatabase?> FoundAsync(Guid id) => (await FoundAsync()).FirstOrDefault(d => d.Id == id);

    WatchEntry Entry(Watch w) => new(w.Id, w.Kind, w.Title, w.Target, OptionsOf(w), w.Server, w.Managed, w.Version, Fresh(w), DatabaseOf(w), w.Secret is not null || w.SecretFile is not null);

    /* Итог давней проверки ничего не говорит о том, что сейчас: Prometheus мог перестать приходить */
    WatchState? Fresh(Watch w) => list.State(w.Id) is { } s && time.GetUtcNow() - s.At < TimeSpan.FromSeconds(Math.Max(300, 4 * (w.EverySeconds ?? WatchOptions.DefaultEvery))) ? s : null;

    internal static WatchOptions OptionsOf(Watch w) => new(w.Status, w.Word, w.EverySeconds);
    internal static WatchState StateOf(ProbeResult r, DateTimeOffset at) => new(r.Up, r.Up || r.Status is not null ? Math.Max(1, Math.Round(r.Seconds * 1000)) : null, r.Problem, at, r.Database);

    internal static DatabaseOptions? DatabaseOf(Watch w) => w.DbType is { } type
        ? new(type, w.DbUser, w.DbName, w.DbTls ?? DatabaseTls.Auto, w.DbWarnPercent ?? DatabaseOptions.DefaultWarn) : null;

    // ---------- rynda.yml ----------

    /* Всё добавленное - одним файлом. Ссылки - все из каталога, с названиями групп */
    public async Task<string> ExportAsync(CancellationToken ct)
    {
        var watches = await db.Watches.AsNoTracking().OrderBy(w => w.CreatedAt).ThenBy(w => w.Id).ToListAsync(ct);
        var groups = await db.CatalogGroups.AsNoTracking().Where(g => g.DeletedAt == null).ToDictionaryAsync(g => g.Id, ct);
        var links = await db.CatalogItems.AsNoTracking().Where(i => i.DeletedAt == null).OrderBy(i => i.Sort).ThenBy(i => i.Id).ToListAsync(ct);
        return RyndaFile.Write(new RyndaFileContent(
            watches.Select(w => new FileWatch(w.Kind, w.Target, w.Title, OptionsOf(w), w.Server, DatabaseOf(w), w.SecretFile)).ToList(),
            links.Select(l => (Link: l, Group: l.GroupId is { } g && groups.TryGetValue(g, out var row) ? row : null))
                .OrderBy(x => x.Group?.Sort ?? int.MaxValue).DistinctBy(x => x.Link.Url)
                .Select(x => new FileLink(x.Link.Url, x.Link.Title, x.Group?.Title ?? RyndaFile.LinksGroup)).ToList()));
    }

    /* Применить файл: чего нет - добавить, что изменилось - поправить, что из файла пропало - убрать. Добавленное в приложении
       не трогается; совпал адрес - запись переходит под управление файла. Возвращает число изменений */
    public async Task<int> ApplyAsync(RyndaFileContent content, CancellationToken ct)
    {
        await using var tx = await LockAsync(ct);
        var rows = await db.Watches.ToListAsync(ct);
        var byAddress = content.Watches.Any(w => w.Kind == WatchKind.Server) && await ByAddressAsync();
        /* Код сервера из файла; null - в файле не указан, годится любой */
        string? Code(FileWatch w) => w.Kind != WatchKind.Server ? null : byAddress ? ServerCodes.From(w.Target) : w.Server;
        Watch? Row(FileWatch w) => rows.SingleOrDefault(r => r.Kind == w.Kind && r.Target == w.Target && (Code(w) is not { } code || r.Server == code));
        var codes = content.Watches.Select(Code).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var matched = content.Watches.Select(Row).OfType<Watch>().ToHashSet();
        var changes = 0;
        var gone = new List<string>();

        /* Сначала убрать лишнее, потом добавлять: сервер с тем же кодом и новым адресом - это замена, а не вторая запись */
        foreach (var row in rows.Where(r => !matched.Contains(r)))
        {
            var replaced = row.Server is { } c && codes.Contains(c) && row.Managed || content.Watches.Any(w => w.Kind == row.Kind && w.Target == row.Target);
            if (!row.Managed && !replaced) continue;
            changes++;
            if (row.Adopted && !replaced)
            {
                TakePassword(row);
                (row.Managed, row.Adopted, row.SecretFile) = (false, false, null);
                row.Version++;
                continue;
            }
            db.Watches.Remove(row);
            if (row.Server is { } code && !codes.Contains(code))
            {
                gone.Add(code);
                await DropServerAsync(code, ct);
            }
        }
        await db.SaveChangesAsync(ct);

        var added = new List<string>();
        foreach (var w in content.Watches)
        {
            if (Row(w) is { } row && matched.Contains(row))
            {
                if (row.Server is { } code && row.Title != w.Title && await db.Servers.FindAsync([code], ct) is { } server) (server.Title, server.NeedsTitle) = (w.Title, false);
                if (!row.Managed) row.Adopted = true;
                (row.Title, row.Status, row.Word, row.EverySeconds, row.Managed) = (w.Title, w.Options.Status, w.Options.Word, w.Options.EverySeconds, true);
                Describe(row, w);
                if (db.Entry(row).State == EntityState.Modified) row.Version++;
                continue;
            }
            /* Кем была эта запись до правки файла: сервер узнаётся по коду (он мог переехать), остальное - по адресу. Была добавлена
               в приложении - новая об этом помнит */
            var before = Code(w) is { } own && rows.FirstOrDefault(r => r.Server == own) is { } byCode ? byCode
                : rows.FirstOrDefault(r => r.Kind == w.Kind && r.Target == w.Target && (r.Server is null || !codes.Contains(r.Server)));
            var fresh = new Watch
            {
                Id = Guid.NewGuid(), Kind = w.Kind, Target = w.Target, Title = w.Title, Status = w.Options.Status, Word = w.Options.Word, EverySeconds = w.Options.EverySeconds,
                Managed = true, Adopted = before is { Managed: false } or { Adopted: true }, CreatedAt = time.GetUtcNow(),
            };
            Describe(fresh, w);
            if (w.Kind == WatchKind.Server) added.Add(fresh.Server = await PutServerAsync(Code(w), w.Target, w.Title, ct));
            db.Watches.Add(fresh);
            await db.SaveChangesAsync(ct);
            changes++;
        }
        await ApplyLinksAsync(content.Links, ct);
        changes += db.ChangeTracker.Entries().Count(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted);
        if (changes == 0) return 0;
        await SaveAsync(tx, ct);
        foreach (var code in gone) metrics.Forget(code);
        foreach (var code in added) metrics.Expect(code);
        return changes;
    }

    /* Запись возвращается в приложение, а пути к файлу с паролем там нет: действующий пароль (и пустой тоже) переходит в хранилище. Не
       прочитался - остаётся тот, что вводили раньше */
    void TakePassword(Watch row)
    {
        if (row.SecretFile is null) return;
        try { row.Secret = Seal(row.Id, runner.Password(row)); }
        catch (Exception e) when (e is SecretsException or WatchException) { }
    }

    /* Пароль базы из файла не копируется: читается с диска при каждой проверке, и новый действует сразу. Не указан password_file -
       остаётся тот, что вводили в приложении, если имя и адрес прежние */
    static void Describe(Watch row, FileWatch w)
    {
        if (w.Database is not { } o) return;
        var secret = row.DbType is null || SameLogin(row, w.Target, o) ? row.Secret : null;
        Put(row, o, secret);
        row.SecretFile = w.PasswordFile;
    }

    async Task ApplyLinksAsync(IReadOnlyList<FileLink> links, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SELECT id FROM catalog_clock WHERE id = 1 FOR UPDATE", ct);
        var groups = await db.CatalogGroups.ToListAsync(ct);
        var items = await db.CatalogItems.Where(i => i.DeletedAt == null).ToListAsync(ct);
        var sort = items.Select(i => i.Sort).DefaultIfEmpty(0).Max();
        foreach (var l in links)
        {
            var group = groups.FirstOrDefault(g => g.DeletedAt is null && g.Title == l.Group)
                ?? (l.Group is WatchTargets.LinksRussian or WatchTargets.LinksEnglish ? WatchTargets.FindGroup(groups.Where(g => g.DeletedAt is null), g => g.Title, l.Group) : null);
            if (group is null)
            {
                group = new CatalogGroup { Id = Guid.NewGuid(), Code = "g-" + Guid.NewGuid().ToString("N")[..12], Title = l.Group, Sort = groups.Select(g => g.Sort).DefaultIfEmpty(0).Max() + 1 };
                db.CatalogGroups.Add(group);
                groups.Add(group);
            }
            var row = items.FirstOrDefault(i => i.Url == l.Url);
            if (row is null) db.CatalogItems.Add(new CatalogItem { Id = Guid.NewGuid(), GroupId = group.Id, Title = l.Title, Url = l.Url, Sort = ++sort, Managed = true });
            else if ((row.Title, row.GroupId, row.Managed) != (l.Title, group.Id, true))
            {
                if (!row.Managed) row.Adopted = true;
                (row.Title, row.GroupId, row.Managed) = (l.Title, group.Id, true);
            }
        }
        foreach (var row in items.Where(i => i.Managed && links.All(l => l.Url != i.Url)))
            if (row.Adopted) (row.Managed, row.Adopted) = (false, false);
            else row.DeletedAt = time.GetUtcNow();
    }
}
