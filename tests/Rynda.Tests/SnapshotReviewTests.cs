using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Находки ревью снимка .rynda: запись файла, проверка данных, смена источника во время работы, происхождение ответов */
public sealed class SnapshotReviewTests : IDisposable
{
    static readonly DateTimeOffset Moment = new(2026, 12, 2, 23, 27, 0, TimeSpan.Zero);

    readonly string directory = Directory.CreateTempSubdirectory("rynda-snapshot-review-").FullName;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string DataDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "design", "karman", "data");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Нет docs/design/karman/data");
    }

    static FixtureRyndaData Fixture(FixtureState state = FixtureState.Ok) => new(DataDirectory(), state);

    sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Moment;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    static async Task<byte[]> Make(IRyndaData? source = null, string section = "servers", string? server = null,
        ChartRange range = ChartRange.Day)
    {
        using var buffer = new MemoryStream();
        await SnapshotFiles.SaveAsync(source ?? Fixture(), buffer, section, server, range, new FixedTime(), Ct);
        return buffer.ToArray();
    }

    static SnapshotContents Read(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return SnapshotArchive.Read(stream);
    }

    static byte[] Zip(IEnumerable<(string Name, byte[] Data)> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(data);
            }
        }
        return buffer.ToArray();
    }

    /* Архив из содержимого с подменой файлов: null — файл убрать */
    static byte[] Rewrite(SnapshotContents c, Dictionary<string, byte[]?> changes)
    {
        var files = new Dictionary<string, byte[]?>
        {
            ["manifest"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(c.Manifest, ApiClient.Json)),
        };
        foreach (var (name, text) in c.Entries) files[name] = Encoding.UTF8.GetBytes(text);
        foreach (var (name, data) in changes) files[name] = data;
        return Zip(files.Where(f => f.Value is not null).Select(f => (f.Key + ".json", f.Value!)));
    }

    // ---------- 1. запись файла ----------

    [Fact]
    public void Failed_write_keeps_the_old_file_and_leaves_no_temp_files()
    {
        var path = Path.Combine(directory, "a.rynda");
        File.WriteAllText(path, "старое");

        Assert.Throws<IOException>(() => SnapshotArchive.WriteFileAtomic(path, output =>
        {
            output.Write("часть"u8);
            throw new IOException("диск полон");
        }));

        Assert.Equal("старое", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));
    }

    [Fact]
    public void Successful_write_replaces_the_file_in_one_step()
    {
        var path = Path.Combine(directory, "a.rynda");
        File.WriteAllText(path, "старое и длинное содержимое");

        SnapshotArchive.WriteFileAtomic(path, output => output.Write("новое"u8));

        Assert.Equal("новое", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(directory));
    }

    [Fact]
    public async Task Cli_save_does_not_touch_a_predictable_tmp_name_or_follow_a_link()
    {
        var victim = Path.Combine(directory, "victim.txt");
        File.WriteAllText(victim, "чужой файл");
        var path = Path.Combine(directory, "s.rynda");
        File.CreateSymbolicLink(path + ".tmp", victim);

        var r = await Cli(Answer, "snapshot", "save", path);

        Assert.Equal(CliApp.Ok, r.Code);
        Assert.Equal("чужой файл", File.ReadAllText(victim));
        Assert.Equal(1, Read(File.ReadAllBytes(path)).Manifest.Format);
    }

    /* Хранилище без пути (SAF): новое короче старого, хвоста от старого остаться не должно, а обрезка — только после записи */
    [Fact]
    public async Task Storage_without_local_path_gets_the_whole_file_and_no_tail()
    {
        var backing = new MemoryStream(Enumerable.Repeat((byte)'x', 10_000_000).ToArray());
        var (_, session) = NewSession();
        var service = new SnapshotService(session, Fixture(), new FixedTime());

        await service.SaveAsync("doc", null, () => Task.FromResult<Stream>(new NoDispose(backing)), Ct);

        Assert.True(backing.Length < 10_000_000);
        Assert.Equal(1, Read(backing.ToArray()).Manifest.Format);
    }

    sealed class NoDispose(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        protected override void Dispose(bool disposing) { }
    }

    // ---------- 2. проверка данных ----------

    [Fact]
    public async Task Structurally_wrong_data_is_refused_before_anything_is_opened()
    {
        var good = Read(await Make());
        using var summary = JsonDocument.Parse(good.Entry("summary")!);
        var servers = summary.RootElement.GetProperty("servers").GetRawText();
        var emptyAlerts = """{"status":"live","at":"2026-12-02T23:27:00Z","servers":""" + servers
            + ""","alerts":{"origin":"live","at":"2026-12-02T23:27:00Z","data":{}}}""";

        var e = Assert.Throws<SnapshotException>(() => Read(Rewrite(good, new() { ["summary"] = Encoding.UTF8.GetBytes(emptyAlerts) })));
        Assert.Contains("summary.json", e.Message);

        var services = Assert.Throws<SnapshotException>(() => Read(Rewrite(good,
            new() { ["services"] = Encoding.UTF8.GetBytes("""{"at":"2026-12-02T23:27:00Z","data":{"services":null}}""") })));
        Assert.Contains("services.json", services.Message);

        var server = Assert.Throws<SnapshotException>(() => Read(Rewrite(good,
            new() { ["server-dorm"] = Encoding.UTF8.GetBytes("""{"at":"2026-12-02T23:27:00Z","data":{"range":"24h","series":{}}}""") })));
        Assert.Contains("server-dorm.json", server.Message);
    }

    [Fact]
    public async Task Invalid_utf8_is_a_snapshot_error_and_the_startup_path_shows_a_message()
    {
        var good = Read(await Make());
        var bytes = Rewrite(good, new() { ["services"] = [0xFF, 0xFE, 0x7B, 0x7D] });

        Assert.Throws<SnapshotException>(() => Read(bytes));

        var path = Path.Combine(directory, "bad-utf8.rynda");
        await File.WriteAllBytesAsync(path, bytes, Ct);
        var (_, session) = NewSession();
        var service = new SnapshotService(session, Fixture(), new FixedTime());
        var notices = new List<string>();
        service.Notice += notices.Add;

        service.OpenPath(path);

        Assert.False(session.IsSnapshot);
        Assert.Contains("Не удалось открыть «bad-utf8.rynda»", Assert.Single(notices));
        var cli = await Cli(null, "snapshot", "show", path);
        Assert.Equal(CliApp.Failed, cli.Code);
    }

    // ---------- 3, 4, 13. смена источника во время работы ----------

    /* Источник с точками остановки: перед каждым запросом вызывает Hook(имя) — тест может задержать или уронить запрос */
    sealed class Hooked(IRyndaData inner) : IRyndaData
    {
        public Func<string, Task> Hook { get; set; } = _ => Task.CompletedTask;
        async Task<T> Go<T>(string name, Func<Task<T>> call) { await Hook(name); return await call(); }
        public Task<Reply<ServersResponse>> ServersAsync(CancellationToken ct = default) => Go("servers", () => inner.ServersAsync(ct));
        public Task<Reply<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => Go("services", () => inner.ServicesAsync(ct));
        public Task<Reply<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => Go("certs", () => inner.CertsAsync(ct));
        public Task<Reply<SeriesResponse>> SeriesAsync(string server, ChartMetric metric, ChartRange range, CancellationToken ct = default) =>
            Go("series", () => inner.SeriesAsync(server, metric, range, ct));
        public Task<Reply<AlertsResponse>> AlertsAsync(CancellationToken ct = default) => Go("alerts", () => inner.AlertsAsync(ct));
        public Task<Reply<AlertHistoryResponse>> AlertHistoryAsync(int days, CancellationToken ct = default) => Go("history", () => inner.AlertHistoryAsync(days, ct));
        public Task<Reply<AlertRulesResponse>> AlertRulesAsync(CancellationToken ct = default) => Go("rules", () => inner.AlertRulesAsync(ct));
        public Task<Reply<IReadOnlyList<AlertSilence>>> SilencesAsync(CancellationToken ct = default) => Go("silences", () => inner.SilencesAsync(ct));
        public Task<Reply<CatalogResponse>> CatalogAsync(CancellationToken ct = default) => Go("catalog", () => inner.CatalogAsync(ct));
        public Task<Reply<IncidentsResponse>> IncidentsAsync(IncidentFilter? filter = null, CancellationToken ct = default) => Go("incidents", () => inner.IncidentsAsync(filter, ct));
        public Task<Reply<IncidentDetailResponse>> IncidentAsync(long id, CancellationToken ct = default) => Go("incident", () => inner.IncidentAsync(id, ct));
        public Task<Reply<IReadOnlyList<DeviceInfo>>> DevicesAsync(CancellationToken ct = default) => Go("devices", () => inner.DevicesAsync(ct));
        public Task CreateSilenceAsync(CreateSilenceRequest request, CancellationToken ct = default) => inner.CreateSilenceAsync(request, ct);
        public Task ExtendSilenceAsync(Guid id, double hours, string reason, CancellationToken ct = default) => inner.ExtendSilenceAsync(id, hours, reason, ct);
        public Task RemoveSilenceAsync(Guid id, CancellationToken ct = default) => inner.RemoveSilenceAsync(id, ct);
        public Task RevokeDeviceAsync(Guid id, CancellationToken ct = default) => inner.RevokeDeviceAsync(id, ct);
        public long CacheSizeBytes => inner.CacheSizeBytes;
        public bool ClearCache() => inner.ClearCache();
    }

    (SwitchableRyndaData Data, AppSession Session) NewSession(Hooked? live = null)
    {
        var data = new SwitchableRyndaData(live ?? new Hooked(Fixture(FixtureState.Bad)), () => Fixture());
        var session = new AppSession(data, new FixtureAccount(), new SettingsStore(directory), new FixedTime(), a => a());
        return (data, session);
    }

    static Task Save(SnapshotService service, string path) => service.SaveAsync(Path.GetFileName(path), path, () => throw new InvalidOperationException(), Ct);

    [Fact]
    public async Task Opening_a_snapshot_during_a_save_cancels_it_and_writes_nothing()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var live = new Hooked(Fixture(FixtureState.Bad))
        {
            Hook = async name => { if (name == "incidents") { reached.TrySetResult(); await gate.Task; } },
        };
        var (data, session) = NewSession(live);
        var service = new SnapshotService(session, data, new FixedTime());
        var notices = new List<string>();
        service.Notice += notices.Add;
        var path = Path.Combine(directory, "mixed.rynda");

        var save = Save(service, path);
        await reached.Task;
        session.OpenSnapshot(Read(await Make()));
        gate.SetResult();
        await save;

        Assert.False(File.Exists(path));
        Assert.Contains("сменился источник данных", Assert.Single(notices));
    }

    [Fact]
    public async Task Save_reads_one_source_from_start_to_end()
    {
        var (data, session) = NewSession();
        var service = new SnapshotService(session, data, new FixtureAccountTime());
        var path = Path.Combine(directory, "live.rynda");

        await Save(service, path);

        var copy = SnapshotFiles.Open(Read(File.ReadAllBytes(path)));
        Assert.Equal(2, (await copy.AlertsAsync(Ct)).Value.Firing.Count);   // «сбой» своих данных, а не снимка
    }

    sealed class FixtureAccountTime : TimeProvider { }

    [Fact]
    public async Task Late_sign_in_error_from_the_live_api_does_not_lock_a_snapshot()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var live = new Hooked(Fixture(FixtureState.Bad))
        {
            Hook = async name =>
            {
                if (name != "servers") return;
                reached.TrySetResult();
                await gate.Task;
                throw new SignInRequiredException("auth_required", "Нужен вход");
            },
        };
        var (_, session) = NewSession(live);

        var late = session.RefreshAsync();
        await reached.Task;
        session.OpenSnapshot(Read(await Make()));
        gate.SetResult();
        await late;
        await session.RefreshAsync();

        Assert.True(session.IsSnapshot);
        Assert.False(session.IsLocked);
        Assert.False(session.NeedsSignIn);
        Assert.Equal(0, session.AlertCount);
        Assert.False(session.IsRefreshing);
    }

    /* Сменили язык: экраны новые, а открытый снимок тот же; закрыли его - дальше прежнее демо */
    [Fact]
    public async Task Language_change_keeps_the_open_snapshot()
    {
        var (_, before) = NewSession(null);
        before.EnterDemo();
        before.OpenSnapshot(Read(await Make()));
        var asked = 0;
        before.LanguageChanged += (_, _) => asked++;
        Assert.True(before.UseLanguage("en"));
        Assert.Equal(1, asked);

        var (_, after) = NewSession(null);
        after.Continue(before);
        Assert.True(after.IsSnapshot);
        Assert.Equal(before.SnapshotTitle, after.SnapshotTitle);
        after.CloseSnapshot();
        Assert.True(after.IsDemo);

        var (_, third) = NewSession(null);
        third.Continue(after);
        Assert.False(third.IsSnapshot);
    }

    [Fact]
    public async Task Sign_in_loss_during_a_save_goes_to_the_session()
    {
        var live = new Hooked(Fixture())
        {
            Hook = name => name == "alerts" ? throw new SignInRequiredException("auth_required", "Нужен вход") : Task.CompletedTask,
        };
        var (data, session) = NewSession(live);
        var service = new SnapshotService(session, data, new FixedTime());
        var notices = new List<string>();
        service.Notice += notices.Add;

        await Save(service, Path.Combine(directory, "x.rynda"));

        Assert.True(session.IsLocked);
        Assert.True(session.NeedsSignIn);
        Assert.Contains("вход больше не действует", Assert.Single(notices));
    }

    [Fact]
    public async Task Password_change_during_a_save_goes_to_the_session()
    {
        var live = new Hooked(Fixture())
        {
            Hook = name => name == "servers" ? throw new PasswordChangeRequiredException("Смените пароль") : Task.CompletedTask,
        };
        var (data, session) = NewSession(live);
        var service = new SnapshotService(session, data, new FixedTime());

        await Save(service, Path.Combine(directory, "x.rynda"));

        Assert.True(session.MustChangePassword);
        Assert.True(session.NeedsSignIn);
    }

    // ---------- 5. живое подключение ----------

    [Fact]
    public async Task Live_connection_stops_over_a_snapshot_and_demo_and_returns_after()
    {
        var (_, session) = NewSession();
        var starts = 0;
        CancellationToken last = default;
        using var connector = new SessionConnector(ct => { Interlocked.Increment(ref starts); last = ct; return Task.Delay(Timeout.Infinite, ct); });
        var incidents = new IncidentsViewModel(new ClientOptions(), new SettingsStore(directory), new HttpClient());
        var live = new LiveConnection(session, connector, incidents, () => true);
        live.Attach();

        Assert.True(live.Start());
        await Wait(() => starts == 1);
        var first = last;

        session.OpenSnapshot(Read(await Make()));
        Assert.True(first.IsCancellationRequested);

        session.CloseSnapshot();
        await Wait(() => starts == 2);
        var second = last;
        Assert.False(second.IsCancellationRequested);

        session.EnterDemo();
        Assert.True(second.IsCancellationRequested);
        Assert.False(live.Start());
    }

    static async Task Wait(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20, Ct);
        Assert.True(condition());
    }

    // ---------- 6. история старого снимка ----------

    [Fact]
    public async Task Snapshot_and_demo_ignore_the_device_clock_when_filtering_incidents()
    {
        var future = new IncidentFilter(Since: DateTimeOffset.UtcNow.AddDays(100));
        var snapshot = SnapshotFiles.Open(Read(await Make()));

        Assert.NotEmpty((await snapshot.IncidentsAsync(future, Ct)).Value.Incidents);
        Assert.NotEmpty((await FixtureRyndaData.Demo().IncidentsAsync(future, Ct)).Value.Incidents);
        Assert.Empty((await Fixture().IncidentsAsync(future, Ct)).Value.Incidents);   // образцы из папки отбирают как раньше
        var server = (await snapshot.IncidentsAsync(new IncidentFilter(Server: "nope"), Ct)).Value.Incidents;
        Assert.Empty(server);   // остальные отборы работают
    }

    // ---------- 7. код сервера в 32 знака ----------

    [Fact]
    public async Task Server_code_of_32_characters_keeps_its_charts()
    {
        var code = new string('a', 32);
        var good = Read(await Make());
        var file = good.Entry("server-dorm")!;
        var read = Read(Rewrite(good, new() { ["server-" + code] = Encoding.UTF8.GetBytes(file) }));

        Assert.NotNull(read.Entry("server-" + code));
    }

    // ---------- 8, 9, 10. происхождение, период, неполный снимок ----------

    [Fact]
    public async Task Origin_and_reason_survive_open_and_resave()
    {
        var cached = Read(await Make(Fixture(FixtureState.Offline)));
        var opened = SnapshotFiles.Open(cached);

        var servers = await opened.ServersAsync(Ct);
        Assert.Equal(DataOrigin.Cache, servers.Origin);
        Assert.False(string.IsNullOrEmpty(servers.OfflineReason));
        Assert.Equal(DataOrigin.Cache, (await opened.AlertsAsync(Ct)).Origin);
        Assert.Equal(DataOrigin.Cache, (await opened.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Day, Ct)).Origin);

        var again = Read(await Make(opened));
        using var doc = JsonDocument.Parse(again.Entry("summary")!);
        Assert.Equal("cache", doc.RootElement.GetProperty("servers").GetProperty("origin").GetString());
        Assert.Equal("cache", JsonDocument.Parse(again.Entry("services")!).RootElement.GetProperty("origin").GetString());
    }

    [Fact]
    public async Task Snapshot_answers_charts_only_for_the_saved_range_and_resave_does_not_relabel()
    {
        var opened = SnapshotFiles.Open(Read(await Make(range: ChartRange.Week)));

        Assert.Equal("7d", (await opened.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Week, Ct)).Value.Range);
        var e = await Assert.ThrowsAsync<ApiUnavailableException>(() => opened.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Day, Ct));
        Assert.Contains("нет данных за этот период", e.Message);

        var resaved = Read(await Make(opened, range: ChartRange.Day));
        Assert.Equal("24h", resaved.Manifest.Range);
        Assert.Contains(resaved.Manifest.Missing!, m => m.Part == "series:dorm:cpu");
        Assert.Contains("графики", SnapshotArchive.MissingText(resaved.Manifest.Missing));
    }

    [Fact]
    public async Task Missing_parts_are_recorded_and_reported()
    {
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Incidents = _ => throw new ApiUnavailableException("API не отвечает"),
            Series = (s, m, r, ct) => s == "dorm" && m == ChartMetric.Disk
                ? throw new ApiUnavailableException("нет ряда")
                : SnapshotFiles.Sources(Fixture()).Series(s, m, r, ct),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "servers", null, ChartRange.Day, "Rynda", Moment, Ct);
        using var buffer = new MemoryStream();
        builder.Write(buffer);
        var read = Read(buffer.ToArray());

        Assert.Equal(["incidents", "series:dorm:disk"], read.Manifest.Missing!.Select(m => m.Part));
        Assert.Equal("API не отвечает", read.Manifest.Missing![0].Reason);
        Assert.Equal("история инцидентов, графики dorm", SnapshotArchive.MissingText(read.Manifest.Missing));
        Assert.Null(Read(await Make()).Manifest.Missing);   // полный снимок — без перечня
    }

    [Fact]
    public async Task Cli_save_warns_about_missing_parts_and_json_lists_them()
    {
        var path = Path.Combine(directory, "m.rynda");
        var human = await Cli(Answer, "snapshot", "save", path);
        var json = await Cli(Answer, "snapshot", "save", path, "--json");
        var shown = await Cli(null, "snapshot", "show", path);

        Assert.Equal(CliApp.Ok, human.Code);
        Assert.Contains("Внимание: снимок сохранён без: каталог", human.Err);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.Equal("catalog", doc.RootElement.GetProperty("missing")[0].GetProperty("part").GetString());
        Assert.Contains("В снимке нет: каталог", shown.Out);
    }

    // ---------- 11. состояния инцидентов в CLI ----------

    [Fact]
    public async Task Cli_show_counts_incident_states_like_the_app()
    {
        var original = (await Fixture().IncidentsAsync(ct: Ct)).Value;
        IncidentSummary Item(long id, string state, DateTimeOffset? resolved) =>
            new(id, "t", "dorm", null, Moment.AddHours(-id), resolved, state, null, 0);
        var changed = original with
        {
            Incidents = [Item(1, "open", null), Item(2, "resolved", Moment), Item(3, "unknown", null), Item(4, "resolved", null)],
        };
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Incidents = _ => Task.FromResult((new Fetched<IncidentsResponse>(changed, Moment, DataOrigin.Live), (string?)null)),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "servers", null, ChartRange.Day, "Rynda", Moment, Ct);
        var path = Path.Combine(directory, "i.rynda");
        SnapshotArchive.WriteFileAtomic(path, builder.Write);

        var r = await Cli(null, "snapshot", "show", path, "--json");
        using var doc = JsonDocument.Parse(r.Out);
        var counts = doc.RootElement.GetProperty("incidents");

        Assert.Equal(4, counts.GetProperty("total").GetInt32());
        Assert.Equal(1, counts.GetProperty("open").GetInt32());
        Assert.Equal(1, counts.GetProperty("unknown").GetInt32());
        var text = await Cli(null, "snapshot", "show", path);
        Assert.Contains("Инциденты: 4, открыто 1, не подтверждено 1", text.Out);
    }

    // ---------- 12. адреса каталога ----------

    [Fact]
    public async Task Catalog_items_with_foreign_schemes_are_dropped_from_a_snapshot()
    {
        var catalog = (await Fixture().CatalogAsync(Ct)).Value;
        var template = catalog.Items[0];
        var changed = catalog with
        {
            Items =
            [
                template with { Url = "https://example.org/" },
                template with { Id = Guid.NewGuid(), Url = "javascript:alert(1)" },
                template with { Id = Guid.NewGuid(), Url = "file:///etc/passwd" },
                template with { Id = Guid.NewGuid(), Url = "http://example.net/" },
            ],
        };
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Catalog = _ => Task.FromResult((new Fetched<CatalogResponse>(changed, Moment, DataOrigin.Live), (string?)null)),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "sites", null, ChartRange.Day, "Rynda", Moment, Ct);
        using var buffer = new MemoryStream();
        builder.Write(buffer);

        var items = (await SnapshotFiles.Open(Read(buffer.ToArray())).CatalogAsync(Ct)).Value.Items;

        Assert.Equal(["https://example.org/", "http://example.net/"], items.Select(i => i.Url));
    }

    // ---------- второй круг ревью ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Older_refresh_finishing_later_does_not_roll_back_a_newer_result(bool signInError)
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var calls = 0;
        var live = new Hooked(Fixture(FixtureState.Bad))
        {
            Hook = async name =>
            {
                if (name != "servers" || Interlocked.Increment(ref calls) != 1) return;
                reached.TrySetResult();
                await gate.Task;
                throw signInError ? new SignInRequiredException("auth_required", "Нужен вход") : new ApiUnavailableException("поздний сбой");
            },
        };
        var (_, session) = NewSession(live);

        var older = session.RefreshAsync();
        await reached.Task;
        await session.RefreshAsync();
        Assert.Equal(ConnectionState.Problem, session.State);
        Assert.Equal(2, session.AlertCount);
        Assert.True(session.IsRefreshing);

        gate.SetResult();
        await older;

        Assert.Equal(ConnectionState.Problem, session.State);
        Assert.Equal(2, session.AlertCount);
        Assert.False(session.IsLocked);
        Assert.False(session.NeedsSignIn);
        Assert.False(session.IsRefreshing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_auth_error_during_a_save_does_not_touch_an_opened_snapshot(bool password)
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var live = new Hooked(Fixture())
        {
            Hook = async name =>
            {
                if (name != "incidents") return;
                reached.TrySetResult();
                await gate.Task;
                throw password ? new PasswordChangeRequiredException("Смените пароль") : new SignInRequiredException("auth_required", "Нужен вход");
            },
        };
        var (data, session) = NewSession(live);
        var service = new SnapshotService(session, data, new FixedTime());
        var notices = new List<string>();
        service.Notice += notices.Add;

        var save = Save(service, Path.Combine(directory, "late.rynda"));
        await reached.Task;
        session.OpenSnapshot(Read(await Make()));
        gate.SetResult();
        await save;

        Assert.True(session.IsSnapshot);
        Assert.False(session.IsLocked);
        Assert.False(session.NeedsSignIn);
        Assert.False(session.MustChangePassword);
        Assert.Contains("сменился источник данных", Assert.Single(notices));
    }

    [Fact]
    public async Task Null_elements_and_missing_fields_are_refused()
    {
        var good = Read(await Make());
        string Set(string entry, Action<System.Text.Json.Nodes.JsonObject> edit)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(good.Entry(entry)!)!.AsObject();
            edit(node);
            return node.ToJsonString();
        }
        byte[] B(string text) => Encoding.UTF8.GetBytes(text);

        var nullServer = Set("summary", n => n["servers"]!["data"]!["servers"]!.AsArray().Add(null));
        Assert.Contains("summary.json", Assert.Throws<SnapshotException>(() => Read(Rewrite(good, new() { ["summary"] = B(nullServer) }))).Message);

        var nullIncident = Set("incidents", n => n["data"]!["incidents"]!.AsArray().Add(null));
        Assert.Contains("incidents.json", Assert.Throws<SnapshotException>(() => Read(Rewrite(good, new() { ["incidents"] = B(nullIncident) }))).Message);

        var noSeriesAt = Set("server-dorm", n => n["data"]!["series"]!["cpu"]!.AsObject().Remove("at"));
        Assert.Contains("server-dorm.json", Assert.Throws<SnapshotException>(() => Read(Rewrite(good, new() { ["server-dorm"] = B(noSeriesAt) }))).Message);

        var nullPoint = Set("server-dorm", n => n["data"]!["series"]!["cpu"]!["points"]!.AsArray().Add(null));
        Assert.Throws<SnapshotException>(() => Read(Rewrite(good, new() { ["server-dorm"] = B(nullPoint) })));

        var manifest = JsonSerializer.Serialize(good.Manifest, ApiClient.Json).TrimEnd('}') + ",\"missing\":[null]}";
        var bad = Zip(good.Entries.Select(e => (e.Key + ".json", B(e.Value))).Append(("manifest.json", B(manifest))));
        Assert.Contains("перечень", Assert.Throws<SnapshotException>(() => Read(bad)).Message);
    }

    [Fact]
    public async Task Missing_marks_survive_open_and_resave()
    {
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Incidents = _ => throw new ApiUnavailableException("API не отвечает"),
            Series = (s, m, r, ct) => s == "dorm" && m == ChartMetric.Disk
                ? throw new ApiUnavailableException("нет ряда")
                : SnapshotFiles.Sources(Fixture()).Series(s, m, r, ct),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "servers", null, ChartRange.Day, "Rynda", Moment, Ct);
        using var buffer = new MemoryStream();
        builder.Write(buffer);
        var opened = SnapshotFiles.Open(Read(buffer.ToArray()));

        var e = await Assert.ThrowsAsync<ApiUnavailableException>(() => opened.SeriesAsync("dorm", ChartMetric.Disk, ChartRange.Day, Ct));
        Assert.Contains("нет этого графика", e.Message);
        Assert.NotEmpty((await opened.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Day, Ct)).Value.Points);

        var again = Read(await Make(opened));
        Assert.Equal(["incidents", "series:dorm:disk"], again.Manifest.Missing!.Select(m => m.Part));
        Assert.Contains("API не отвечает", again.Manifest.Missing![0].Reason);
    }

    sealed class CancelAfterWrite : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new OperationCanceledException();
    }

    [Fact]
    public async Task Cancelled_storage_write_warns_that_the_file_may_be_damaged()
    {
        var (_, session) = NewSession();
        var service = new SnapshotService(session, Fixture(), new FixedTime());
        var notices = new List<string>();
        service.Notice += notices.Add;

        await service.SaveAsync("doc", null, () => Task.FromResult<Stream>(new CancelAfterWrite()), Ct);

        Assert.Contains("неполным", Assert.Single(notices));
    }

    [Fact]
    public void New_snapshot_files_are_private_and_replacing_keeps_the_old_mode()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "права Unix");
        var fresh = Path.Combine(directory, "new.rynda");
        SnapshotArchive.WriteFileAtomic(fresh, o => o.Write("x"u8));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fresh));

        var private600 = Path.Combine(directory, "p.rynda");
        File.WriteAllText(private600, "старое");
        File.SetUnixFileMode(private600, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        SnapshotArchive.WriteFileAtomic(private600, o => o.Write("новое"u8));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(private600));

        var readOnly = Path.Combine(directory, "r.rynda");
        File.WriteAllText(readOnly, "старое");
        File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        SnapshotArchive.WriteFileAtomic(readOnly, o => o.Write("новое"u8));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.GroupRead, File.GetUnixFileMode(readOnly));
        Assert.Equal("новое", File.ReadAllText(readOnly));
    }

    // ---------- вспомогательное: CLI с «настоящим» API из образцов ----------

    static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    static HttpResponseMessage Answer(HttpRequestMessage request)
    {
        var data = DataDirectory();
        string Data(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(data, name + ".json"))).RootElement.GetProperty("data").GetRawText();
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "summary.json"))).RootElement;
        var path = request.RequestUri!.AbsolutePath.Replace("/rynda/api/", "");
        switch (path)
        {
            case "servers": return Ok(summary.GetProperty("servers").GetProperty("data").GetRawText());
            case "alerts": return Ok(summary.GetProperty("alerts").GetProperty("data").GetRawText());
            case "services": return Ok(Data("services"));
            case "certs": return Ok(Data("certs"));
            case "alerts/history": return Ok(Data("alerts-history"));
            case "alerts/rules": return Ok(Data("alerts-rules"));
            case "incidents": return Ok(Data("incidents"));
        }
        if (path.StartsWith("servers/", StringComparison.Ordinal) && path.EndsWith("/series", StringComparison.Ordinal))
        {
            var code = path.Split('/')[1];
            var metric = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["metric"]!;
            var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, $"server-{code}.json"))).RootElement
                .GetProperty("data").GetProperty("series").GetProperty(metric);
            return Ok($$"""{"server":"{{code}}","metric":"{{metric}}","range":"24h","stepSeconds":300,"points":{{file.GetProperty("points").GetRawText()}},"from":{{file.GetProperty("from").GetRawText()}},"to":{{file.GetProperty("to").GetRawText()}}}""");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);   // каталога нет — снимок без него
    }

    sealed class Responder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    async Task<(int Code, string Out, string Err)> Cli(Func<HttpRequestMessage, HttpResponseMessage>? answer, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var env = new CliEnvironment
        {
            DataDirectory = directory, Zone = TimeZoneInfo.Utc, Time = new FixedTime(),
            Handler = answer is null ? null : new Responder(answer),
        };
        var code = await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", .. args], output, error, env);
        return (code, output.ToString(), error.ToString());
    }

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
    }
}
