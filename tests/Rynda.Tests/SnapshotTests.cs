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

/* Снимок состояния .rynda: формат архива, круг «записать — прочитать», режим снимка в приложении и команды rynda snapshot */
public sealed class SnapshotTests : IDisposable
{
    static readonly DateTimeOffset Moment = new(2026, 12, 2, 23, 27, 0, TimeSpan.Zero);
    static readonly string[] Codes = ["spb", "ams", "prg", "msk", "dorm", "sgp"];

    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-snapshot-{Guid.NewGuid():N}");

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

    static async Task<byte[]> Make(string section = "servers", string? server = null, ChartRange range = ChartRange.Day,
        FixtureState state = FixtureState.Ok)
    {
        using var buffer = new MemoryStream();
        await SnapshotFiles.SaveAsync(Fixture(state), buffer, section, server, range, new FixedTime(), Ct);
        return buffer.ToArray();
    }

    static SnapshotContents Read(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return SnapshotArchive.Read(stream);
    }

    static string Json<T>(T value) => JsonSerializer.Serialize(value, ApiClient.Json);

    static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    // ---------- формат ----------

    [Fact]
    public async Task Round_trip_returns_the_same_data_for_every_screen()
    {
        var original = Fixture();
        var contents = Read(await Make(range: ChartRange.Week));
        var copy = SnapshotFiles.Open(contents);

        Assert.Equal(Json((await original.ServersAsync(Ct)).Value), Json((await copy.ServersAsync(Ct)).Value));
        Assert.Equal(Json((await original.ServicesAsync(Ct)).Value), Json((await copy.ServicesAsync(Ct)).Value));
        Assert.Equal(Json((await original.CertsAsync(Ct)).Value), Json((await copy.CertsAsync(Ct)).Value));
        Assert.Equal(Json((await original.CatalogAsync(Ct)).Value), Json((await copy.CatalogAsync(Ct)).Value));
        Assert.Equal(Json((await original.AlertsAsync(Ct)).Value), Json((await copy.AlertsAsync(Ct)).Value));
        Assert.Equal(Json((await original.SilencesAsync(Ct)).Value), Json((await copy.SilencesAsync(Ct)).Value));
        Assert.Equal(Json((await original.AlertHistoryAsync(30, Ct)).Value), Json((await copy.AlertHistoryAsync(30, Ct)).Value));
        Assert.Equal(Json((await original.AlertRulesAsync(Ct)).Value), Json((await copy.AlertRulesAsync(Ct)).Value));
        Assert.Equal(Json((await original.IncidentsAsync(ct: Ct)).Value), Json((await copy.IncidentsAsync(ct: Ct)).Value));
        foreach (var code in Codes)
        {
            foreach (var metric in new[] { ChartMetric.Cpu, ChartMetric.Ram, ChartMetric.Disk, ChartMetric.Load })
            {
                var a = (await original.SeriesAsync(code, metric, ChartRange.Day, Ct)).Value;
                var b = (await copy.SeriesAsync(code, metric, ChartRange.Week, Ct)).Value;
                Assert.Equal(Json(a.Points), Json(b.Points));
                Assert.Equal(a.From, b.From);
                Assert.Equal(a.To, b.To);
            }
        }
    }

    [Fact]
    public async Task Manifest_records_when_and_what_was_open()
    {
        var m = Read(await Make("servers", "dorm", ChartRange.Week)).Manifest;

        Assert.Equal(1, m.Format);
        Assert.Equal(Moment, m.CreatedAt);
        Assert.StartsWith("Rynda ", m.App);
        Assert.Equal("servers", m.Section);
        Assert.Equal("dorm", m.Server);
        Assert.Equal("7d", m.Range);

        var plain = Read(await Make("alerts")).Manifest;
        Assert.Null(plain.Server);
        Assert.Equal("24h", plain.Range);
    }

    [Fact]
    public async Task Archive_is_a_zip_with_readable_json_files()
    {
        using var zip = new ZipArchive(new MemoryStream(await Make()), ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();

        Assert.Contains("manifest.json", names);
        Assert.Contains("summary.json", names);
        Assert.Contains("server-dorm.json", names);
        Assert.Contains("incidents.json", names);
        using var reader = new StreamReader(zip.GetEntry("summary.json")!.Open());
        using var doc = JsonDocument.Parse(reader.ReadToEnd());
        Assert.True(doc.RootElement.GetProperty("servers").GetProperty("data").GetProperty("servers").GetArrayLength() == 6);
    }

    [Fact]
    public async Task Series_that_did_not_load_stay_empty_and_the_screen_still_opens()
    {
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Series = (server, metric, range, ct) => metric == ChartMetric.Disk
                ? throw new ApiUnavailableException("нет данных")
                : SnapshotFiles.Sources(Fixture()).Series(server, metric, range, ct),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "servers", null, ChartRange.Day, "Rynda test", Moment, Ct);
        using var buffer = new MemoryStream();
        builder.Write(buffer);
        buffer.Position = 0;
        var copy = SnapshotFiles.Open(SnapshotArchive.Read(buffer));

        await Assert.ThrowsAsync<ApiUnavailableException>(() => copy.SeriesAsync("dorm", ChartMetric.Disk, ChartRange.Day, Ct));   // «нет данных», не пустой ответ
        Assert.NotEmpty((await copy.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Day, Ct)).Value.Points);
    }

    /* Базы в снимке: номера записей не настоящие, графики только за сохранённый период, и сколько бы баз ни было, файл открывается */
    [Fact]
    public async Task Databases_in_a_snapshot()
    {
        var real = Enumerable.Range(0, 120).Select(i => new WatchEntry(Guid.NewGuid(), WatchKind.Database, $"База {i}", $"10.0.0.{i}:5432", new(), null, false, 1,
            null, new DatabaseOptions(DatabaseType.PostgreSql, "rynda"), true)).ToList();
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Watches = _ => Task.FromResult<(Fetched<WatchesResponse>, string?)>((new(new WatchesResponse(real, true), Moment, DataOrigin.Live), null)),
            WatchSeries = (id, metric, range, _) => Task.FromResult(new Fetched<SeriesResponse>(
                new SeriesResponse("x", metric, ApiClient.Name(range), 60, [new ChartPoint(Moment, real.FindIndex(w => w.Id == id))], Moment, Moment), Moment, DataOrigin.Live)),
        };
        var builder = await SnapshotCollector.CollectAsync(sources, "bases", null, ChartRange.Day, "Rynda test", Moment, Ct);
        using var buffer = new MemoryStream();
        builder.Write(buffer);
        buffer.Position = 0;
        var contents = SnapshotArchive.Read(buffer);
        var copy = SnapshotFiles.Open(contents);

        Assert.All(real, w => Assert.DoesNotContain(contents.Entries, e => e.Key.Contains(w.Id.ToString()) || e.Value.Contains(w.Id.ToString())));
        var seventh = (await copy.WatchesAsync(Ct)).Value.Items[7];
        Assert.Equal(7, Assert.Single((await copy.WatchSeriesAsync(seventh.Id, "time", ChartRange.Day, Ct)).Value.Points).Value);
        await Assert.ThrowsAsync<ApiUnavailableException>(() => copy.WatchSeriesAsync(seventh.Id, "time", ChartRange.Week, Ct));
    }

    [Fact]
    public async Task Unknown_server_is_refused_when_collecting()
    {
        var e = await Assert.ThrowsAsync<SnapshotException>(() =>
            SnapshotCollector.CollectAsync(SnapshotFiles.Sources(Fixture()), "servers", "nope", ChartRange.Day, "Rynda", Moment, Ct));
        Assert.Contains("нет среди показываемых", e.Message);
    }

    [Fact]
    public async Task Sign_in_loss_is_not_swallowed_while_collecting()
    {
        var sources = SnapshotFiles.Sources(Fixture()) with
        {
            Services = _ => throw new SignInRequiredException("unauthorized", "Нужен вход"),
        };
        await Assert.ThrowsAsync<SignInRequiredException>(() =>
            SnapshotCollector.CollectAsync(sources, "servers", null, ChartRange.Day, "Rynda", Moment, Ct));
    }

    [Theory]
    [InlineData("не архив", "не похож на снимок")]
    [InlineData("пустой архив", "нет manifest.json")]
    [InlineData("новый формат", "более новой версией")]
    [InlineData("старый формат", "Неизвестный формат")]
    [InlineData("раздел", "неизвестный раздел")]
    [InlineData("период", "неизвестный период")]
    [InlineData("код сервера", "неверный код сервера")]
    [InlineData("нет сводки", "нет summary.json")]
    [InlineData("сводка без серверов", "нет серверов или алертов")]
    [InlineData("не JSON", "не JSON")]
    [InlineData("манифест не читается", "«manifest.json» — не JSON")]
    public async Task Broken_files_are_explained_in_words(string what, string expected)
    {
        var good = Read(await Make());
        string Manifest(string section = "servers", string range = "24h", string? server = null, int format = 1) =>
            $$"""{"format":{{format}},"createdAt":"2026-12-02T23:27:00Z","app":"Rynda","section":"{{section}}","server":{{(server is null ? "null" : $"\"{server}\"")}},"range":"{{range}}"}""";
        var summary = good.Entry("summary")!;
        var bytes = what switch
        {
            "не архив" => Encoding.UTF8.GetBytes("это просто текст, а не zip"),
            "пустой архив" => Zip(("summary.json", summary)),
            "новый формат" => Zip(("manifest.json", Manifest(format: 2)), ("summary.json", summary)),
            "старый формат" => Zip(("manifest.json", Manifest(format: 0)), ("summary.json", summary)),
            "раздел" => Zip(("manifest.json", Manifest(section: "nope")), ("summary.json", summary)),
            "период" => Zip(("manifest.json", Manifest(range: "5m")), ("summary.json", summary)),
            "код сервера" => Zip(("manifest.json", Manifest(server: "../x")), ("summary.json", summary)),
            "нет сводки" => Zip(("manifest.json", Manifest())),
            "сводка без серверов" => Zip(("manifest.json", Manifest()), ("summary.json", "{\"at\":\"2026-12-02T23:27:00Z\"}")),
            "не JSON" => Zip(("manifest.json", Manifest()), ("summary.json", summary), ("services.json", "{oops")),
            _ => Zip(("manifest.json", "{"), ("summary.json", summary)),
        };

        var e = Assert.Throws<SnapshotException>(() => Read(bytes));
        Assert.Contains(expected, e.Message);
    }

    [Fact]
    public void Foreign_names_inside_the_archive_are_ignored()
    {
        var bytes = Zip(("../evil.json", "{}"), ("dir/x.json", "{}"), ("readme.txt", "x"));
        var e = Assert.Throws<SnapshotException>(() => Read(bytes));
        Assert.Contains("нет manifest.json", e.Message);
    }

    // ---------- режим снимка в приложении ----------

    sealed class Setup(AppSession session, SwitchableRyndaData data)
    {
        public AppSession Session { get; } = session;
        public SwitchableRyndaData Data { get; } = data;
    }

    /* Свои данные — «сбой» (два алерта), снимок — «всё в порядке»: по алертам видно, откуда читает приложение */
    Setup NewSession(bool signedIn = true)
    {
        var data = new SwitchableRyndaData(Fixture(FixtureState.Bad), () => Fixture());
        var session = new AppSession(data, new FixtureAccount(signedIn), new SettingsStore(directory), new FixedTime(), a => a());
        return new(session, data);
    }

    [Fact]
    public async Task Opening_a_snapshot_switches_the_source_and_closing_returns_to_live_data()
    {
        var s = NewSession();
        await s.Session.RefreshAsync();
        Assert.Equal(2, s.Session.AlertCount);
        Assert.False(s.Session.IsSnapshot);

        var changed = 0;
        s.Session.SourceChanged += (_, _) => changed++;
        s.Session.OpenSnapshot(Read(await Make()));
        await s.Session.RefreshAsync();

        Assert.True(s.Session.IsSnapshot);
        Assert.NotNull(s.Data.Snapshot);
        Assert.Equal("Снимок от 2 дек, 23:27", s.Session.SnapshotTitle);
        Assert.Equal(0, s.Session.AlertCount);
        Assert.Equal(ConnectionState.Online, s.Session.State);
        Assert.Contains("снимок от", s.Session.UpdatedText);
        Assert.Equal(1, changed);

        var closed = 0;
        s.Session.SnapshotClosed += (_, _) => closed++;
        s.Session.CloseSnapshot();
        await s.Session.RefreshAsync();

        Assert.False(s.Session.IsSnapshot);
        Assert.Null(s.Data.Snapshot);
        Assert.Null(s.Session.SnapshotTitle);
        Assert.Equal(2, s.Session.AlertCount);
        Assert.Equal(2, changed);
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task Snapshot_works_without_sign_in_and_closing_it_asks_for_sign_in_again()
    {
        var s = NewSession(signedIn: false);
        await s.Session.RefreshAsync();
        Assert.True(s.Session.NeedsSignIn);

        s.Session.OpenSnapshot(Read(await Make()));
        await s.Session.RefreshAsync();
        Assert.False(s.Session.NeedsSignIn);
        Assert.NotEqual(ConnectionState.Offline, s.Session.State);
        Assert.Equal(6, (await s.Data.ServersAsync(Ct)).Value.Servers.Count);

        s.Session.CloseSnapshot();
        await s.Session.RefreshAsync();
        Assert.True(s.Session.NeedsSignIn);
    }

    [Fact]
    public async Task Snapshot_wins_over_demo_and_closing_it_returns_to_demo()
    {
        var s = NewSession(signedIn: false);
        s.Session.EnterDemo();
        s.Session.OpenSnapshot(Read(await Make()));
        Assert.NotNull(s.Data.Snapshot);
        Assert.True(s.Session.IsDemo && s.Session.IsSnapshot);

        s.Session.CloseSnapshot();
        await s.Session.RefreshAsync();
        Assert.True(s.Session.IsDemo);
        Assert.False(s.Session.NeedsSignIn);
        Assert.Null(s.Data.Snapshot);
    }

    [Fact]
    public async Task Snapshot_mode_does_not_poll_on_a_timer()
    {
        var time = new TickTime();
        var data = new SwitchableRyndaData(Fixture(FixtureState.Bad), () => Fixture());
        using var session = new AppSession(data, new FixtureAccount(), new SettingsStore(directory), time, a => a());
        session.Start();
        await Task.Delay(50, Ct);
        session.OpenSnapshot(Read(await Make()));
        await session.RefreshAsync();
        var updated = session.UpdatedAt;
        data.Snapshot = SnapshotFiles.Open(Read(await Make(state: FixtureState.Bad)));   // источник поменялся бы, если бы опрос шёл

        time.Tick();
        await Task.Delay(50, Ct);

        Assert.Equal(updated, session.UpdatedAt);
        Assert.Equal(0, session.AlertCount);
    }

    sealed class TickTime : TimeProvider
    {
        TimerCallback? callback;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            this.callback = callback;
            return new Fake();
        }
        public void Tick() => callback!(null);
        sealed class Fake : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // ---------- возврат на экран ----------

    ServiceProvider Services() =>
        Rynda.App.App.BuildServices(new SettingsStore(directory), s => s.AddSingleton<IAccount>(new FixtureAccount(signedIn: false)));

    [Fact]
    public async Task Opening_restores_section_server_and_period()
    {
        using var services = Services();
        _ = services.GetRequiredService<ShellViewModel>();   // оболочка подписывается на открытие снимка
        var session = services.GetRequiredService<AppSession>();

        session.OpenSnapshot(Read(await Make("servers", "dorm", ChartRange.Week)));
        await session.RefreshAsync();

        Assert.Equal(Section.Servers, session.Navigator.Current);
        var page = Assert.IsType<ServerViewModel>(session.Navigator.Page);
        Assert.Equal("dorm", page.ServerId);
        Assert.Equal(ChartRange.Week, page.Range);

        session.OpenSnapshot(Read(await Make("alerts")));
        Assert.Equal(Section.Alerts, session.Navigator.Current);
        Assert.IsType<AlertsViewModel>(session.Navigator.Page);

        session.OpenSnapshot(Read(await Make("history")));
        Assert.Equal(Section.History, session.Navigator.Current);
    }

    [Fact]
    public void Saving_from_settings_remembers_the_screen_that_was_open_before()
    {
        using var services = Services();
        _ = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<AppSession>();
        var snapshots = services.GetRequiredService<SnapshotService>();

        session.Navigator.Select(Section.Alerts);
        Assert.Equal(("alerts", null, ChartRange.Day), snapshots.Capture());
        session.Navigator.Select(Section.Settings);
        Assert.Equal(("alerts", null, ChartRange.Day), snapshots.Capture());

        session.Navigator.Select(Section.Servers);
        var servers = Assert.IsType<ServersViewModel>(session.Navigator.Root(Section.Servers));
        servers.OpenServer("sgp").PeriodIndex = 3;
        session.Navigator.Select(Section.Settings);
        Assert.Equal(("servers", "sgp", ChartRange.Month), snapshots.Capture());
    }

    [Fact]
    public async Task Broken_file_is_reported_and_the_app_stays_on_its_own_data()
    {
        using var services = Services();
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<AppSession>();
        var path = Path.Combine(directory, "broken.rynda");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(path, "мусор", Ct);

        shell.Snapshots.OpenPath(path);

        Assert.False(session.IsSnapshot);
        Assert.Contains("Не удалось открыть «broken.rynda»", shell.ToastText);
    }

    [Fact]
    public async Task Open_by_path_loads_a_saved_file()
    {
        using var services = Services();
        var shell = services.GetRequiredService<ShellViewModel>();
        var session = services.GetRequiredService<AppSession>();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ok.rynda");
        await File.WriteAllBytesAsync(path, await Make("sites"), Ct);

        shell.Snapshots.OpenPath(path);

        Assert.True(session.IsSnapshot);
        Assert.Equal(Section.Sites, session.Navigator.Current);
    }

    // ---------- командная строка ----------

    async Task<(int Code, string Out, string Err)> Cli(Func<HttpRequestMessage, HttpResponseMessage>? answer, params string[] args)
    {
        Directory.CreateDirectory(directory);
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

    sealed class Responder(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer(request));
    }

    static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Show_prints_a_summary_without_network_or_sign_in()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "s.rynda");
        await File.WriteAllBytesAsync(path, await Make(state: FixtureState.Bad), Ct);

        var r = await Cli(null, "snapshot", "show", path);

        Assert.Equal(CliApp.Ok, r.Code);
        Assert.Contains("Снимок состояния — 2 декабря 23:27", r.Out);
        Assert.Contains("Серверы: 5 из 6 в сети", r.Out);
        Assert.Contains("sgp", r.Out);
        Assert.Contains("нет связи", r.Out);
        Assert.Contains("Сервисы и сайты: отвечают", r.Out);
        Assert.Contains("Алерты: срабатывают 2", r.Out);
        Assert.Contains("Инциденты:", r.Out);
        Assert.Equal("", r.Err);
    }

    [Fact]
    public async Task Show_json_has_the_same_numbers()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "s.rynda");
        await File.WriteAllBytesAsync(path, await Make(), Ct);

        var r = await Cli(null, "snapshot", "show", path, "--json");

        Assert.Equal(CliApp.Ok, r.Code);
        using var doc = JsonDocument.Parse(r.Out);
        var root = doc.RootElement;
        Assert.Equal(6, root.GetProperty("servers").GetArrayLength());
        Assert.Equal(0, root.GetProperty("alerts").GetProperty("firing").GetInt32());
        Assert.True(root.GetProperty("services").GetProperty("total").GetInt32() > 0);
        Assert.True(root.GetProperty("incidents").GetProperty("total").GetInt32() >= 0);
    }

    [Fact]
    public async Task Show_reports_missing_and_broken_files_with_exit_code_1()
    {
        Directory.CreateDirectory(directory);
        var broken = Path.Combine(directory, "broken.rynda");
        await File.WriteAllTextAsync(broken, "мусор", Ct);

        var missing = await Cli(null, "snapshot", "show", Path.Combine(directory, "нет.rynda"));
        var bad = await Cli(null, "snapshot", "show", broken);

        Assert.Equal(CliApp.Failed, missing.Code);
        Assert.Contains("Файл не найден", missing.Err);
        Assert.Equal(CliApp.Failed, bad.Code);
        Assert.Contains("не похож на снимок", bad.Err);
    }

    [Fact]
    public async Task Save_requires_the_rynda_extension()
    {
        var r = await Cli(null, "snapshot", "save", Path.Combine(directory, "x.zip"));

        Assert.NotEqual(CliApp.Ok, r.Code);
        Assert.Contains(".rynda", r.Err);
    }

    [Fact]
    public async Task Save_without_sign_in_exits_with_code_4_and_writes_nothing()
    {
        var path = Path.Combine(directory, "s.rynda");

        var r = await Cli(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"code":"auth_required","title":"Нужен вход","detail":"Нужен вход"}""", Encoding.UTF8, "application/json"),
        }, "snapshot", "save", path);

        Assert.Equal(CliApp.SignIn, r.Code);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Save_writes_a_file_that_show_and_the_app_can_read()
    {
        var data = DataDirectory();
        string Data(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(data, name + ".json"))).RootElement.GetProperty("data").GetRawText();
        var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "summary.json"))).RootElement;
        HttpResponseMessage Answer(HttpRequestMessage request)
        {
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
        var file = Path.Combine(directory, "cli.rynda");

        var saved = await Cli(Answer, "snapshot", "save", file, "--server", "dorm", "--range", "7d");

        Assert.Equal(CliApp.Ok, saved.Code);
        Assert.Contains("Снимок сохранён", saved.Out);
        var contents = Read(await File.ReadAllBytesAsync(file, Ct));
        Assert.Equal("dorm", contents.Manifest.Server);
        Assert.Equal("7d", contents.Manifest.Range);
        Assert.Equal("servers", contents.Manifest.Section);
        Assert.Null(contents.Entry("catalog"));
        Assert.NotNull(contents.Entry("server-dorm"));
        var copy = SnapshotFiles.Open(contents);
        Assert.Equal(6, (await copy.ServersAsync(Ct)).Value.Servers.Count);
        Assert.NotEmpty((await copy.SeriesAsync("dorm", ChartMetric.Cpu, ChartRange.Week, Ct)).Value.Points);

        var shown = await Cli(null, "snapshot", "show", file);
        Assert.Equal(CliApp.Ok, shown.Code);
        Assert.Contains("сервер dorm", shown.Out);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (IOException) { }   // кеш приложения ещё дописывается фоновой загрузкой экрана
    }
}
