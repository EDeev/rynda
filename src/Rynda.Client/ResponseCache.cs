using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rynda.Core;

namespace Rynda.Client;

internal readonly record struct CacheReadTicket(string CacheId, long Sequence, long Baseline);
internal enum CacheWrite { Written, Kept, NeedsRefresh }

/* Долгоживущий кеш ответов на устройстве (SQLite): сервер может быть недоступен неделями — приложение и командная строка
   показывают последнее полученное с пометкой «данные от …», а не пустой экран. Хранится последний ответ на каждый
   запрос; срока годности нет: решает человек, глядя на время.
   Кеш — подстраховка, а не причина упасть: не пишется или не читается (диск, права, испорченный файл) — работа идёт
   дальше, причина — в LastError. Ключи — с версией приложения: после обновления старые записи (в другом формате, без
   новых полей) не читаются, а не подменяют новые значения умолчаниями */
public sealed class ResponseCache(string path)
{
    readonly string connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    static readonly string Version = AppInfo.Version;
    bool ready;

    public string? LastError { get; private set; }
    bool passing;

    /* Свой файл кеша у каждого адреса API: ответ постороннего или тестового API не покажется как «сохранённые данные»
       настоящего */
    public static string PathFor(string directory, Uri api, string prefix = "cache") =>
        System.IO.Path.Combine(directory, $"{prefix}-{ApiFiles.Suffix(api)}.db");

    SqliteConnection Open()
    {
        try { return OpenOnce(); }
        /* Файл испорчен («не база SQLite», «повреждена») — пересоздать: иначе подстраховка не работала бы никогда */
        catch (SqliteException e) when (e.SqliteErrorCode is 26 or 11)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
            ready = false;
            (LastError, passing) = (Tr($"файл кеша был испорчен и создан заново: {e.Message}"), false);
            return OpenOnce();
        }
    }

    SqliteConnection OpenOnce()
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        DataDirectory.Ensure(dir);
        if (!File.Exists(path))
        {
            /* Файл создаётся сразу с правами 600 (и не по чужой ссылке — CreateNew): сведения о серверах — только владельцу */
            try { using (new FileStream(path, FileMode.CreateNew, FileAccess.Write)) { } }
            catch (IOException) when (File.Exists(path)) { }   // создал параллельный процесс
        }
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (UnauthorizedAccessException) { }   // не свой файл — оставить, SQLite сам скажет, если не сможет писать
        var c = new SqliteConnection(connection);
        try
        {
            c.Open();
            if (!ready)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "CREATE TABLE IF NOT EXISTS responses (key TEXT PRIMARY KEY, at TEXT NOT NULL, json TEXT NOT NULL)";
                cmd.ExecuteNonQuery();
                ready = true;
            }
            return c;
        }
        catch { c.Dispose(); throw; }   // не оставлять открытый файл — иначе его не удалить (Windows)
    }

    /* TypeInitializationException / DllNotFoundException — нативная библиотека SQLite не загрузилась (сборка без неё):
       кеш недоступен, но команда работает дальше */
    static bool Expected(Exception e) => e is SqliteException or IOException or UnauthorizedAccessException or JsonException or FormatException
        or TypeInitializationException or DllNotFoundException;

    internal CacheReadTicket? BeginCatalogRead(string key, string? expectedCacheId = null) =>
        BeginSnapshotRead(key, Tr("каталога"), expectedCacheId);

    internal CacheReadTicket? BeginIncidentRead(string key, string? expectedCacheId = null) =>
        BeginSnapshotRead(key, Tr("инцидентов"), expectedCacheId);

    CacheReadTicket? BeginSnapshotRead(string key, string scope, string? expectedCacheId)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS catalog_cache_clock (
                    id INTEGER PRIMARY KEY, cache_id TEXT NOT NULL, sequence INTEGER NOT NULL
                );
                INSERT INTO catalog_cache_clock (id, cache_id, sequence)
                SELECT 1, hex(randomblob(16)), 1
                WHERE $expected IS NULL OR EXISTS (SELECT 1 FROM catalog_cache_clock WHERE id = 1 AND cache_id = $expected)
                ON CONFLICT(id) DO UPDATE SET sequence = sequence + 1
                RETURNING cache_id, sequence, coalesce((
                    SELECT CASE WHEN json_valid(json) THEN json_extract(json, '$.cacheRequestSequence') END
                    FROM responses WHERE key = $key
                ), 0);
                """;
            cmd.Parameters.AddWithValue("$key", $"{Version}:{key}");
            cmd.Parameters.AddWithValue("$expected", (object?)expectedCacheId ?? DBNull.Value);
            using var row = cmd.ExecuteReader();
            if (row.Read()) return new(row.GetString(0), row.GetInt64(1), row.GetInt64(2));
            SnapshotRefreshFailed(scope, Tr("файл кеша сменился во время запроса"));
            return null;
        }
        catch (Exception e) when (Expected(e)) { Failed(Tr($"кеш не подготовлен: {e.Message}")); return null; }
    }

    public bool Put<T>(string key, T value, DateTimeOffset at)
    {
        try
        {
            using var c = Open();
            Write(c, null, key, value, at, null);
            Recovered();
            return true;
        }
        catch (Exception e) when (Expected(e)) { Failed(Tr($"кеш не записался: {e.Message}")); return false; }
    }

    internal CacheWrite PutCatalog(string key, CatalogResponse value, DateTimeOffset at, CacheReadTicket request) =>
        PutSnapshot(key, value, at, request, Tr("каталога"), catalogCursor: value.Cursor);

    internal CacheWrite PutIncident<T>(string key, T value, DateTimeOffset at, CacheReadTicket request, bool confirmed = false) =>
        PutSnapshot(key, value, at, request, Tr("инцидентов"), confirmed: confirmed);

    CacheWrite PutSnapshot<T>(string key, T value, DateTimeOffset at, CacheReadTicket request, string scope,
        long? catalogCursor = null, bool confirmed = false)
    {
        try
        {
            using var c = Open();
            // Блокировка записи удерживается от проверки базового снимка до обновления. HTTP уже завершился.
            using var tx = c.BeginTransaction(deferred: false);
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT coalesce(CASE WHEN json_valid(r.json) THEN json_extract(r.json, '$.cacheRequestSequence') END, 0),
                       CASE WHEN json_valid(r.json) THEN json_extract(r.json, '$.cursor') END,
                       r.at
                FROM catalog_cache_clock clock LEFT JOIN responses r ON r.key = $key
                WHERE clock.id = 1 AND clock.cache_id = $cacheId
                """;
            cmd.Parameters.AddWithValue("$key", $"{Version}:{key}");
            cmd.Parameters.AddWithValue("$cacheId", request.CacheId);
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read())
                {
                    SnapshotRefreshFailed(scope, Tr("файл кеша сменился во время запроса"));
                    return CacheWrite.Kept;
                }
                var storedSequence = row.GetInt64(0);
                int? order = catalogCursor is { } cursor
                    ? row.IsDBNull(1) ? null : cursor.CompareTo(row.GetInt64(1))
                    : ReadSnapshotOrder(row, at);
                if (order is { } difference && storedSequence != request.Baseline)
                {
                    var newerRequest = request.Sequence > storedSequence;
                    if (difference != 0 && newerRequest != (difference > 0)) return CacheWrite.NeedsRefresh;
                    if (!newerRequest) return CacheWrite.Kept;
                }
                // Для инцидентов более ранний At возможен при сбросе времени API. Один свежий запрос подтверждает его.
                else if (catalogCursor is null && order < 0 && !confirmed) return CacheWrite.NeedsRefresh;
            }
            Write(c, tx, key, value, at, request.Sequence);
            tx.Commit();
            Recovered();
            return CacheWrite.Written;
        }
        catch (Exception e) when (Expected(e)) { SnapshotRefreshFailed(scope, e.Message); return CacheWrite.Kept; }
    }

    static int? ReadSnapshotOrder(SqliteDataReader row, DateTimeOffset at) =>
        !row.IsDBNull(2) && DateTimeOffset.TryParse(row.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.None, out var storedAt)
            ? at.CompareTo(storedAt) : null;

    internal void CatalogRefreshFailed(string reason) => SnapshotRefreshFailed(Tr("каталога"), reason);

    internal void IncidentRefreshFailed(string reason) => SnapshotRefreshFailed(Tr("инцидентов"), reason);

    /* Такая ошибка проходит сама, как только запись или чтение снова удались */
    void Failed(string text) => (LastError, passing) = (text, true);

    void SnapshotRefreshFailed(string scope, string reason) => Failed(Tr($"кеш {scope} не обновлён: {reason}"));

    static void Write<T>(SqliteConnection c, SqliteTransaction? tx, string key, T value, DateTimeOffset at, long? sequence)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        const string upsert = " ON CONFLICT(key) DO UPDATE SET at = excluded.at, json = excluded.json";
        cmd.CommandText = sequence is null
            ? "INSERT INTO responses (key, at, json) VALUES ($k, $a, $j)" + upsert
            : "INSERT INTO responses (key, at, json) VALUES ($k, $a, json_set($j, '$.cacheRequestSequence', $sequence))" + upsert;
        cmd.Parameters.AddWithValue("$k", $"{Version}:{key}");
        cmd.Parameters.AddWithValue("$a", at.ToString("O"));
        cmd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(value, ApiClient.Json));
        if (sequence is { } ticket) cmd.Parameters.AddWithValue("$sequence", ticket);
        cmd.ExecuteNonQuery();
    }

    void Recovered()
    {
        if (passing) (LastError, passing) = (null, false);
    }

    public (T Value, DateTimeOffset At)? Get<T>(string key)
    {
        try
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT at, json FROM responses WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", $"{Version}:{key}");
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            var value = JsonSerializer.Deserialize<T>(r.GetString(1), ApiClient.Json);
            return value is null ? null : (value, DateTimeOffset.Parse(r.GetString(0), System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (Expected(e)) { Failed(Tr($"кеш не читается: {e.Message}")); return null; }
    }

    internal void Forget(string key)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DELETE FROM responses WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", $"{Version}:{key}");
            cmd.ExecuteNonQuery();
        }
        catch (Exception e) when (Expected(e)) { Failed(Tr($"кеш не обновился: {e.Message}")); }
    }

    /* Размер файла кеша на диске, байты (нет файла — 0) */
    public long SizeBytes()
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (IOException) { return 0; }
    }

    /* Выход из аккаунта — сохранённые сведения о серверах на устройстве не нужны; VACUUM — чтобы старые ответы не
       остались в свободных страницах файла. Не вышло — файл удаляется целиком */
    public bool Clear()
    {
        try
        {
            using (var c = Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM responses; VACUUM;";
                cmd.ExecuteNonQuery();
            }
            return true;
        }
        catch (Exception e) when (Expected(e))
        {
            try { SqliteConnection.ClearAllPools(); File.Delete(path); ready = false; return true; }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException) { Failed(Tr($"кеш не очистился: {e.Message}")); return false; }
        }
    }
}
