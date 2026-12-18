using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Rynda.Core;

[JsonConverter(typeof(JsonStringEnumConverter<DatabaseType>))]
public enum DatabaseType
{
    [JsonStringEnumMemberName("postgresql")] PostgreSql,
    [JsonStringEnumMemberName("mysql")] MySql,      // и MariaDB: протокол один
    [JsonStringEnumMemberName("redis")] Redis,      // и Valkey
}

/* Шифрование соединения: если сервер умеет; только с ним; только с ним и с проверкой сертификата */
[JsonConverter(typeof(JsonStringEnumConverter<DatabaseTls>))]
public enum DatabaseTls
{
    [JsonStringEnumMemberName("auto")] Auto,
    [JsonStringEnumMemberName("require")] Require,
    [JsonStringEnumMemberName("verify")] Verify,
}

/* Как подключаться. Name - база, к которой подключиться (у облачных PostgreSQL нет базы postgres). WarnPercent - с какой доли
   занятых соединений предупреждать, 0 - не предупреждать */
public sealed record DatabaseOptions(DatabaseType Type, string? User = null, string? Name = null, DatabaseTls Tls = DatabaseTls.Auto,
    int WarnPercent = DatabaseOptions.DefaultWarn)
{
    public const int DefaultWarn = 80;
}

/* Что показала последняя проверка. null - узнать не удалось (не хватило прав) или у этой базы такого нет. Replicating - получает ли
   реплика изменения от главной базы; у обычной базы пусто */
public sealed record DatabaseState(int? Connections, int? MaxConnections, long? SizeBytes, double? LagSeconds, string? Version, string? Note = null, bool? Replicating = null);

/* Всё, чем виды баз отличаются для человека: название, порт, команда для пользователя только на чтение. Одно и то же в
   приложении, в командной строке и в подсказках сервера */
public sealed record DatabaseKind(DatabaseType Type, string Title, string Short, int Port, string Where)
{
    public static IReadOnlyList<DatabaseKind> All =>
    [
        new(DatabaseType.PostgreSql, "PostgreSQL", "PostgreSQL", 5432, Tr("Выполните в psql от имени администратора базы")),
        new(DatabaseType.MySql, "MySQL / MariaDB", "MySQL", 3306, Tr("Выполните в клиенте mysql от имени root")),
        new(DatabaseType.Redis, "Redis / Valkey", "Redis", 6379, Tr("Выполните в redis-cli")),
    ];

    public static DatabaseKind Of(DatabaseType type) => All.First(k => k.Type == type);

    public static bool TryParse(string? text, out DatabaseType type)
    {
        (type, var known) = text?.Trim().ToLowerInvariant() switch
        {
            "postgresql" or "postgres" or "pg" => (DatabaseType.PostgreSql, true),
            "mysql" or "mariadb" => (DatabaseType.MySql, true),
            "redis" or "valkey" => (DatabaseType.Redis, true),
            _ => (default, false),
        };
        return known;
    }

    public string Code => Type switch { DatabaseType.PostgreSql => "postgresql", DatabaseType.MySql => "mysql", _ => "redis" };

    /* Команда, которая создаёт пользователя. from - адрес, с которого приходит Rynda: MySQL различает пользователей и по нему */
    public string Command(string user, string password, string? from) => Type switch
    {
        DatabaseType.PostgreSql => $"CREATE USER {Pg(user)} WITH PASSWORD '{password.Replace("'", "''", StringComparison.Ordinal)}';\nGRANT pg_monitor TO {Pg(user)};",
        DatabaseType.MySql => $"CREATE USER '{Sql(user)}'@'{Sql(from ?? "%")}' IDENTIFIED BY '{Sql(password)}';\n"
            + $"GRANT PROCESS, REPLICATION CLIENT ON *.* TO '{Sql(user)}'@'{Sql(from ?? "%")}';",
        /* reset - прежние пароли и права этого имени, если оно уже было */
        _ => $"ACL SETUSER {user} reset on >{password} +ping +info",
    };

    /* Что сказать под командой */
    public string Note => Type switch
    {
        DatabaseType.PostgreSql => Tr("Он видит состояние базы, но не может менять данные."),
        DatabaseType.MySql => Tr("Он видит состояние базы, но не может читать и менять данные."),
        _ => Tr("Он может только спросить, жив ли сервер и сколько на нём данных. Чтобы пользователь пережил перезапуск, выполните ещё CONFIG REWRITE."),
    };

    static string Sql(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal);
    static string Pg(string user) => user.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') && !char.IsAsciiDigit(user[0]) ? user : "\"" + user.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /* Не rynda: так мастер называет владельца базы самой Rynda, и если она стоит в той же PostgreSQL, CREATE USER упадёт */
    public const string DefaultUser = "rynda_monitor";

    /* Придуманный пароль: пять групп по четыре знака без похожих друг на друга - его можно и вставить, и переписать */
    public static string NewPassword() => string.Join('-', Enumerable.Range(0, 5).Select(_ => RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", 4)));

    public static DatabaseOptions Check(DatabaseOptions? o)
    {
        if (o is null || !Enum.IsDefined(o.Type)) throw new ArgumentException(Tr("Укажите вид базы: postgresql, mysql или redis."));
        if (!Enum.IsDefined(o.Tls)) throw new ArgumentException(Tr("Шифрование: auto, require или verify."));
        var user = Text(o.User, Tr("Имя пользователя"));
        if (user is null && o.Type != DatabaseType.Redis) throw new ArgumentException(Tr("Укажите имя пользователя базы, например rynda."));
        if (o.WarnPercent is < 0 or > 100) throw new ArgumentException(Tr("Предупреждать о соединениях можно с 1-100 %, 0 - не предупреждать."));
        return o with { User = user, Name = o.Type == DatabaseType.Redis ? null : Text(o.Name, Tr("Имя базы")) };

        static string? Text(string? s, string what) => string.IsNullOrWhiteSpace(s) ? null
            : s.Trim() is { Length: <= 128 } t && !t.Any(char.IsControl) ? t : throw new ArgumentException(Tr($"{what} - до 128 знаков в одну строку."));
    }

    /* "2,4 ГБ" - размер так, как его привыкли видеть; десятичный разделитель - запятая */
    public static string Size(long bytes)
    {
        string[] units = [Tr("Б"), Tr("КБ"), Tr("МБ"), Tr("ГБ"), Tr("ТБ")];
        var (v, i) = ((double)bytes, 0);
        while (v >= 1024 && i < units.Length - 1) (v, i) = (v / 1024, i + 1);
        return L.Decimal(v.ToString(v < 10 && i > 0 ? "0.#" : "0", CultureInfo.InvariantCulture)) + "\u00a0" + units[i];
    }
}
