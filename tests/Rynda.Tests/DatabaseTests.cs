using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Rynda.Api.Metrics;
using Rynda.Api.Watches;
using Rynda.Config;
using Rynda.Core;

namespace Rynda.Tests;

/* Проверка баз на настоящих серверах. Пользователь создаётся той самой командой, которую показывает приложение */
public sealed class DatabaseProberTests
{
    const string Secret = "vK7r-Qm2x-9TfL-aB'1";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly DatabaseProber Prober = new(new SystemResolver());
    static Task<ProbeResult> Run(string target, DatabaseOptions o, string? password) => Prober.RunAsync(target, new DatabaseAccess(o, password), TimeSpan.FromSeconds(12), Ct);

    static async Task<IContainer> StartAsync(string image, int port, string ready, Dictionary<string, string>? env = null, params string[] command)
    {
        var b = new ContainerBuilder(image).WithPortBinding(port, true).WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("sh", "-c", ready));
        foreach (var (k, v) in env ?? []) b = b.WithEnvironment(k, v);
        if (command.Length > 0) b = b.WithCommand(command);
        var c = b.Build();
        await c.StartAsync(Ct);
        return c;
    }

    static async Task Exec(IContainer c, params string[] command)
    {
        var r = await c.ExecAsync(command, Ct);
        Assert.True(r.ExitCode == 0, r.Stderr + r.Stdout);
    }

    [Theory]
    [InlineData("postgres:18")]
    [InlineData("postgres:14-alpine")]
    public async Task Postgres(string image)
    {
        await using var c = await StartAsync(image, 5432, "pg_isready -h 127.0.0.1 -U postgres", new() { ["POSTGRES_PASSWORD"] = "admin" });
        var target = $"127.0.0.1:{c.GetMappedPublicPort(5432)}";
        var kind = DatabaseKind.Of(DatabaseType.PostgreSql);
        foreach (var sql in kind.Command("rynda", Secret, null).Split('\n')) await Exec(c, "psql", "-U", "postgres", "-c", sql);
        var o = new DatabaseOptions(DatabaseType.PostgreSql, "rynda");

        var ok = await Run(target, o, Secret);
        Assert.True(ok.Up, ok.Problem);
        Assert.InRange(ok.Database!.Connections!.Value, 1, 20);
        Assert.Equal(100, ok.Database.MaxConnections);
        Assert.True(ok.Database.SizeBytes > 1_000_000);
        Assert.Null(ok.Database.LagSeconds);
        Assert.Null(ok.Database.Note);
        Assert.StartsWith("PostgreSQL 1", ok.Database.Version);
        Assert.False(ok.IsAdmin);
        Assert.InRange(ok.Seconds, 0, 2);

        Assert.True((await Run(target, o with { User = "postgres" }, "admin")).IsAdmin);
        var wrong = await Run(target, o, "не тот");
        Assert.Equal((ProbeFailure.Login, "имя или пароль не подошли"), (wrong.Failure, wrong.Problem));
        Assert.DoesNotContain("не тот", wrong.Hint);
        Assert.Contains("базы \"shop\"", (await Run(target, o with { Name = "shop" }, Secret)).Problem);
        Assert.Equal(ProbeFailure.Tls, (await Run(target, o with { Tls = DatabaseTls.Require }, Secret)).Failure);

        /* Без pg_monitor база отвечает, а чего не видно - сказано */
        foreach (var sql in new[] { "CREATE USER plain PASSWORD 'p'", "CREATE DATABASE hidden", "REVOKE CONNECT ON DATABASE hidden FROM PUBLIC" }) await Exec(c, "psql", "-U", "postgres", "-c", sql);
        var less = await new DatabaseProber(new SystemResolver()).RunAsync(target, new DatabaseAccess(o with { User = "plain" }, "p"), TimeSpan.FromSeconds(12), Ct);
        Assert.True(less.Up);
        Assert.Contains("размер", less.Database!.Note);

        Assert.Null(ok.Database.Replicating);

        /* Проверка ничего не может изменить и не оставляет соединений */
        await using var conn = new NpgsqlConnection($"Host=127.0.0.1;Port={c.GetMappedPublicPort(5432)};Username=postgres;Password=admin");
        await conn.OpenAsync(Ct);
        await using var left = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = 'Rynda'", conn);
        for (var i = 0; i < 20 && (long)(await left.ExecuteScalarAsync(Ct))! > 0; i++) await Task.Delay(100, Ct);
        Assert.Equal(0L, await left.ExecuteScalarAsync(Ct));

        /* Реплика без связи с главной базой: всё полученное применено, но это не "отставания нет" */
        await conn.CloseAsync();
        await Exec(c, "sh", "-c", "psql -U postgres -c 'CREATE TABLE t AS SELECT 1' && touch \"$PGDATA/standby.signal\" && echo \"primary_conninfo = 'host=127.0.0.1 port=1'\" >> \"$PGDATA/postgresql.auto.conf\"");
        await c.StopAsync(Ct);
        await c.StartAsync(Ct);
        var replica = await new DatabaseProber(new SystemResolver()).RunAsync($"127.0.0.1:{c.GetMappedPublicPort(5432)}", new DatabaseAccess(o, Secret), TimeSpan.FromSeconds(12), Ct);
        Assert.True(replica.Up, replica.Problem);
        Assert.False(replica.Database!.Replicating);
        Assert.NotEqual(0, replica.Database.LagSeconds);
        Assert.Null(replica.Database.Note);
    }

    [Theory]
    [InlineData("mysql:8.4", "mysql", "MySQL 8")]
    [InlineData("mariadb:11.8", "mariadb", "MariaDB 11")]
    public async Task MySql(string image, string client, string version)
    {
        await using var c = await StartAsync(image, 3306, $"{client} -h 127.0.0.1 -uroot -padmin -e 'SELECT 1'", new() { ["MYSQL_ROOT_PASSWORD"] = "admin", ["MARIADB_ROOT_PASSWORD"] = "admin" });
        var target = $"127.0.0.1:{c.GetMappedPublicPort(3306)}";
        await Exec(c, client, "-h", "127.0.0.1", "-uroot", "-padmin", "-e", DatabaseKind.Of(DatabaseType.MySql).Command("rynda", Secret, null));
        var o = new DatabaseOptions(DatabaseType.MySql, "rynda");

        var ok = await Run(target, o, Secret);
        Assert.True(ok.Up, $"{ok.Problem} {ok.Hint}");
        Assert.InRange(ok.Database!.Connections!.Value, 1, 20);
        Assert.Equal(151, ok.Database.MaxConnections);
        Assert.True(ok.Database.SizeBytes > 100_000, ok.Database.Note);
        Assert.Null(ok.Database.Note);
        Assert.StartsWith(version, ok.Database.Version);
        Assert.False(ok.IsAdmin);

        Assert.True((await Run(target, o with { User = "root" }, "admin")).IsAdmin);
        Assert.Equal("имя или пароль не подошли", (await Run(target, o, "не тот")).Problem);

        await Exec(c, client, "-h", "127.0.0.1", "-uroot", "-padmin", "-e", "CREATE USER 'plain'@'%' IDENTIFIED BY 'p'");
        var less = await new DatabaseProber(new SystemResolver()).RunAsync(target, new DatabaseAccess(o with { User = "plain" }, "p"), TimeSpan.FromSeconds(12), Ct);
        Assert.True(less.Up);
        Assert.Contains("размер", less.Database!.Note);
        Assert.Null(ok.Database.Replicating);

        /* Реплика, которая не может достучаться до главной базы: отставание у неё пустое */
        Task Root(string sql) => Exec(c, client, "-h", "127.0.0.1", "-uroot", "-padmin", "-e", sql);
        var maria = client == "mariadb";
        if (maria)
        {
            /* На состояние реплики у MariaDB отдельное право. Новую, ещё ничего не получившую, выдают потоки, остановленную - её позиция */
            await Root("CHANGE MASTER TO MASTER_HOST='127.0.0.1', MASTER_PORT=1, MASTER_USER='r'; START SLAVE");
            Assert.Contains(DatabaseProber.ReplicaState, (await Run(target, o, Secret)).Database!.Note);
            await Root("STOP SLAVE; SET GLOBAL gtid_slave_pos = '0-1-1'");
            Assert.Contains(DatabaseProber.ReplicaState, (await Run(target, o, Secret)).Database!.Note);
            await Root("GRANT SLAVE MONITOR ON *.* TO 'rynda'@'%'");
        }
        else await Root("CHANGE REPLICATION SOURCE TO SOURCE_HOST='127.0.0.1', SOURCE_PORT=1, SOURCE_USER='r'; START REPLICA");
        var replica = await Run(target, o, Secret);
        Assert.True(replica.Up, replica.Problem);
        Assert.Equal((false, null, null), (replica.Database!.Replicating, replica.Database.LagSeconds, replica.Database.Note));
    }

    [Theory]
    [InlineData("redis:7-alpine", "redis-cli", "Redis 7")]
    [InlineData("valkey/valkey:8-alpine", "valkey-cli", "Valkey 8")]
    public async Task Redis(string image, string client, string version)
    {
        await using var c = await StartAsync(image, 6379, $"{client} ping");
        var target = $"127.0.0.1:{c.GetMappedPublicPort(6379)}";
        var password = DatabaseKind.NewPassword();
        /* Имя уже было занято: прежний пароль и права уходят */
        await Exec(c, client, "ACL", "SETUSER", "rynda", "on", ">прежний", "+@all", "~*");
        await Exec(c, [client, .. DatabaseKind.Of(DatabaseType.Redis).Command("rynda", password, null).Split(' ')]);
        var o = new DatabaseOptions(DatabaseType.Redis, "rynda");

        var ok = await Run(target, o, password);
        Assert.True(ok.Up, ok.Problem);
        Assert.Equal(1, ok.Database!.Connections);
        Assert.Equal(10000, ok.Database.MaxConnections);
        Assert.True(ok.Database.SizeBytes > 100_000);
        Assert.StartsWith(version, ok.Database.Version);
        Assert.Equal("имя или пароль не подошли", (await Run(target, o, "прежний")).Problem);
        Assert.Null(ok.Database.Replicating);

        await Exec(c, client, "ACL", "SETUSER", "small", "on", ">p", "+ping");
        var less = await Run(target, o with { User = "small" }, "p");
        Assert.True(less.Up);
        Assert.Contains("INFO", less.Database!.Note);

        await Exec(c, client, "CONFIG", "SET", "requirepass", "common");
        Assert.True((await Run(target, o with { User = null }, "common")).Up);
        Assert.Equal("Redis просит пароль", (await Run(target, o with { User = null }, null)).Problem);

        await Exec(c, client, "--no-auth-warning", "-a", "common", "REPLICAOF", "127.0.0.1", "1");
        Assert.False((await Run(target, o, password)).Database!.Replicating);
    }

    sealed class SlowResolver(TimeSpan delay, bool obeys) : IResolver
    {
        public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            await Task.Delay(delay, obeys ? ct : CancellationToken.None);
            return [IPAddress.Loopback];
        }
    }

    /* Prometheus ждёт ответа 12 секунд: и проверка, и поиск причины вместе должны уложиться в свой срок */
    [Fact]
    public async Task Whole_probe_fits_its_time()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();   // соединение принимает ядро, ответа не будет никогда
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        foreach (var type in Enum.GetValues<DatabaseType>())
        foreach (var (host, resolver) in new (string, IResolver)[] { ("127.0.0.1", new SystemResolver()), ("db.lan", new SlowResolver(TimeSpan.FromSeconds(30), true)), ("localhost", new SlowResolver(TimeSpan.FromMilliseconds(1200), true)) })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var r = await new DatabaseProber(resolver).RunAsync($"{host}:{port}", new DatabaseAccess(new DatabaseOptions(type, "rynda"), "p"), TimeSpan.FromSeconds(2), Ct);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.6), $"{type} {host}: {clock.Elapsed}");
            Assert.False(r.Up);
            Assert.NotNull(r.Problem);
        }
    }

    [Fact]
    public async Task Wrong_service_and_closed_port_are_told_apart()
    {
        using var site = new LocalSite(_ => LocalSite.Page(200, "не база"));
        foreach (var type in Enum.GetValues<DatabaseType>())
        {
            var other = await Prober.RunAsync($"127.0.0.1:{site.Port}", new DatabaseAccess(new DatabaseOptions(type, "rynda"), "p"), TimeSpan.FromSeconds(4), Ct);
            Assert.False(other.Up);
            Assert.False(string.IsNullOrEmpty(other.Problem));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var closed = await Run($"127.0.0.1:{port}", new DatabaseOptions(type, "rynda"), "p");
            Assert.Equal((ProbeFailure.Connect, $"порт {port} закрыт"), (closed.Failure, closed.Problem));
            Assert.Contains("127.0.0.1", closed.Hint);
        }
    }
}

public sealed class SecretBoxTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "rynda-key-" + Guid.NewGuid().ToString("N"));
    SecretBox Box(string name = "secret.key") => new(Options.Create(new SecretsOptions { KeyFile = Path.Combine(dir, name) }));
    public void Dispose() { if (Directory.Exists(dir)) Directory.Delete(dir, true); }

    [Fact]
    public void Password_opens_only_with_its_key_and_in_its_row()
    {
        var id = Guid.NewGuid();
        var sealed_ = Box().Seal(id, "пароль");
        Assert.DoesNotContain("пароль", System.Text.Encoding.UTF8.GetString(sealed_));
        Assert.NotEqual(sealed_, Box().Seal(id, "пароль"));
        Assert.Equal("пароль", Box().Open(id, sealed_));                                     // служба перезапустилась
        Assert.Throws<SecretsException>(() => Box().Open(Guid.NewGuid(), sealed_));
        Box("other.key").Seal(id, "x");
        Assert.Throws<SecretsException>(() => Box("other.key").Open(id, sealed_));
        Assert.Contains("Нет файла", Assert.Throws<SecretsException>(() => Box("gone.key").Open(id, sealed_)).Message);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "secret.key")));
        sealed_[^1] ^= 1;
        Assert.Throws<SecretsException>(() => Box().Open(id, sealed_));
    }
}

/* База через API: пароль уходит на сервер и обратно не возвращается */
public sealed class DatabaseApiTests
{
    const string Perm = "постоянный-пароль-2", Path_ = "/rynda/api/watches", Secret = "секрет-Rynda-1";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly DatabaseOptions Pg = new(DatabaseType.PostgreSql, "rynda");

    static async Task<(ApiFactory Api, HttpClient Http, string Target, string Dir)> Start()
    {
        var dir = Directory.CreateTempSubdirectory("rynda-db-").FullName;
        var api = await ApiFactory.StartAsync(new() { ["Secrets:KeyFile"] = Path.Combine(dir, "secret.key"), ["Config:Path"] = "/нет/такого" },
            s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new FakePrometheus()), empty: true);
        await api.SetPasswordAsync(Perm, temporary: false);
        var b = new NpgsqlConnectionStringBuilder(api.Connection);
        await using var conn = new NpgsqlConnection(api.Connection);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand($"DO $$ BEGIN CREATE USER rynda PASSWORD '{Secret}'; GRANT pg_monitor TO rynda; EXCEPTION WHEN duplicate_object OR unique_violation THEN NULL; END $$", conn);
        await cmd.ExecuteNonQueryAsync(Ct);
        return (api, (await api.LoginAsync(Perm)).Client, $"{b.Host}:{b.Port}", dir);
    }

    static async Task<T> Read<T>(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.OK)
    {
        var text = await r.Content.ReadAsStringAsync(Ct);
        Assert.True(r.StatusCode == status, $"{r.StatusCode}: {text}");
        Assert.DoesNotContain(Secret, text);
        return JsonSerializer.Deserialize<T>(text, Json)!;
    }

    [Fact]
    public async Task Database_is_checked_added_probed_and_its_password_never_comes_back()
    {
        var (api, http, target, _) = await Start();
        await using var lease = api;
        var check = await Read<CheckResult>(await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Database, target, Database: Pg, Password: Secret), Json, Ct));
        Assert.True(check.Ok);
        Assert.Contains(check.Steps, s => s.Text.Contains("соединений", StringComparison.Ordinal));
        Assert.False((await Read<CheckResult>(await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Database, target, Database: Pg, Password: "нет"), Json, Ct))).Ok);

        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(Guid.NewGuid(), WatchKind.Database, target, "Основная", Database: Pg, Password: Secret), Json, Ct), HttpStatusCode.Created);
        Assert.True(added.HasPassword);
        Assert.Equal(Pg, added.Database);

        var metrics = await api.Anonymous().GetStringAsync($"/rynda/api/prometheus/probe/{added.Id}", Ct);
        Assert.Contains("probe_success 1\n", metrics);
        Assert.Contains("rynda_database_connections_max 500\n", metrics);
        Assert.Contains("rynda_database_size_bytes ", metrics);
        Assert.Contains("rynda_database_connections_warn_ratio 0.8\n", metrics);
        var state = Assert.Single((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items).State!;
        Assert.True(state.Up);
        Assert.Equal(500, state.Database!.MaxConnections);

        /* В базе Rynda пароля нет, в выгрузке тоже */
        await using (var conn = new NpgsqlConnection(api.Connection))
        {
            await conn.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand("SELECT w::text FROM watches w", conn);
            var row = (string)(await cmd.ExecuteScalarAsync(Ct))!;
            Assert.DoesNotContain(Secret, row);
            Assert.DoesNotContain(Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(Secret)), row);
        }
        var yaml = await http.GetStringAsync(Path_ + "/export", Ct);
        Assert.DoesNotContain(Secret, yaml);
        Assert.Equal(added.Database, Assert.Single(RyndaFile.Parse(yaml).Watches).Database);

        /* Название и порог - без пароля; новый адрес или имя - только с ним */
        var edited = await Read<WatchEntry>(await http.PatchAsJsonAsync($"{Path_}/{added.Id}", new EditWatch(1, "Главная", Database: Pg with { WarnPercent = 0 }), Json, Ct));
        Assert.True(edited.HasPassword);
        Assert.DoesNotContain("warn_ratio", await api.Anonymous().GetStringAsync($"/rynda/api/prometheus/probe/{added.Id}", Ct));
        foreach (var bad in new[] { new EditWatch(2, Target: "127.0.0.1:1"), new EditWatch(2, Database: Pg with { User = "other" }) })
            Assert.Equal("password_needed", (await Read<JsonElement>(await http.PatchAsJsonAsync($"{Path_}/{added.Id}", bad, Json, Ct), HttpStatusCode.BadRequest)).GetProperty("code").GetString());
        Assert.True((await Read<CheckResult>(await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Database, target, Database: Pg, WatchId: added.Id), Json, Ct))).Ok);
        await Read<JsonElement>(await http.PostAsJsonAsync(Path_ + "/check", new CheckRequest(WatchKind.Database, "127.0.0.1:1", Database: Pg, WatchId: added.Id), Json, Ct), HttpStatusCode.BadRequest);

        Assert.Equal("127.0.0.1", (await Read<SourceResponse>(await http.GetAsync(Path_ + "/source?target=127.0.0.1", Ct))).Address);
        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"{Path_}/{added.Id}?version=2", Ct)).StatusCode);
    }

    [Fact]
    public async Task Password_file_is_read_from_disk_on_every_probe()
    {
        var (api, http, target, dir) = await Start();
        await using var lease = api;
        var (file, password) = (Path.Combine(dir, "rynda.yml"), Path.Combine(dir, "pg"));
        await File.WriteAllTextAsync(password, "старый\n", Ct);
        await File.WriteAllTextAsync(file, $"databases:\n  - name: Склад\n    type: postgres\n    address: {target}\n    user: rynda\n    password_file: {password}\n    warn_connections: 50\n", Ct);
        var sync = new RyndaFileSync(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<WatchList>(),
            Options.Create(new ConfigFileOptions { Path = file }), Microsoft.Extensions.Logging.Abstractions.NullLogger<RyndaFileSync>.Instance);
        await sync.SyncAsync(Ct);
        var entry = Assert.Single((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items);
        Assert.Equal((true, 50), (entry.Managed, entry.Database!.WarnPercent));
        async Task<string> Probe() { await Task.Delay(5100, Ct); return await api.Anonymous().GetStringAsync($"/rynda/api/prometheus/probe/{entry.Id}", Ct); }
        Assert.Contains("probe_success 0\n", await Probe());
        await File.WriteAllTextAsync(password, Secret + "\n", Ct);
        Assert.Contains("probe_success 1\n", await Probe());
        File.Delete(password);
        Assert.Contains("probe_success 0\n", await Probe());
        Assert.DoesNotContain(dir, JsonSerializer.Serialize((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items));   // путь к паролю наружу не уходит
    }

    /* Запись вернулась из файла в приложение: пароль, который лежал в password_file, остаётся с ней */
    [Fact]
    public async Task Password_from_the_file_stays_with_the_record()
    {
        var (api, http, target, dir) = await Start();
        await using var lease = api;
        var added = await Read<WatchEntry>(await http.PostAsJsonAsync(Path_, new NewWatch(Guid.NewGuid(), WatchKind.Database, target, "Основная", Database: Pg, Password: "устаревший"), Json, Ct), HttpStatusCode.Created);
        var (file, password) = (Path.Combine(dir, "rynda.yml"), Path.Combine(dir, "pg"));
        await File.WriteAllTextAsync(password, Secret + "\n", Ct);
        await File.WriteAllTextAsync(file, $"databases:\n  - name: Основная\n    type: postgres\n    address: {target}\n    user: rynda\n    password_file: {password}\n", Ct);
        var sync = new RyndaFileSync(api.Services.GetRequiredService<IServiceScopeFactory>(), api.Services.GetRequiredService<WatchList>(),
            Options.Create(new ConfigFileOptions { Path = file }), Microsoft.Extensions.Logging.Abstractions.NullLogger<RyndaFileSync>.Instance);
        await sync.SyncAsync(Ct);
        Assert.True(Assert.Single((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items).Managed);
        await File.WriteAllTextAsync(file, "# пусто\n", Ct);
        await sync.SyncAsync(Ct);
        File.Delete(password);
        var back = Assert.Single((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items);
        Assert.Equal((added.Id, false, true), (back.Id, back.Managed, back.HasPassword));
        Assert.Contains("probe_success 1\n", await api.Anonymous().GetStringAsync($"/rynda/api/prometheus/probe/{back.Id}", Ct));

        /* В файле пароль пустой - значит, вход без пароля, и прежний не возвращается */
        await File.WriteAllTextAsync(password, "\n", Ct);
        await File.WriteAllTextAsync(file, $"databases:\n  - name: Основная\n    type: postgres\n    address: {target}\n    user: rynda\n    password_file: {password}\n", Ct);
        await sync.SyncAsync(Ct);
        await File.WriteAllTextAsync(file, "# пусто\n", Ct);
        await sync.SyncAsync(Ct);
        Assert.Equal((false, false), Assert.Single((await Read<WatchesResponse>(await http.GetAsync(Path_, Ct))).Items) is var last ? (last.Managed, last.HasPassword) : default);
    }

    [Theory]
    [InlineData("password: x", "password_file")]
    [InlineData("password_file: pg", "полный путь")]
    [InlineData("tls: yes", "tls")]
    [InlineData("warn_connections: 200", "1-100")]
    public void File_mistakes_are_explained(string line, string expected) =>
        Assert.Contains(expected, Assert.Throws<RyndaFileException>(() => RyndaFile.Parse($"databases:\n  - type: mysql\n    address: db.lan\n    user: rynda\n    {line}\n")).Message);

    [Fact]
    public void Alert_text_has_the_given_name()
    {
        Rynda.Api.Data.Watch[] watches = [new() { Kind = WatchKind.Database, Target = "10.0.0.7:3306", Title = "Магазин" }];
        var notes = new Dictionary<string, string> { ["summary"] = "База 10.0.0.7:3306: занято 91 %" };
        string? Text(string job, string instance) => WatchNames.Named(notes, new Dictionary<string, string> { ["job"] = job, ["instance"] = instance }, watches)!["summary"];
        Assert.Equal("База Магазин: занято 91 %", Text("rynda_database", "10.0.0.7:3306"));
        Assert.Equal(notes["summary"], Text("mysql", "10.0.0.7:3306"));   // чужая цель с тем же адресом
    }

    [Fact]
    public void Commands_survive_quotes()
    {
        var pg = DatabaseKind.Of(DatabaseType.PostgreSql).Command("My\"User", "a'b\\c", null);
        Assert.Contains("CREATE USER \"My\"\"User\" WITH PASSWORD 'a''b\\c'", pg);
        Assert.Contains("'a''b\\\\c'", DatabaseKind.Of(DatabaseType.MySql).Command("u", "a'b\\c", "10.0.0.1"));
        Assert.Equal("2,4\u00a0ГБ", DatabaseKind.Size(2_576_980_378));
        Assert.Equal(24, DatabaseKind.NewPassword().Length);
    }
}
