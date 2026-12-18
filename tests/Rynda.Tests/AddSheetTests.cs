using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Лист «Добавить»: от плитки до записи, без интерфейса и сети */
public sealed class AddSheetTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "rynda-add-" + Guid.NewGuid().ToString("N"));
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Editor : IEditor
    {
        public List<object> Calls { get; } = [];
        public Func<CheckRequest, CheckResult> Check { get; set; } = r => new CheckResult(true, "https://example.org/", [new(StepState.Ok, "Адрес найден")], "Мой сайт");
        public Exception? Fail { get; set; }
        public Task<CheckResult>? Later { get; set; }
        Task Do(object call) { Calls.Add(call); return Fail is { } e ? Task.FromException(e) : Task.CompletedTask; }
        public Task<CheckResult> CheckAsync(CheckRequest r, CancellationToken ct = default) { Calls.Add(r); return Later ?? (Fail is { } e ? Task.FromException<CheckResult>(e) : Task.FromResult(Check(r))); }
        public Task AddAsync(NewWatch r, CancellationToken ct = default) => Do(r);
        public Task EditAsync(WatchEntry w, EditWatch e, CancellationToken ct = default) => Do((w.Id, e));
        public Task RemoveAsync(WatchEntry w, CancellationToken ct = default) => Do("remove " + w.Title);
        public Task SaveLinkAsync(Guid id, CatalogItemEntry? item, string url, string title, string? group, CancellationToken ct = default) => Do((item?.Id, url, title, group));
        public Task RemoveLinkAsync(CatalogItemEntry item, CancellationToken ct = default) => Do("remove link");
        public Task RenameServerAsync(string code, string title, CancellationToken ct = default) => Do((code, title));
        public Task HideServerAsync(string code, CancellationToken ct = default) => Do("hide " + code);
        public Task<string?> SourceAsync(string target, CancellationToken ct = default) { Asked = target; return Task.FromResult<string?>("10.0.0.5"); }
        public string? Asked;
        public Task<string> ExportAsync(CancellationToken ct = default) => Task.FromResult("");
        public Task<PrometheusInfo> PrometheusAsync(CancellationToken ct = default) => throw new ApiException(404, "not_found", "");
        public PushInfo Push = new("off", null, true);
        public TaskCompletionSource<PushInfo>? Switching;
        public TaskCompletionSource<PushInfo>? Reading;
        public Task<PushInfo> PushAsync(CancellationToken ct = default) => Reading?.Task ?? Task.FromResult(Push);
        public Task<PushInfo> SetPushRelayAsync(bool on, CancellationToken ct = default) { Calls.Add("relay " + on); return Switching!.Task; }
    }

    static readonly WatchEntry Shop = new(Guid.NewGuid(), WatchKind.Site, "Магазин", "https://shop.example.org/", new(EverySeconds: 90), null, false, 3);
    static readonly WatchEntry Home = new(Guid.NewGuid(), WatchKind.Server, "Дом", "192.168.1.10:9100", new(), "home", false, 1);
    static readonly WatchEntry Locked = new(Guid.NewGuid(), WatchKind.Port, "Из файла", "10.0.0.1:22", new(), null, true, 1);

    static string Data()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "docs", "design", "karman", "data"))) return Path.Combine(dir.FullName, "docs", "design", "karman", "data");
        throw new DirectoryNotFoundException();
    }

    async Task<(AddViewModel Sheet, Editor Editor, AppSession Session, FixtureRyndaData Source)> Start(bool? connected = true, bool editor = true, bool empty = false)
    {
        var e = new Editor();
        var source = new FixtureRyndaData(Data()) { Editor = editor ? e : null, Watched = new WatchesResponse(empty ? [] : [Shop, Home, Locked], connected), IsEmptyInstall = empty };
        var session = new AppSession(source, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var sheet = new AddViewModel(session, source);
        await sheet.LoadAsync(Ct);
        return (sheet, e, session, source);
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }

    [Fact]
    public async Task Site_is_checked_named_and_added()
    {
        var (s, e, _, _) = await Start();
        string? said = null;
        s.Said += t => said = t;
        s.OpenCommand.Execute(null);
        Assert.True(s.IsPicking);
        s.PickCommand.Execute(s.Kinds[0]);
        Assert.False(s.CheckCommand.CanExecute(null));   // адреса ещё нет
        Assert.False(s.ShowSave);

        s.Address = "example.org";
        await s.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Мой сайт", s.Name);
        Assert.True(s.IsSaveMain);
        s.Name = "Лавка";
        await s.SaveCommand.ExecuteAsync(null);
        var added = Assert.IsType<NewWatch>(e.Calls[^1]);
        Assert.Equal((WatchKind.Site, "https://example.org/", "Лавка"), (added.Kind, added.Target, added.Title));
        Assert.False(s.IsOpen);
        Assert.Contains("Добавлено", said);
    }

    [Fact]
    public async Task Failed_check_can_be_forced_and_a_new_address_needs_a_new_check()
    {
        var (s, e, _, _) = await Start();
        e.Check = _ => new CheckResult(false, "https://example.org/", [new(StepState.Bad, "Порт 443 закрыт", "Откройте")]);
        s.OpenCommand.Execute(AddKind.Site);
        s.Address = "example.org";
        await s.CheckCommand.ExecuteAsync(null);
        Assert.True(s.CanForce);
        Assert.False(s.IsSaveMain);
        Assert.True(s.Steps[0].IsBad);

        s.Address = "other.example";
        Assert.Empty(s.Steps);
        Assert.False(s.ShowSave);
    }

    /* Адрес поменяли, пока шла проверка прежнего: её итог к новому адресу не относится */
    [Fact]
    public async Task Late_check_result_does_not_replace_the_typed_address()
    {
        var (s, e, _, _) = await Start();
        var answer = new TaskCompletionSource<CheckResult>();
        e.Later = answer.Task;
        s.OpenCommand.Execute(AddKind.Site);
        s.Address = "a.example";
        var running = s.CheckCommand.ExecuteAsync(null);
        s.Address = "b.example";
        answer.SetResult(new CheckResult(true, "https://a.example/", [new(StepState.Ok, "Адрес найден")], "А"));
        await running;
        Assert.Empty(s.Steps);
        Assert.False(s.ShowSave);
        Assert.Equal("", s.Name);
    }

    [Fact]
    public async Task Renaming_a_server_keeps_its_interval()
    {
        var (s, e, _, _) = await Start();
        s.Edit(Home with { Options = new WatchOptions(EverySeconds: 120) });
        s.Name = "Дача";
        await s.SaveCommand.ExecuteAsync(null);
        Assert.Equal(120, Assert.IsType<(Guid, EditWatch)>(e.Calls[^1]).Item2.Options!.EverySeconds);
    }

    [Fact]
    public async Task Typos_are_explained_without_asking_the_server()
    {
        var (s, e, _, _) = await Start();
        s.OpenCommand.Execute(AddKind.Port);
        s.Address = "192.168.1.5";
        await s.CheckCommand.ExecuteAsync(null);
        Assert.Contains("порта", s.Error);
        s.PresetCommand.Execute("SSH:22");
        Assert.Equal(("192.168.1.5:22", "SSH"), (s.Address, s.Name));
        s.PresetCommand.Execute("Почта:993");
        Assert.Equal(("192.168.1.5:993", "Почта"), (s.Address, s.Name));
        Assert.Empty(e.Calls);
    }

    /* Связь оборвалась: форма цела, повтор идёт с тем же номером - вторая запись не появится */
    [Fact]
    public async Task Retry_after_a_lost_connection_keeps_the_same_id()
    {
        var (s, e, _, _) = await Start();
        s.OpenCommand.Execute(AddKind.Site);
        s.Address = "example.org";
        await s.CheckCommand.ExecuteAsync(null);
        e.Fail = new ApiUnavailableException("Нет связи");
        await s.SaveCommand.ExecuteAsync(null);
        Assert.Equal(("Нет связи", true, false), (s.Error, s.IsOpen, s.IsBusy));
        e.Fail = null;
        await s.SaveCommand.ExecuteAsync(null);
        var ids = e.Calls.OfType<NewWatch>().Select(w => w.Id).ToList();
        Assert.Equal(2, ids.Count);
        Assert.Equal(ids[0], ids[1]);
    }

    [Fact]
    public async Task Editing_keeps_what_was_not_touched_and_removal_asks_twice()
    {
        var (s, e, _, _) = await Start();
        s.Edit(Shop);
        Assert.True(s.IsEditing);
        s.Name = "Лавка";
        await s.SaveCommand.ExecuteAsync(null);
        var (_, edit) = Assert.IsType<(Guid, EditWatch)>(e.Calls[^1]);
        Assert.Equal((3, "Лавка", 90), (edit.Version, edit.Title, edit.Options!.EverySeconds));   // 90 с в списке нет, но это своя настройка

        s.Edit(Shop);
        await s.RemoveCommand.ExecuteAsync(null);
        Assert.Single(e.Calls);
        Assert.Equal("Точно убрать?", s.RemoveText);
        await s.RemoveCommand.ExecuteAsync(null);
        Assert.Equal("remove Магазин", e.Calls[^1]);

        s.Edit(Locked);
        Assert.False(s.IsOpen);
    }

    [Fact]
    public async Task Server_page_edits_added_and_found_servers()
    {
        var (s, e, _, _) = await Start();
        s.EditServer("home", "Дом");
        Assert.Equal(("192.168.1.10", true), (s.Address, s.ShowAddress));
        s.EditServer("spb", "Питер");
        Assert.False(s.ShowAddress || s.ShowCheck);
        s.Name = "Сервер в облаке";
        await s.SaveCommand.ExecuteAsync(null);
        Assert.Equal(("spb", "Сервер в облаке"), e.Calls[^1]);
        string? gone = null;
        s.ServerRemoved += code => gone = code;
        s.EditServer("spb", "Питер");
        Assert.Equal("Скрыть из списка", s.RemoveText);
        await s.RemoveCommand.ExecuteAsync(null);
        await s.RemoveCommand.ExecuteAsync(null);
        Assert.Equal(("hide spb", "spb"), (e.Calls[^1], gone));
    }

    static readonly WatchEntry Main = new(Guid.NewGuid(), WatchKind.Database, "Основная", "10.0.0.7:3306", new(), null, false, 2,
        new WatchState(true, 4, null, DateTimeOffset.UnixEpoch, new DatabaseState(90, 100, 2_576_980_378, 600, "MySQL 8.4")), new DatabaseOptions(DatabaseType.MySql, "watcher", WarnPercent: 85), true);

    /* Команда, имя и пароль в форме - одно и то же; адрес Rynda в команде - настоящий */
    [Fact]
    public async Task Database_form_gives_a_ready_command()
    {
        var (s, e, _, _) = await Start();
        s.OpenCommand.Execute(AddKind.Database);
        Assert.Equal("rynda_monitor", s.User);
        Assert.Contains(s.Password, s.UserCommand);
        s.DbTypeIndex = 1;
        s.Address = "10.0.0.7";
        for (var i = 0; i < 40 && s.Source is null; i++) await Task.Delay(50, Ct);
        Assert.Equal("10.0.0.7:3306", e.Asked);
        Assert.Contains("'rynda_monitor'@'10.0.0.5'", s.UserCommand);
        s.Warn = "";
        e.Check = r => new CheckResult(true, "10.0.0.7:3306", [new(StepState.Ok, "ok")]);
        var password = s.Password;
        await s.CheckCommand.ExecuteAsync(null);
        Assert.Null(s.Error);
        await s.SaveCommand.ExecuteAsync(null);
        var added = Assert.IsType<NewWatch>(e.Calls[^1]);
        Assert.Equal((WatchKind.Database, "10.0.0.7:3306", "MySQL 10.0.0.7", password), (added.Kind, added.Target, added.Title, added.Password));
        Assert.Equal(new DatabaseOptions(DatabaseType.MySql, "rynda_monitor", WarnPercent: 0), added.Database);
        Assert.Equal("", s.Password);   // форма закрылась - пароль в памяти не остаётся
    }

    [Fact]
    public async Task Database_edit_does_not_touch_the_password()
    {
        var (s, e, _, _) = await Start();
        e.Check = _ => new CheckResult(true, Main.Target, [new(StepState.Ok, "ok")]);
        s.Edit(Main);
        Assert.Equal(("watcher", "", "85", true, false), (s.User, s.Password, s.Warn, s.IsMoreOpen, s.ShowUserCommand));
        s.Warn = "90";
        await s.CheckCommand.ExecuteAsync(null);
        Assert.Equal(Main.Id, Assert.IsType<CheckRequest>(e.Calls[^1]).WatchId);
        await s.SaveCommand.ExecuteAsync(null);
        var (_, edit) = Assert.IsType<(Guid, EditWatch)>(e.Calls[^1]);
        Assert.Null(edit.Password);
        Assert.Equal(90, edit.Database!.WarnPercent);
    }

    [Fact]
    public async Task Bases_screen_and_page()
    {
        var source = new FixtureRyndaData(Data()) { Editor = new Editor(), Watched = new WatchesResponse([Shop, Main], true) };
        var session = new AppSession(source, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var sheet = new AddViewModel(session, source);
        var bases = new BasesViewModel(session, source, sheet);
        await bases.ReloadAsync();
        var row = Assert.Single(bases.Rows);
        Assert.Equal(("Основная", "MySQL 8.4 · 10.0.0.7:3306", "4 мс", "ok"), (row.Title, row.Subtitle, row.Value, row.State));
        var page = new BaseViewModel(session, source, sheet, row.Entry);
        await page.ReloadAsync();
        Assert.Equal(["Состояние", "Время ответа", "Соединения", "Размер", "Отставание реплики"], page.Tiles.Select(t => t.Label));
        Assert.Equal((90.0, true, "из 100"), (page.Tiles[2].Meter, page.Tiles[2].IsWarn, page.Tiles[2].Note));
        Assert.True(page.Tiles[4].IsWarn);
        Assert.Contains("85 %", page.WarnText);
        Assert.False(page.Charts[0].HasData);   // графика в образцах нет - страница всё равно открывается
    }

    /* "Обновите сервер" - только когда он и правда старый, а не при любом сбое */
    [Fact]
    public async Task Bases_screen_names_the_real_reason()
    {
        async Task<string> Text(FixtureRyndaData source)
        {
            var session = new AppSession(source, new FixtureAccount(), new SettingsStore(directory), post: a => a());
            var bases = new BasesViewModel(session, source, new AddViewModel(session, source));
            await bases.ReloadAsync();
            Assert.True(bases.IsBlank);
            return bases.BlankText;
        }
        Assert.Contains("старше версии 2.0", await Text(new FixtureRyndaData(Data())));
        var other = await Text(FixtureRyndaData.FromSnapshot(n => File.Exists(Path.Combine(Data(), n + ".json")) ? File.ReadAllText(Path.Combine(Data(), n + ".json")) : null,
            [new Rynda.Client.SnapshotMissing("watches", "Ошибка на сервере")]));
        Assert.Contains("Ошибка на сервере", other);
        Assert.DoesNotContain("2.0", other);
    }

    /* Реплика без связи с главной: число "отставание" тут ни о чём не говорит */
    [Fact]
    public async Task Stopped_replica_is_shown()
    {
        var stopped = Main with { State = Main.State! with { Database = Main.State.Database! with { LagSeconds = null, Replicating = false } } };
        var source = new FixtureRyndaData(Data()) { Editor = new Editor(), Watched = new WatchesResponse([stopped], true) };
        var session = new AppSession(source, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var page = new BaseViewModel(session, source, new AddViewModel(session, source), stopped);
        await page.ReloadAsync();
        Assert.Equal(("Реплика", "Стоит", true), (page.Tiles[^1].Label, page.Tiles[^1].Value, page.Tiles[^1].IsBad));
        Assert.Contains("главной базы", page.Problem);
    }

    /* Переключатель уведомлений: пока сервер не ответил, второй раз не нажать; отказ возвращает его на место */
    [Fact]
    public async Task Push_switch_waits_for_the_answer()
    {
        var e = new Editor();
        var source = new FixtureRyndaData(Data()) { Editor = e };
        var session = new AppSession(source, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var settings = new SettingsViewModel(session, source, new ClientOptions());
        await settings.ReloadAsync();
        Assert.Equal((true, true, false), (settings.HasPush, settings.CanSwitchPush, settings.IsPushRelay));
        Assert.Empty(e.Calls);   // показ настроек ничего не переключает

        e.Switching = new();
        settings.IsPushRelay = true;
        Assert.False(settings.IsPushReady);
        await settings.ReloadAsync();
        Assert.True(settings.IsPushRelay);   // ответ, начатый раньше, переключатель не дёргает
        e.Switching.SetResult(new PushInfo("relay", null, true));
        for (var i = 0; i < 50 && !settings.IsPushReady; i++) await Task.Delay(10, Ct);
        Assert.Contains("зашифрован", settings.PushText);

        /* Старый ответ пришёл уже после переключения: верим переключению */
        e.Reading = new();
        var late = settings.ReloadAsync();
        e.Switching = new();
        settings.IsPushRelay = false;
        e.Switching.SetResult(new PushInfo("off", null, true));
        for (var i = 0; i < 50 && !settings.IsPushReady; i++) await Task.Delay(10, Ct);
        e.Reading.SetResult(new PushInfo("relay", null, true));
        await late;
        Assert.False(settings.IsPushRelay);
        e.Reading = null;
        e.Switching = new();
        settings.IsPushRelay = true;
        e.Switching.SetResult(new PushInfo("relay", null, true));
        for (var i = 0; i < 50 && !settings.IsPushReady; i++) await Task.Delay(10, Ct);

        e.Switching = new();
        settings.IsPushRelay = false;
        e.Switching.SetException(new ApiUnavailableException("нет связи"));
        for (var i = 0; i < 50 && !settings.IsPushReady; i++) await Task.Delay(10, Ct);
        Assert.Equal((true, "нет связи"), (settings.IsPushRelay, settings.PushText));
        Assert.Equal(["relay True", "relay False", "relay True", "relay False"], e.Calls);
    }

    /* Демо показывает базы, но менять ничего не даёт */
    [Fact]
    public async Task Demo_has_databases_with_charts()
    {
        var demo = FixtureRyndaData.Demo();
        var session = new AppSession(demo, new FixtureAccount(), new SettingsStore(directory), post: a => a());
        var sheet = new AddViewModel(session, demo);
        var bases = new BasesViewModel(session, demo, sheet);
        await bases.ReloadAsync();
        Assert.Equal(3, bases.Rows.Count);
        Assert.False(sheet.CanAdd);
        var page = new BaseViewModel(session, demo, sheet, bases.Rows[0].Entry);
        await page.ReloadAsync();
        Assert.All(page.Charts, c => Assert.True(c.HasData));
    }

    [Fact]
    public async Task Nothing_to_press_in_demo_and_with_an_old_server()
    {
        var (s, _, _, _) = await Start(editor: false);
        Assert.False(s.CanAdd);
        s.OpenCommand.Execute(null);
        Assert.False(s.IsOpen);
        Assert.NotNull(s.Watches);   // посмотреть можно, менять нечем
    }

    [Fact]
    public async Task Missing_prometheus_block_is_said_aloud()
    {
        Assert.Contains("rynda-setup prometheus", (await Start(connected: false)).Sheet.Notice);
        Assert.Null((await Start(connected: null)).Sheet.Notice);          // служба только запустилась
        Assert.Null((await Start(connected: false, empty: true)).Sheet.Notice);   // ещё нечего наблюдать
    }

    [Fact]
    public async Task Sites_screen_shows_own_items_and_the_blank_state()
    {
        var (s, _, session, source) = await Start();
        var sites = new SitesViewModel(session, source, s);
        await sites.ReloadAsync();
        Assert.Equal(["Сайты", "Порты и адреса"], sites.Sections.Take(2).Select(x => x.Title));
        Assert.True(sites.Sections[1].Rows[0].IsManaged);
        Assert.False(sites.Sections[1].Rows[0].CanOpen);
        sites.Query = "shop.example";
        Assert.Equal("Магазин", Assert.Single(Assert.Single(sites.Sections).Rows).Title);
        sites.Query = "";
        sites.IsEditMode = true;
        sites.Edit(sites.Sections[0].Rows[0]);
        Assert.Equal("Магазин", s.Name);
        var link = sites.Sections.SelectMany(x => x.Rows).First(r => r.Item is not null);
        sites.Edit(link);
        Assert.True(s.IsLink);
        Assert.NotEmpty(s.Group);

        var (empty, _, session2, source2) = await Start(empty: true);
        var blank = new SitesViewModel(session2, source2, empty);
        await blank.ReloadAsync();
        Assert.True(blank.IsBlank);
        Assert.False(blank.HasCatalog || blank.IsEmpty);
        var servers = new ServersViewModel(session2, source2, null, empty);
        await servers.ReloadAsync();
        Assert.True(servers.IsBlank && servers.IsNothing);
    }
}
