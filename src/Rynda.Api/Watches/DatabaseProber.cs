using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using MySqlConnector;
using Npgsql;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* Куда и с чем подключаться. Пароль - только здесь, в памяти на время проверки */
public sealed record DatabaseAccess(DatabaseOptions Options, string? Password);

/* Проверка базы: подключиться, спросить простейшее (это и есть время ответа), затем соединения, размер и отставание реплики.
   Показатели, на которые не хватило прав, остаются пустыми - база при этом отвечает. Ничего не записывает */
public sealed class DatabaseProber(IResolver resolver)
{
    /* Размер считается по файлам базы и меняется медленно: раз в десять минут, а не каждую минуту */
    static readonly TimeSpan SizeEvery = TimeSpan.FromMinutes(10);
    readonly ConcurrentDictionary<string, (DateTimeOffset At, long Bytes)> sizes = new();

    public async Task<ProbeResult> RunAsync(string target, DatabaseAccess access, TimeSpan timeout, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        /* Срок один на всё: четверть оставлена на выяснение, почему не вышло. Не уложимся - Prometheus бросит ждать раньше, чем
           узнает, что база лежит */
        var own = timeout * 0.75;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(own);
        var (host, port) = WatchTargets.Split(target);
        try
        {
            var probe = access.Options.Type switch
            {
                DatabaseType.PostgreSql => PostgresAsync(host, port, access, limit.Token),
                DatabaseType.MySql => MySqlAsync(host, port, access, limit.Token),
                _ => RedisAsync(host, port, access, limit.Token),
            };
            /* Драйвер может и не заметить отмену (например, пока молчит DNS): дольше срока его не ждём */
            return await probe.WaitAsync(limit.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            using var rest = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rest.CancelAfter(timeout - clock.Elapsed is var left && left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1));
            var failed = await ExplainAsync(e, target, access.Options, own, rest.Token);
            return failed with { Seconds = clock.Elapsed.TotalSeconds };
        }
    }

    sealed class RefusedException(ProbeFailure failure, Func<string> problem, string? hint = null) : Exception(problem())
    {
        public Func<string> Say => problem;
        public ProbeFailure Failure => failure;
        public string? Hint => hint;
    }

    static ProbeResult Up(double seconds, DatabaseState state, bool admin, Func<string>? note = null) => new(true, seconds) { Database = state, IsAdmin = admin, Note = note };

    /* Показатель, без которого можно обойтись: не дали прав или такой версии запроса нет - пусто, а не сбой */
    static async Task<T?> Optional<T>(Func<Task<T?>> read, List<Func<string>> missing, Func<string> what) where T : struct
    {
        try { return await read(); }
        catch (Exception e) when (e is DbException { IsTransient: false } or InvalidCastException or FormatException or OverflowException)
        {
            missing.Add(what);
            return null;
        }
    }

    async Task<long?> SizeAsync(string key, Func<Task<long?>> read)
    {
        if (sizes.TryGetValue(key, out var known) && DateTimeOffset.UtcNow - known.At < SizeEvery) return known.Bytes;
        var size = await read();
        if (sizes.Count > 1000) sizes.Clear();
        if (size is { } bytes) sizes[key] = (DateTimeOffset.UtcNow, bytes);
        return size;
    }

    static Func<string>? Missing(List<Func<string>> missing) => missing.Count == 0 ? null : () => Tr("Не хватает прав, не видно: ") + string.Join(", ", missing.Select(m => m()));

    // ---------- PostgreSQL ----------

    async Task<ProbeResult> PostgresAsync(string host, int port, DatabaseAccess a, CancellationToken ct)
    {
        var o = a.Options;
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = host, Port = port, Username = o.User, Password = a.Password, Database = o.Name ?? "postgres", Pooling = false, Timeout = 10, CommandTimeout = 10,
            SslMode = o.Tls switch { DatabaseTls.Verify => SslMode.VerifyFull, DatabaseTls.Require => SslMode.Require, _ => SslMode.Prefer },
            ApplicationName = "Rynda", IncludeErrorDetail = false, GssEncryptionMode = GssEncryptionMode.Disable,
        };
        await using var conn = new NpgsqlConnection(settings.ConnectionString);
        await conn.OpenAsync(ct);
        async Task<T?> Read<T>(string sql) where T : struct
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            return await cmd.ExecuteScalarAsync(ct) is { } v and not DBNull ? (T)Convert.ChangeType(v, typeof(T), CultureInfo.InvariantCulture) : null;
        }
        var clock = Stopwatch.StartNew();
        await Read<int>("SELECT 1");
        var seconds = clock.Elapsed.TotalSeconds;
        /* Только чтение - и на стороне сервера: даже ошибка в запросах ниже ничего не изменит */
        await using (var readOnly = new NpgsqlCommand("SET default_transaction_read_only = on", conn)) await readOnly.ExecuteNonQueryAsync(ct);
        var missing = new List<Func<string>>();
        var connections = await Optional(() => Read<int>("SELECT count(*)::int FROM pg_stat_activity WHERE backend_type = 'client backend'"), missing, () => Tr("соединения"));
        var max = await Optional(() => Read<int>("SELECT current_setting('max_connections')::int"), missing, () => Tr("предел соединений"));
        var size = await Optional(() => SizeAsync($"pg|{host}:{port}", () => Read<long>("SELECT sum(pg_database_size(oid))::bigint FROM pg_database WHERE datallowconn")), missing, () => Tr("размер"));
        /* "Всё полученное применено" - это ноль, только пока связь с главной базой есть: без неё копия молча стареет */
        var lag = await Optional(() => Read<double>("""
            SELECT CASE WHEN NOT pg_is_in_recovery() THEN NULL
                WHEN pg_last_wal_receive_lsn() = pg_last_wal_replay_lsn() AND EXISTS (SELECT 1 FROM pg_stat_wal_receiver) THEN 0
                ELSE extract(epoch FROM now() - pg_last_xact_replay_timestamp()) END::float8
            """), missing, () => Tr("отставание реплики"));
        /* Адрес главной базы не задан - копия живёт на архиве журналов, и приёмника у неё нет по замыслу */
        var replicating = await Optional(() => Read<bool>("""
            SELECT CASE WHEN NOT pg_is_in_recovery() THEN NULL WHEN EXISTS (SELECT 1 FROM pg_stat_wal_receiver) THEN true
                WHEN coalesce(current_setting('primary_conninfo', true), '') = '' THEN NULL ELSE false END
            """), missing, () => Tr("состояние реплики"));
        var admin = await Optional(() => Read<bool>("SELECT rolsuper FROM pg_roles WHERE rolname = current_user"), [], () => "") ?? false;
        return Up(seconds, new DatabaseState(connections, max, size, lag, "PostgreSQL " + conn.PostgreSqlVersion.ToString(2), Replicating: replicating), admin, Missing(missing));
    }

    // ---------- MySQL и MariaDB ----------

    async Task<ProbeResult> MySqlAsync(string host, int port, DatabaseAccess a, CancellationToken ct)
    {
        var o = a.Options;
        var settings = new MySqlConnectionStringBuilder
        {
            Server = host, Port = (uint)port, UserID = o.User, Password = a.Password, Database = o.Name ?? "", Pooling = false, ConnectionTimeout = 10, DefaultCommandTimeout = 10,
            SslMode = o.Tls switch { DatabaseTls.Verify => MySqlSslMode.VerifyFull, DatabaseTls.Require => MySqlSslMode.Required, _ => MySqlSslMode.Preferred },
            AllowLoadLocalInfile = false, AllowUserVariables = false, ApplicationName = "Rynda",
        };
        await using var conn = new MySqlConnection(settings.ConnectionString);
        await conn.OpenAsync(ct);
        async Task<T?> Read<T>(string sql, int column = 0) where T : struct
        {
            await using var cmd = new MySqlCommand(sql, conn);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) && !await r.IsDBNullAsync(column, ct) ? (T)Convert.ChangeType(r.GetValue(column), typeof(T), CultureInfo.InvariantCulture) : null;
        }
        var clock = Stopwatch.StartNew();
        await Read<int>("SELECT 1");
        var seconds = clock.Elapsed.TotalSeconds;
        var maria = conn.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
        var old = maria || conn.ServerVersion.StartsWith("5.", StringComparison.Ordinal);
        var missing = new List<Func<string>>();
        var connections = await Optional(() => Read<int>("SHOW GLOBAL STATUS LIKE 'Threads_connected'", 1), missing, () => Tr("соединения"));
        var max = await Optional(() => Read<int>("SELECT @@max_connections"), missing, () => Tr("предел соединений"));
        /* По файлам таблиц, а не по information_schema.tables: там видны только таблицы, на которые есть права */
        var size = await Optional(() => SizeAsync($"my|{host}:{port}", () => Read<long>(old
            ? "SELECT CAST(SUM(FILE_SIZE) AS SIGNED) FROM information_schema.INNODB_SYS_TABLESPACES"
            : "SELECT CAST(SUM(FILE_SIZE) AS SIGNED) FROM information_schema.INNODB_TABLESPACES")), missing, () => Tr("размер"));
        var (lag, replicating) = await ReplicaAsync(conn, maria, missing, ct);
        var admin = await AdminAsync(conn, ct);
        var version = conn.ServerVersion;
        return Up(seconds, new DatabaseState(connections, max, size, lag,
            maria ? "MariaDB " + (version.Split('-').FirstOrDefault(p => p.StartsWith("1", StringComparison.Ordinal) && p != "5.5.5") ?? version) : "MySQL " + version.Split('-')[0], Replicating: replicating), admin, Missing(missing));
    }

    internal static string ReplicaState => Tr("состояние реплики");

    /* Обычный сервер отвечает пустотой - реплики нет. Главных у реплики бывает несколько: строка на каждый, берётся худшая.
       У остановленной отставание пустое, а у потерявшей связь MySQL пишет 0: поэтому "идёт ли" - отдельно, и без неё числа нет */
    static async Task<(double? Lag, bool? Running)> ReplicaAsync(MySqlConnection conn, bool maria, List<Func<string>> missing, CancellationToken ct)
    {
        foreach (var sql in maria ? ["SHOW ALL SLAVES STATUS"] : new[] { "SHOW REPLICA STATUS", "SHOW SLAVE STATUS" })
            try
            {
                await using var cmd = new MySqlCommand(sql, conn);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                (double? lag, bool? running) = (null, null);
                while (await r.ReadAsync(ct))
                {
                    object? Value(params string[] names) => Enumerable.Range(0, r.FieldCount).Where(i => names.Contains(r.GetName(i)) && !r.IsDBNull(i)).Select(r.GetValue).FirstOrDefault();
                    running = running is not false && Value("Replica_IO_Running", "Slave_IO_Running") is "Yes" && Value("Replica_SQL_Running", "Slave_SQL_Running") is "Yes";
                    if (Value("Seconds_Behind_Source", "Seconds_Behind_Master") is { } behind) lag = Math.Max(lag ?? 0, Convert.ToDouble(behind, CultureInfo.InvariantCulture));
                }
                return (running == false ? null : lag, running);
            }
            /* До 8.0.22 команда называлась иначе */
            catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.ParseError) { }
            catch (MySqlException e) when (!e.IsTransient)
            {
                if (await WasReplicaAsync(conn, maria, ct)) missing.Add(() => ReplicaState);
                break;
            }
        return (null, null);
    }

    /* Прав не хватило: говорим об этом, только если сервер и правда реплика. MariaDB помнит, докуда дошла, а у новой реплики,
       которая ещё ничего не получила, видны её потоки */
    static async Task<bool> WasReplicaAsync(MySqlConnection conn, bool maria, CancellationToken ct)
    {
        if (!maria) return true;
        try
        {
            await using var cmd = new MySqlCommand("SELECT @@gtid_slave_pos <> '' OR EXISTS (SELECT 1 FROM information_schema.PROCESSLIST WHERE COMMAND IN ('Slave_IO', 'Slave_SQL'))", conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0;
        }
        catch (MySqlException e) when (!e.IsTransient) { return false; }
    }

    static async Task<bool> AdminAsync(MySqlConnection conn, CancellationToken ct)
    {
        try
        {
            await using var cmd = new MySqlCommand("SHOW GRANTS", conn);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (r.GetString(0) is var g && g.Contains(" ON *.* ", StringComparison.Ordinal)
                    && (g.StartsWith("GRANT ALL PRIVILEGES", StringComparison.Ordinal) || g.Contains("SUPER", StringComparison.Ordinal) || g.Contains("INSERT", StringComparison.Ordinal))) return true;
        }
        catch (DbException) { }
        return false;
    }

    // ---------- Redis и Valkey ----------

    async Task<ProbeResult> RedisAsync(string host, int port, DatabaseAccess a, CancellationToken ct)
    {
        using var socket = await Prober.ConnectAsync(resolver, host, port, ct);
        await using var network = new NetworkStream(socket);
        await using Stream stream = a.Options.Tls == DatabaseTls.Auto ? network : await SecureAsync(network, host, a.Options.Tls, ct);
        var redis = new RedisWire(stream);
        if (a.Password is { Length: > 0 } password)
            await redis.AskAsync(ct, a.Options.User is { } user ? ["AUTH", user, password] : ["AUTH", password]);
        var clock = Stopwatch.StartNew();
        var pong = await redis.AskAsync(ct, "PING");
        if (pong != "PONG") throw new RefusedException(ProbeFailure.NotNode, () => Tr("на этом порту отвечает не Redis"), Tr("Проверьте адрес и порт."));
        var seconds = clock.Elapsed.TotalSeconds;
        Dictionary<string, string> info;
        try
        {
            info = (await redis.AskAsync(ct, "INFO") ?? "").Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.Ordinal);
        }
        catch (RedisWire.RedisException e) when (e.Code == "NOPERM")
        {
            return Up(seconds, new DatabaseState(null, null, null, null, null), false, () => Tr("Не хватает прав на команду INFO, не видно: соединения, размер"));
        }
        long? Number(string name) => info.TryGetValue(name, out var v) && long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
        /* У реплики отставание - сколько секунд нет вестей от главного; связь с ним оборвана - это видно тем же числом */
        double? lag = info.GetValueOrDefault("role") == "slave"
            ? info.GetValueOrDefault("master_link_status") == "up" ? Math.Max(0, Number("master_last_io_seconds_ago") ?? 0) : Number("master_link_down_since_seconds") : null;
        bool? replicating = info.GetValueOrDefault("role") == "slave" ? info.GetValueOrDefault("master_link_status") == "up" : null;
        var version = info.GetValueOrDefault("valkey_version") is { } valkey ? "Valkey " + valkey : info.GetValueOrDefault("redis_version") is { } v ? "Redis " + v : null;
        return Up(seconds, new DatabaseState((int?)Number("connected_clients"), (int?)Number("maxclients"), Number("used_memory"), lag, version, Replicating: replicating), false);
    }

    static async Task<Stream> SecureAsync(Stream network, string host, DatabaseTls tls, CancellationToken ct)
    {
        var ssl = new SslStream(network);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            RemoteCertificateValidationCallback = (_, _, _, errors) => tls != DatabaseTls.Verify || errors == SslPolicyErrors.None,
        }, ct);
        return ssl;
    }

    // ---------- почему не вышло ----------

    async Task<ProbeResult> ExplainAsync(Exception e, string target, DatabaseOptions o, TimeSpan timeout, CancellationToken ct)
    {
        var kind = DatabaseKind.Of(o.Type);
        var port = WatchTargets.Split(target).Port;
        ProbeResult Fail(ProbeFailure failure, Func<string> problem, string? hint) => new(false, 0) { Failure = failure, Say = problem, Hint = hint };
        var password = Tr("Сервер ответил, но не пустил. Выполните команду создания пользователя ещё раз: в ней тот же пароль, что в форме.");
        var from = await Prober.SourceAsync(resolver, target, ct);
        var me = from is null ? Tr("сервера с Rynda") : from;

        for (var x = e; x is not null; x = x.InnerException)
            switch (x)
            {
                case RefusedException r: return Fail(r.Failure, r.Say, r.Hint);
                case Prober.StageException s:
                    return s.Failure == ProbeFailure.Dns ? Fail(s.Failure, s.Say, s.Hint) : Fail(ProbeFailure.Connect, s.Say, ClosedHint(kind, port, me));
                case SecretsException s: return Fail(ProbeFailure.Login, () => Tr("пароль не прочитался"), s.Message);
                case PostgresException pg:
                    return pg.SqlState switch
                    {
                        "28P01" => Fail(ProbeFailure.Login, () => Tr("имя или пароль не подошли"), password),
                        "28000" when pg.MessageText.Contains("pg_hba", StringComparison.Ordinal) => Fail(ProbeFailure.Login, () => Tr("PostgreSQL не пускает Rynda с этого адреса"),
                            Tr($"Добавьте в pg_hba.conf строку и перечитайте настройки (SELECT pg_reload_conf()): host all {o.User} {(from is null ? Tr("АДРЕС") : from)}/{(from?.Contains(':') == true ? 128 : 32)} scram-sha-256")),
                        "28000" => Fail(ProbeFailure.Login, () => Tr("такого пользователя нет"), password),
                        "3D000" => Fail(ProbeFailure.Login, () => Tr($"базы \"{o.Name ?? "postgres"}\" на сервере нет"), Tr("Укажите в поле \"Имя базы\" любую, к которой есть доступ.")),
                        "42501" => Fail(ProbeFailure.Login, () => Tr("нет права подключаться к этой базе"), Tr("Укажите в поле \"Имя базы\" ту, к которой у пользователя есть доступ.")),
                        "53300" => Fail(ProbeFailure.Busy, () => Tr("заняты все соединения"), Tr("База работает, но новых подключений не принимает. Закройте лишние или увеличьте max_connections.")),
                        "57P03" => Fail(ProbeFailure.Busy, () => Tr("база запускается или восстанавливается"), null),
                        _ => Fail(ProbeFailure.Login, () => Tr("база ответила ошибкой ") + pg.SqlState, pg.MessageText.Length < 200 ? pg.MessageText : null),
                    };
                case MySqlException my when my.ErrorCode != MySqlErrorCode.UnableToConnectToHost:
                    return my.ErrorCode switch
                    {
                        MySqlErrorCode.AccessDenied => Fail(ProbeFailure.Login, () => Tr("имя или пароль не подошли"), password + Tr($" Пользователь должен быть создан для адреса {me}.")),
                        MySqlErrorCode.HostNotPrivileged => Fail(ProbeFailure.Login, () => Tr("MySQL не пускает Rynda с этого адреса"), Tr($"Создайте пользователя для адреса {me}: команда выше уже с ним.")),
                        MySqlErrorCode.DatabaseAccessDenied or MySqlErrorCode.UnknownDatabase => Fail(ProbeFailure.Login, () => Tr("нет доступа к указанной базе"), Tr("Оставьте поле \"Имя базы\" пустым: для наблюдения она не нужна.")),
                        MySqlErrorCode.ConnectionCountError => Fail(ProbeFailure.Busy, () => Tr("заняты все соединения"), Tr("База работает, но новых подключений не принимает. Закройте лишние или увеличьте max_connections.")),
                        _ when my.InnerException is AuthenticationException || my.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) => Tls(),
                        _ => Fail(ProbeFailure.Login, () => Tr("база ответила ошибкой ") + (int)my.ErrorCode, null),
                    };
                case RedisWire.RedisException r:
                    return r.Code switch
                    {
                        "NOAUTH" => Fail(ProbeFailure.Login, () => Tr("Redis просит пароль"), Tr("Введите имя и пароль из команды создания пользователя.")),
                        "WRONGPASS" => Fail(ProbeFailure.Login, () => Tr("имя или пароль не подошли"), password),
                        "NOPERM" => Fail(ProbeFailure.Login, () => Tr("у пользователя нет права на PING"), Tr("Выполните: ACL SETUSER ") + (o.User ?? "rynda") + " +ping +info"),
                        "DENIED" => Fail(ProbeFailure.Login, () => Tr("Redis работает в защищённом режиме"), Tr("Без пароля он принимает подключения только со своего сервера. Создайте пользователя командой выше.")),
                        "ERR" when r.Message.Contains("AUTH", StringComparison.OrdinalIgnoreCase) => Fail(ProbeFailure.Login, () => Tr("Redis не принял имя и пароль"),
                            Tr("Если пользователей на нём нет, оставьте имя пустым и введите общий пароль (requirepass), а если нет и его - оставьте пустыми оба поля.")),
                        "LOADING" => Fail(ProbeFailure.Busy, () => Tr("база загружает данные с диска"), null),
                        _ => Fail(ProbeFailure.Login, () => Tr("база ответила ошибкой ") + r.Code, null),
                    };
                case AuthenticationException: return Tls();
            }
        if (e is DbException && e.Message.Contains("SSL", StringComparison.Ordinal)) return Tls();
        /* Драйвер не сказал, где именно сломалось: пробуем просто открыть порт */
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            using var socket = await Prober.ConnectAsync(resolver, WatchTargets.Split(target).Host, port, limit.Token);
        }
        catch (Prober.StageException s) { return s.Failure == ProbeFailure.Dns ? Fail(s.Failure, s.Say, s.Hint) : Fail(ProbeFailure.Connect, s.Say, ClosedHint(kind, port, me)); }
        catch (OperationCanceledException) { return Fail(ProbeFailure.Connect, () => Tr($"нет ответа за {timeout.TotalSeconds:0} с"), ClosedHint(kind, port, me)); }
        return e is OperationCanceledException or TimeoutException || e.InnerException is TimeoutException
            ? Fail(ProbeFailure.Busy, () => Tr($"база не ответила за {timeout.TotalSeconds:0} с"), Tr($"Порт открыт, но ответа не дождались: база перегружена, или на этом порту не {kind.Short}."))
            : Fail(ProbeFailure.Http, () => Tr($"на порту {port} отвечает не {kind.Short}"), Tr("Проверьте вид базы, адрес и порт."));

        ProbeResult Tls() => Fail(ProbeFailure.Tls, () => Tr("не удалось установить шифрование"), o.Tls == DatabaseTls.Verify
            ? Tr("Сертификат сервера не прошёл проверку. Если он самоподписанный, выберите шифрование без проверки сертификата.") : Tr("Сервер базы не поддерживает шифрование. Выберите \"Если можно\"."));
    }

    static string ClosedHint(DatabaseKind kind, int port, string from) =>
        Tr($"База часто принимает подключения только со своего сервера. Проверьте {kind.Type switch { DatabaseType.PostgreSql => Tr("listen_addresses в postgresql.conf"), DatabaseType.MySql => Tr("bind-address в настройках MySQL"), _ => Tr("bind в redis.conf") }} и файрвол: Rynda подключается с адреса {from} на порт {port}.");
}

/* Ровно столько протокола Redis, сколько нужно для трёх команд: отправить массив строк, прочитать одну строку, число или ошибку */
sealed class RedisWire(Stream stream)
{
    const int MaxReply = 1024 * 1024;
    readonly byte[] one = new byte[1];

    public sealed class RedisException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    public async Task<string?> AskAsync(CancellationToken ct, params string[] command)
    {
        var b = new StringBuilder().Append('*').Append(command.Length).Append("\r\n");
        foreach (var part in command) b.Append('$').Append(Encoding.UTF8.GetByteCount(part)).Append("\r\n").Append(part).Append("\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(b.ToString()), ct);
        await stream.FlushAsync(ct);
        var line = await LineAsync(ct);
        switch (line.Length == 0 ? ' ' : line[0])
        {
            case '+' or ':': return line[1..];
            case '-':
                var code = line[1..].Split(' ')[0];
                throw new RedisException(code == "-DENIED" ? "DENIED" : code, line[1..]);
            case '$':
                if (!int.TryParse(line.AsSpan(1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var size) || size > MaxReply) break;
                if (size < 0) return null;
                var data = new byte[size + 2];
                await stream.ReadExactlyAsync(data, ct);
                return Encoding.UTF8.GetString(data, 0, size);
        }
        throw new IOException(Tr("Ответ не похож на Redis"));
    }

    async Task<string> LineAsync(CancellationToken ct)
    {
        var b = new StringBuilder();
        while (b.Length < 4096)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new IOException(Tr("Соединение закрыто"));
            if (one[0] == '\n') return b.ToString().TrimEnd('\r');
            b.Append((char)one[0]);
        }
        throw new IOException(Tr("Ответ не похож на Redis"));
    }
}
