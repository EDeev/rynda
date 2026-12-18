using System.CommandLine;
using Rynda.Client;
using Rynda.Config;
using Rynda.Core;

namespace Rynda.Cli;

/* rynda add / added / edit / remove - то же, что кнопка «Добавить» в приложении; rynda config - файл rynda.yml */
public static partial class CliApp
{
    static void AddWatchCommands(RootCommand root, Option<bool> json, TextWriter o, TextWriter e, CliEnvironment env, Func<ParseResult, Session> open)
    {
        Option<string?> Name() => new("--name") { Description = Tr("Название. У сайта не задано - берётся со страницы") };
        Option<int?> Every() => new("--every") { Description = Tr($"Проверять раз в столько секунд, {WatchOptions.MinEvery}-{WatchOptions.MaxEvery} (обычно {WatchOptions.DefaultEvery})") };
        Option<int?> Status() => new("--status") { Description = Tr("Какого кода ответа ждать, например 401") };
        Option<string?> Word() => new("--word") { Description = Tr("Слово, которое должно быть на странице") };
        Option<string?> Group() => new("--group") { Description = Tr($"Группа каталога. Такой нет - создаётся. Не задана - «{LinkEditor.DefaultGroup}»") };
        Option<bool> Force() => new("--force") { Description = Tr("Добавить, даже если проверка не прошла") };

        var add = new Command("add", Tr("Добавить сайт, порт, сервер, базу данных или ссылку"));
        void Adder(string name, string what, string address, WatchKind kind)
        {
            var target = new Argument<string>(Tr("адрес")) { Description = address };
            var (title, every, status, word, force) = (Name(), Every(), Status(), Word(), Force());
            var c = new Command(name, what) { target, title, force };
            if (kind != WatchKind.Server) c.Options.Add(every);
            if (kind == WatchKind.Site) { c.Options.Add(status); c.Options.Add(word); }
            add.Subcommands.Add(c);
            c.SetAction((p, ct) => Guard(e, changes: true, async () =>
            {
                using var s = open(p);
                var options = kind switch
                {
                    WatchKind.Site => new WatchOptions(p.GetValue(status), p.GetValue(word), p.GetValue(every)),
                    WatchKind.Port => new WatchOptions(EverySeconds: p.GetValue(every)),
                    _ => new WatchOptions(),
                };
                var check = await s.Api.CheckAsync(new CheckRequest(kind, p.GetValue(target), options), ct);
                var plain = p.GetValue(json);
                if (!plain) Steps(o, check.Steps);
                if (!check.Ok && !p.GetValue(force))
                {
                    if (plain) Steps(e, check.Steps);
                    e.WriteLine(Tr("Не добавлено: проверка не прошла. Добавить всё равно: тот же вызов с --force"));
                    return Failed;
                }
                var entry = await s.Api.AddWatchAsync(new NewWatch(Guid.NewGuid(), kind, check.Target, p.GetValue(title) ?? check.Title, options, check.Server), ct);
                if (plain) { Json(o, new Fetched<WatchEntry>(entry, env.Time.GetUtcNow(), DataOrigin.Live), null); return Ok; }
                o.WriteLine(Tr($"Добавлено: {Format.Safe(entry.Title)}, {Format.Safe(entry.Target)}. Графики появятся через минуту."));
                if ((await s.Api.WatchesAsync(ct)).Connected == false) NotConnected(e);
                return Ok;
            }));
        }
        Adder("site", Tr("Сайт: открывается ли, скорость, сертификат"), Tr("Адрес сайта, можно без https"), WatchKind.Site);
        Adder("port", Tr("Порт: отвечает ли служба (SSH, почта, игровой сервер)"), Tr("Адрес и порт, например 192.168.1.5:22"), WatchKind.Port);
        Adder("server", Tr("Сервер: процессор, память, диск. На нём нужна служба: sudo apt install prometheus-node-exporter"), Tr("Адрес сервера, например 192.168.1.10"), WatchKind.Server);

        AddDatabase();

        void AddDatabase()
        {
            var target = new Argument<string>(Tr("адрес")) { Description = Tr("Адрес базы, например 192.168.1.5. Порт можно не писать") };
            var type = new Option<string>("--type") { Description = Tr("Вид базы: postgresql, mysql, mariadb, redis или valkey"), Required = true };
            var user = new Option<string>("--user") { Description = Tr("Имя пользователя"), DefaultValueFactory = _ => "rynda" };
            var dbName = new Option<string?>("--database") { Description = Tr("К какой базе подключиться, обычно не нужно") };
            var tls = new Option<string>("--tls") { Description = Tr("Шифрование: auto (если сервер умеет), require или verify"), DefaultValueFactory = _ => "auto" };
            tls.AcceptOnlyFromAmong("auto", "require", "verify");
            var warn = new Option<int>("--warn") { Description = Tr("Предупреждать, когда занято столько процентов соединений; 0 - не предупреждать"), DefaultValueFactory = _ => DatabaseOptions.DefaultWarn };
            var command = new Option<bool>("--command") { Description = Tr("Только показать команду, которая создаёт пользователя для Rynda, с придуманным паролем") };
            var (title, every, force) = (Name(), Every(), Force());
            var c = new Command("database", Tr("База данных: отвечает ли, соединения, размер. Пароль спрашивается и не показывается")) { target, type, user, dbName, tls, warn, command, title, every, force };
            add.Subcommands.Add(c);
            c.SetAction((p, ct) => Guard(e, changes: true, async () =>
            {
                if (!DatabaseKind.TryParse(p.GetValue(type), out var kind)) { e.WriteLine(Tr("Вид базы: postgresql, mysql, mariadb, redis или valkey.")); return Failed; }
                using var s = open(p);
                var about = DatabaseKind.Of(kind);
                if (Try(e, () => WatchTargets.Database(kind, p.GetValue(target))) is not { } address) return Failed;
                if (p.GetValue(command))
                {
                    o.WriteLine($"{about.Where}:");
                    o.WriteLine(about.Command(p.GetValue(user)!, DatabaseKind.NewPassword(), await s.Api.SourceAsync(address, ct)));
                    return Ok;
                }
                var options = new DatabaseOptions(kind, p.GetValue(user), p.GetValue(dbName), Enum.Parse<DatabaseTls>(p.GetValue(tls)!, ignoreCase: true), p.GetValue(warn));
                var password = env.ReadSecret(Tr("Пароль базы (пусто, если его нет): "));
                var check = await s.Api.CheckAsync(new CheckRequest(WatchKind.Database, address, null, options, password), ct);
                if (!p.GetValue(json)) Steps(o, check.Steps);
                if (!check.Ok && !p.GetValue(force))
                {
                    if (p.GetValue(json)) Steps(e, check.Steps);
                    e.WriteLine(Tr("Не добавлено: проверка не прошла. Добавить всё равно: тот же вызов с --force. Создать пользователя: --command"));
                    return Failed;
                }
                var entry = await s.Api.AddWatchAsync(new NewWatch(Guid.NewGuid(), WatchKind.Database, check.Target, p.GetValue(title) ?? $"{about.Short} {WatchTargets.Split(check.Target).Host}",
                    new WatchOptions(EverySeconds: p.GetValue(every)), null, options, password), ct);
                if (p.GetValue(json)) { Json(o, new Fetched<WatchEntry>(entry, env.Time.GetUtcNow(), DataOrigin.Live), null); return Ok; }
                o.WriteLine(Tr($"Добавлено: {Format.Safe(entry.Title)}, {Format.Safe(entry.Target)}. Графики появятся через минуту."));
                if ((await s.Api.WatchesAsync(ct)).Connected == false) NotConnected(e);
                return Ok;
            }));
        }

        var linkUrl = new Argument<string>(Tr("адрес")) { Description = Tr("Адрес страницы") };
        var (linkName, linkGroup) = (Name(), Group());
        var link = new Command("link", Tr("Ссылка: кнопка в каталоге, без проверки")) { linkUrl, linkName, linkGroup };
        add.Subcommands.Add(link);
        link.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = open(p);
            if (Try(e, () => LinkEditor.Url(p.GetValue(linkUrl))) is not { } url) return Failed;
            var entry = await new LinkEditor(s.Api).AddAsync(Guid.NewGuid(), url, LinkEditor.Title(p.GetValue(linkName), url), p.GetValue(linkGroup), await s.Api.CatalogAsync(ct), ct);
            if (p.GetValue(json)) Json(o, new Fetched<CatalogItemEntry>(entry, env.Time.GetUtcNow(), DataOrigin.Live), null);
            else o.WriteLine(Tr($"Ссылка добавлена: {Format.Safe(entry.Title)}, {Format.Safe(entry.Url)}"));
            return Ok;
        }));

        var added = new Command("added", Tr("Что добавлено: сайты, порты, базы и серверы, за которыми следит сама Rynda, и базы, найденные в Prometheus"));
        added.SetAction((p, ct) => Guard(e, changes: false, cached: false, async () =>
        {
            using var s = open(p);
            var r = await s.Api.WatchesAsync(ct);
            if (p.GetValue(json)) { Json(o, new Fetched<WatchesResponse>(r, env.Time.GetUtcNow(), DataOrigin.Live), null); return Ok; }
            if (r.Items.Count == 0) o.WriteLine(Tr("Пока пусто. Добавить: rynda add site example.org"));
            foreach (var (kind, title) in new[] { (WatchKind.Site, Tr("Сайты")), (WatchKind.Port, Tr("Порты")), (WatchKind.Database, Tr("Базы")), (WatchKind.Server, Tr("Серверы")) })
            {
                var items = r.Items.Where(i => i.Kind == kind).ToList();
                if (items.Count == 0) continue;
                o.WriteLine(title);
                foreach (var i in items)
                    o.WriteLine($"  {(i.State is { } st ? st.Up ? "✓" : "✗" : "·")} {Format.Safe(i.Title)}  {Format.Safe(i.Target)}"
                        + (i.State is { Up: true, Ms: { } ms } ? Tr($"  {ms:0} мс") : i.State is { Problem: { } why } ? $"  {Format.Safe(why)}" : "")
                        + (i.State?.Database is { Connections: { } used } db ? Tr($", соединений {used}") + (db.MaxConnections is { } max ? Tr($" из {max}") : "") + (db.SizeBytes is { } size ? $", {DatabaseKind.Size(size)}" : "") : "")
                        + (i.Found ? Tr("  (из Prometheus)") : i.Managed ? Tr("  (из rynda.yml)") : ""));
            }
            if (r.FileProblem is { } problem) e.WriteLine(Format.Safe(problem));
            if (r.Connected == false && r.Items.Count > 0) NotConnected(e);
            return Ok;
        }));

        var which = new Argument<string>(Tr("что")) { Description = Tr("Название или адрес записи") };
        var (newName, newAddress, newStatus, newWord, newEvery, newGroup) = (Name(), new Option<string?>("--address") { Description = Tr("Новый адрес") }, Status(), Word(), Every(), Group());
        var edit = new Command("edit", Tr("Изменить добавленное: название, адрес, настройки проверки, группу ссылки")) { which, newName, newAddress, newStatus, newWord, newEvery, newGroup };
        edit.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = open(p);
            var (watch, item, catalog) = await FindAsync(s, p.GetValue(which)!, e, ct);
            if (watch is not null)
            {
                var old = watch.Options;
                var options = new WatchOptions(p.GetValue(newStatus) ?? old.Status, p.GetValue(newWord) ?? old.Word, p.GetValue(newEvery) ?? old.EverySeconds);
                var r = await s.Api.EditWatchAsync(watch.Id, new EditWatch(watch.Version, p.GetValue(newName), p.GetValue(newAddress), options == old ? null : options), ct);
                o.WriteLine(Tr($"Изменено: {Format.Safe(r.Title)}, {Format.Safe(r.Target)}"));
                return Ok;
            }
            if (item is null) return Failed;
            if (Try(e, () => p.GetValue(newAddress) is { } a ? LinkEditor.Url(a) : item.Url) is not { } url) return Failed;
            var group = p.GetValue(newGroup) ?? catalog!.Groups.FirstOrDefault(g => g.Id == item.GroupId)?.Title;
            var done = await new LinkEditor(s.Api).EditAsync(item, url, LinkEditor.Title(p.GetValue(newName) ?? item.Title, url), group, catalog!, ct);
            o.WriteLine(Tr($"Изменено: {Format.Safe(done.Title)}, {Format.Safe(done.Url)}"));
            return Ok;
        }));

        var gone = new Argument<string>(Tr("что")) { Description = Tr("Название или адрес записи") };
        var remove = new Command("remove", Tr("Убрать добавленное из Rynda. Сам сайт или сервер не затрагивается")) { gone };
        remove.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = open(p);
            var (watch, item, _) = await FindAsync(s, p.GetValue(gone)!, e, ct);
            if (watch is not null) await s.Api.RemoveWatchAsync(watch.Id, watch.Version, ct);
            else if (item is not null) await s.Api.RemoveLinkAsync(item.Id, item.Version, ct);
            else return Failed;
            o.WriteLine(Tr($"Убрано: {Format.Safe(watch?.Title ?? item!.Title)}"));
            return Ok;
        }));

        var file = new Argument<string>(Tr("файл")) { Description = Tr("Путь к rynda.yml") };
        var check = new Command("check", Tr("Проверить rynda.yml, не применяя. Вход и связь не нужны")) { file };
        check.SetAction((p, ct) => Task.FromResult(CheckFile(p.GetValue(file)!, o, e)));
        var target = new Argument<string?>(Tr("файл")) { Description = Tr("Куда сохранить. Не задан - на экран"), Arity = ArgumentArity.ZeroOrOne };
        var export = new Command("export", Tr("Выгрузить всё добавленное в виде rynda.yml")) { target };
        export.SetAction((p, ct) => Guard(e, changes: false, cached: false, async () =>
        {
            using var s = open(p);
            var text = await s.Api.ExportAsync(ct);
            if (p.GetValue(target) is not { } path) { o.Write(text); return Ok; }
            if (File.Exists(path)) { e.WriteLine(Tr($"Файл {path} уже есть, перезаписывать не стали.")); return Failed; }
            await File.WriteAllTextAsync(path, text, ct);
            o.WriteLine(Tr($"Сохранено: {path}"));
            return Ok;
        }));
        var config = new Command("config", Tr("Файл rynda.yml: проверить или выгрузить")) { check, export };

        foreach (var c in new[] { add, added, edit, remove, config }) root.Subcommands.Add(c);
    }

    static int CheckFile(string path, TextWriter o, TextWriter e)
    {
        try
        {
            var c = RyndaFile.Parse(File.ReadAllText(path));
            o.WriteLine(Tr($"Ошибок нет. Сайтов: {c.Watches.Count(w => w.Kind == WatchKind.Site)}, портов: {c.Watches.Count(w => w.Kind == WatchKind.Port)}, "
                + $"баз: {c.Watches.Count(w => w.Kind == WatchKind.Database)}, "
                + $"серверов: {c.Watches.Count(w => w.Kind == WatchKind.Server)}, ссылок: {c.Links.Count}."));
            return Ok;
        }
        catch (RyndaFileException x) { foreach (var problem in x.Problems) e.WriteLine(Format.Safe(problem)); return Failed; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { e.WriteLine(Tr($"Файл не читается: {x.Message}")); return Failed; }
    }

    static void Steps(TextWriter o, IReadOnlyList<CheckStep> steps)
    {
        foreach (var step in steps)
        {
            o.WriteLine($"  {step.State switch { StepState.Ok => "✓", StepState.Warn => "!", _ => "✗" }} {Format.Safe(step.Text)}");
            if (step.Hint is { } hint) o.WriteLine($"    {Format.Safe(hint)}");
        }
    }

    static void NotConnected(TextWriter e)
    {
        e.WriteLine(Tr("Prometheus пока не спрашивает у Rynda список целей: графиков и алертов у добавленного не будет."));
        e.WriteLine(Tr("На сервере Rynda выполните sudo rynda-setup prometheus и вставьте то, что она напечатает, в prometheus.yml."));
    }

    static string? Try(TextWriter e, Func<string> make)
    {
        try { return make(); }
        catch (ArgumentException x) { e.WriteLine(x.Message); return null; }
    }

    /* Запись по названию или адресу: среди добавленного и среди ссылок. Подошло несколько - перечислить, а не выбирать наугад */
    static async Task<(WatchEntry? Watch, CatalogItemEntry? Link, CatalogResponse? Catalog)> FindAsync(Session s, string text, TextWriter e, CancellationToken ct)
    {
        var t = text.Trim();
        bool Same(string title, string address) => string.Equals(title, t, StringComparison.CurrentCultureIgnoreCase) || string.Equals(address, t, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Bare(address), Bare(t), StringComparison.OrdinalIgnoreCase);
        static string Bare(string a) => (a.IndexOf("://", StringComparison.Ordinal) is >= 0 and var i ? a[(i + 3)..] : a).TrimEnd('/');
        var watches = (await s.Api.WatchesAsync(ct)).Items.Where(w => Same(w.Title, w.Target)).ToList();
        var catalog = await s.Api.CatalogAsync(ct);
        var links = catalog.Items.Where(i => i.DeletedAt is null && Same(i.Title, i.Url)).ToList();
        if (watches.Count + links.Count == 1) return (watches.FirstOrDefault(), links.FirstOrDefault(), catalog);
        e.WriteLine(watches.Count + links.Count == 0 ? Tr($"Записи «{Format.Safe(t)}» нет. Список: rynda added, ссылки: rynda catalog")
            : Tr("Подходит несколько, укажите адрес: ") + Format.Safe(string.Join(", ", watches.Select(w => w.Target).Concat(links.Select(l => l.Url)))));
        return default;
    }
}
