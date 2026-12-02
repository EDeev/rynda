using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rynda.Api.Data;

namespace Rynda.Tests;

public sealed class CatalogApiTests
{
    const string Path = "/rynda/api/catalog";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Catalog_requires_sign_in()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = factory.Anonymous();
        using var response = await http.GetAsync(Path, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Full_and_delta_include_seed_then_track_edits_and_tombstones()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        var initial = await FeedAsync(http);
        Assert.Equal(8, initial.GetProperty("groups").GetArrayLength());
        Assert.Equal(31, initial.GetProperty("items").GetArrayLength());
        Assert.True(Cursor(initial) > 0);

        using var createdGroup = await http.PostAsJsonAsync(Path + "/groups",
            new { code = "test-group", title = "Новая группа", sort = 130 }, Ct);
        var group = await ReadAsync(createdGroup, HttpStatusCode.Created);
        var groupId = group.GetProperty("id").GetGuid();
        var itemId = Guid.NewGuid();
        using var createdItem = await http.PostAsJsonAsync(Path + "/items",
            new { id = itemId, groupId, title = "Новая кнопка", url = "https://example.org/admin", note = "Заметка", tags = new[] { "API" }, sort = 7 }, Ct);
        var item = await ReadAsync(createdItem, HttpStatusCode.Created);
        Assert.Equal(itemId, item.GetProperty("id").GetGuid());
        Assert.Equal("Заметка", item.GetProperty("note").GetString());
        Assert.Equal("API", item.GetProperty("tags")[0].GetString());
        Assert.Equal(7, item.GetProperty("sort").GetInt32());
        var delta = await FeedAsync(http, Cursor(initial));
        Assert.Equal(groupId, Assert.Single(delta.GetProperty("groups").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(itemId, Assert.Single(delta.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        using var deniedDelete = await http.DeleteAsync(Path + $"/groups/{groupId}?version=1", Ct);
        var nonEmpty = await ReadAsync(deniedDelete, HttpStatusCode.Conflict);
        Assert.Equal("catalog_group_not_empty", nonEmpty.GetProperty("code").GetString());

        var itemPath = Path + $"/items/{itemId}";
        using var edit = await http.PatchAsJsonAsync(itemPath, new { version = 1, url = "https://example.org/new", note = (string?)null, groupId = (Guid?)null }, Ct);
        var edited = await ReadAsync(edit, HttpStatusCode.OK);
        Assert.Equal("Новая кнопка", edited.GetProperty("title").GetString());
        Assert.Equal("https://example.org/new", edited.GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, edited.GetProperty("groupId").ValueKind);
        Assert.Equal(2, edited.GetProperty("version").GetInt64());

        using var staleEdit = await http.PatchAsJsonAsync(itemPath, new { version = 1, title = "Старая правка" }, Ct);
        var conflict = await ReadAsync(staleEdit, HttpStatusCode.Conflict);
        Assert.Equal("application/problem+json", staleEdit.Content.Headers.ContentType?.MediaType);
        Assert.Equal("conflict", conflict.GetProperty("code").GetString());
        Assert.Equal(2, conflict.GetProperty("current").GetProperty("version").GetInt64());

        using var deleteItem = await http.DeleteAsync(itemPath + "?version=2", Ct);
        var removedItem = await ReadAsync(deleteItem, HttpStatusCode.OK);
        Assert.Equal(3, removedItem.GetProperty("version").GetInt64());
        Assert.NotEqual(JsonValueKind.Null, removedItem.GetProperty("deletedAt").ValueKind);
        using var deleteGroup = await http.DeleteAsync(Path + $"/groups/{groupId}?version=1", Ct);
        var removedGroup = await ReadAsync(deleteGroup, HttpStatusCode.OK);
        Assert.NotEqual(JsonValueKind.Null, removedGroup.GetProperty("deletedAt").ValueKind);

        var tombstones = await FeedAsync(http, Cursor(delta));
        Assert.Equal(3, Assert.Single(tombstones.GetProperty("items").EnumerateArray()).GetProperty("version").GetInt64());
        Assert.Equal(2, Assert.Single(tombstones.GetProperty("groups").EnumerateArray()).GetProperty("version").GetInt64());
        Assert.Equal(31, (await FeedAsync(http)).GetProperty("items").GetArrayLength());
        var empty = await FeedAsync(http, Cursor(tombstones));
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        Assert.Empty(empty.GetProperty("groups").EnumerateArray());
    }

    [Fact]
    public async Task Concurrent_create_retries_preserve_identity_and_do_not_advance_cursor()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        var id = Guid.NewGuid();
        var input = new { id, title = "Одна кнопка", url = "https://example.org" };
        var cursor = Cursor(await FeedAsync(http));

        var attempts = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => http.PostAsJsonAsync(Path + "/items", input, Ct)));
        try
        {
            Assert.Single(attempts, result => result.StatusCode == HttpStatusCode.Created);
            Assert.Equal(3, attempts.Count(result => result.StatusCode == HttpStatusCode.OK));
            foreach (var attempt in attempts)
                Assert.Equal(id, (await ReadAsync(attempt, attempt.StatusCode)).GetProperty("id").GetGuid());
        }
        finally { foreach (var attempt in attempts) attempt.Dispose(); }

        var delta = await FeedAsync(http, cursor);
        Assert.Equal(cursor + 1, Cursor(delta));
        Assert.Single(delta.GetProperty("items").EnumerateArray());

        using var different = await http.PostAsJsonAsync(Path + "/items", input with { title = "Другая кнопка" }, Ct);
        var conflict = await ReadAsync(different, HttpStatusCode.Conflict);
        Assert.Equal("Одна кнопка", conflict.GetProperty("current").GetProperty("title").GetString());
        Assert.Equal(Cursor(delta), Cursor(await FeedAsync(http)));
    }

    [Fact]
    public async Task Bulk_update_is_visible_to_delta_even_if_transaction_commits_after_another_read()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        var initial = await FeedAsync(http);
        var group = initial.GetProperty("groups")[0];
        var id = group.GetProperty("id").GetGuid();

        await using var connection = new NpgsqlConnection(factory.Connection);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var update = new NpgsqlCommand("UPDATE catalog_groups SET title = 'Новое имя' WHERE id = @id", connection, transaction);
        update.Parameters.AddWithValue("id", id);
        Assert.Equal(1, await update.ExecuteNonQueryAsync(Ct));

        var pendingCreate = http.PostAsJsonAsync(Path + "/items", new { title = "После правки", url = "https://example.org" }, Ct);
        var beforeCommit = await FeedAsync(http, Cursor(initial));
        Assert.Equal(Cursor(initial), Cursor(beforeCommit));
        Assert.Empty(beforeCommit.GetProperty("groups").EnumerateArray());
        Assert.Empty(beforeCommit.GetProperty("items").EnumerateArray());
        await transaction.CommitAsync(Ct);

        using var created = await pendingCreate;
        await ReadAsync(created, HttpStatusCode.Created);
        var afterCommit = await FeedAsync(http, Cursor(beforeCommit));
        Assert.Equal(Cursor(initial) + 2, Cursor(afterCommit));
        var updated = Assert.Single(afterCommit.GetProperty("groups").EnumerateArray());
        Assert.Equal("Новое имя", updated.GetProperty("title").GetString());
        Assert.Equal(group.GetProperty("version").GetInt64() + 1, updated.GetProperty("version").GetInt64());
        Assert.Single(afterCommit.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Concurrent_commit_between_clock_and_rows_stays_outside_the_snapshot()
    {
        var pause = new PauseCatalogRead();
        await using var factory = await ApiFactory.StartAsync([], services =>
            services.ConfigureDbContext<RyndaDb>(options => options.AddInterceptors(pause)));
        using var http = await LoginAsync(factory);
        var initial = await FeedAsync(http);
        var group = initial.GetProperty("groups")[0];
        var groupId = group.GetProperty("id").GetGuid();

        pause.Arm();
        var pending = FeedAsync(http);
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            using var edited = await http.PatchAsJsonAsync(Path + $"/groups/{groupId}", new { version = 1, title = "Новое имя" }, Ct);
            await ReadAsync(edited, HttpStatusCode.OK);
        }
        finally { pause.Release.TrySetResult(); }

        var snapshot = await pending;
        Assert.Equal(Cursor(initial), Cursor(snapshot));
        Assert.Equal(group.GetProperty("title").GetString(), snapshot.GetProperty("groups")[0].GetProperty("title").GetString());

        var next = await FeedAsync(http, Cursor(snapshot));
        Assert.Equal(Cursor(initial) + 1, Cursor(next));
        Assert.Equal("Новое имя", Assert.Single(next.GetProperty("groups").EnumerateArray()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Migration_preserves_existing_rows_and_seeds_only_once()
    {
        var connection = await TestPostgres.NewDatabaseAsync();
        try
        {
            var options = new DbContextOptionsBuilder<RyndaDb>().UseNpgsql(connection).UseSnakeCaseNamingConvention().Options;
            await using var db = new RyndaDb(options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261127120406_BoundUnverifiedAlertOccurrences", Ct);
            var groupId = Guid.NewGuid();
            var otherId = Guid.NewGuid();
            var itemId = Guid.NewGuid();
            var when = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO catalog_groups (id, title, sort, version, updated_at)
                VALUES ({groupId}, 'Старая группа', 80, 7, {when}), ({otherId}, 'Другая группа', 90, 6, {when});
                INSERT INTO catalog_items (id, group_id, title, url, tags, sort, version, updated_at, deleted_at)
                VALUES ({itemId}, {groupId}, 'Старая кнопка', 'https://example.org', ARRAY['old'], 1, 9, {when}, {when});
                """, Ct);

            await migrator.MigrateAsync(cancellationToken: Ct);
            var groups = await db.CatalogGroups.AsNoTracking().ToListAsync(Ct);
            var items = await db.CatalogItems.AsNoTracking().ToListAsync(Ct);
            var cursor = await db.CatalogClock.Select(row => row.Cursor).SingleAsync(Ct);
            var legacyGroup = Assert.Single(groups, row => row.Id == groupId);
            Assert.Equal($"group-{groupId}", legacyGroup.Code);
            Assert.Equal(7, legacyGroup.Version);
            Assert.Equal(when, legacyGroup.UpdatedAt);
            Assert.Equal($"group-{otherId}", Assert.Single(groups, row => row.Id == otherId).Code);

            var legacyItem = Assert.Single(items, row => row.Id == itemId);
            Assert.Equal(groupId, legacyItem.GroupId);
            Assert.Equal(9, legacyItem.Version);
            Assert.Equal(when, legacyItem.DeletedAt);
            Assert.Equal(new[] { "old" }, legacyItem.Tags);
            Assert.Equal(10, groups.Count);
            Assert.Equal(32, items.Count);
            var allChanges = groups.Select(row => row.ChangeSeq).Concat(items.Select(row => row.ChangeSeq)).Order();
            Assert.Equal(Enumerable.Range(1, 42).Select(seq => (long)seq), allChanges);
            Assert.Equal(42, cursor);

            var edited = Assert.Single(groups, row => row.Code == "vpn");
            await db.CatalogGroups.Where(row => row.Id == edited.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Title, "Имя владельца"), Ct);
            await migrator.MigrateAsync(cancellationToken: Ct);
            Assert.Equal("Имя владельца", await db.CatalogGroups.Where(row => row.Id == edited.Id).Select(row => row.Title).SingleAsync(Ct));
            Assert.Equal(cursor + 1, await db.CatalogClock.Select(row => row.Cursor).SingleAsync(Ct));
        }
        finally { await TestPostgres.DropDatabaseAsync(connection); }
    }

    sealed class PauseCatalogRead : DbCommandInterceptor
    {
        int armed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm() => Interlocked.Exchange(ref armed, 1);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM catalog_groups AS", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref armed, 0) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("//example.org")]
    [InlineData("https://user:pass@example.org")]
    public async Task Browser_links_reject_dangerous_url_forms(string url)
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        using var response = await http.PostAsJsonAsync(Path + "/items", new { title = "Ссылка", url }, Ct);
        await ReadAsync(response, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Checks_accept_existing_labels_without_allowing_arbitrary_probes()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        var input = new
        {
            title = "Проверка", url = "https://example.org/admin",
            check = new { kind = "bb", target = "https://example.org/" },
        };

        using var label = await http.PostAsJsonAsync(Path + "/items", input, Ct);
        var created = await ReadAsync(label, HttpStatusCode.Created);
        Assert.Equal("https://example.org/", created.GetProperty("check").GetProperty("target").GetString());
        var itemPath = Path + $"/items/{created.GetProperty("id").GetGuid()}";
        using var clear = await http.PatchAsJsonAsync(itemPath, new { version = 1, check = (object?)null }, Ct);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(clear, HttpStatusCode.OK)).GetProperty("check").ValueKind);

        using var direct = await http.PostAsJsonAsync(Path + "/items", input with
        {
            check = new { kind = "http", target = "http://127.0.0.1/private" },
        }, Ct);
        await ReadAsync(direct, HttpStatusCode.BadRequest);

        using var query = await http.PostAsJsonAsync(Path + "/items", input with
        {
            check = new { kind = "prom", target = "up" },
        }, Ct);
        await ReadAsync(query, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Pages_cover_a_snapshot_larger_than_the_client_response_limit()
    {
        const int clientLimit = 4 * 1024 * 1024;
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        await using (var connection = new NpgsqlConnection(factory.Connection))
        {
            await connection.OpenAsync(Ct);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO catalog_groups (id, code, title, sort)
                SELECT gen_random_uuid(), 'large-' || i, 'Группа', 7 FROM generate_series(1, 53) AS i;
                INSERT INTO catalog_items (id, title, url, note, tags, sort, deleted_at)
                SELECT gen_random_uuid(), 'Кнопка', 'https://example.org', repeat('x', 4000), ARRAY[]::text[], 7,
                    CASE WHEN i = 1101 THEN now() ELSE NULL END
                FROM generate_series(1, 1101) AS i;
                """, connection);
            await insert.ExecuteNonQueryAsync(Ct);
        }

        using var legacy = await http.GetAsync(Path, Ct);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        var completeBytes = await legacy.Content.ReadAsByteArrayAsync(Ct);
        Assert.True(completeBytes.Length > clientLimit);
        using var complete = JsonDocument.Parse(completeBytes);

        var groups = new List<Guid>();
        var items = new List<Guid>();
        long? cursor = null;
        int? offset = 0;
        int pages = 0;
        do
        {
            using var response = await http.GetAsync(cursor is null ? Path + "/page" : Path + $"/page?cursor={cursor}&offset={offset}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
            Assert.True(bytes.Length < clientLimit);
            using var page = JsonDocument.Parse(bytes);
            var body = page.RootElement;
            var groupsOnPage = body.GetProperty("groups");
            var itemsOnPage = body.GetProperty("items");
            Assert.InRange(groupsOnPage.GetArrayLength(), 0, 48);
            Assert.InRange(itemsOnPage.GetArrayLength(), 0, 48);
            cursor ??= Cursor(body);
            Assert.Equal(cursor, Cursor(body));
            groups.AddRange(Ids(groupsOnPage));
            items.AddRange(Ids(itemsOnPage));
            var next = body.GetProperty("nextOffset");
            offset = next.ValueKind == JsonValueKind.Null ? null : next.GetInt32();
            Assert.True(++pages <= 24);
        } while (offset is not null);

        Assert.Equal(Cursor(complete.RootElement), cursor);
        Assert.Equal(61, groups.Count);
        Assert.Equal(1131, items.Count);
        Assert.Equal(Ids(complete.RootElement.GetProperty("groups")), groups);
        Assert.Equal(Ids(complete.RootElement.GetProperty("items")), items);

        static IEnumerable<Guid> Ids(JsonElement rows) =>
            rows.EnumerateArray().Select(row => row.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Subsequent_page_rejects_a_changed_or_missing_cursor()
    {
        await using var factory = await ApiFactory.StartAsync();
        using var http = await LoginAsync(factory);
        using var first = await http.GetAsync(Path + "/page", Ct);
        var cursor = Cursor(await ReadAsync(first, HttpStatusCode.OK));

        using var missing = await http.GetAsync(Path + "/page?offset=48", Ct);
        await ReadAsync(missing, HttpStatusCode.BadRequest);

        using var changed = await http.PostAsJsonAsync(Path + "/groups", new { title = "Новая группа", code = "new" }, Ct);
        await ReadAsync(changed, HttpStatusCode.Created);

        using var stale = await http.GetAsync(Path + $"/page?offset=48&cursor={cursor}", Ct);
        var conflict = await ReadAsync(stale, HttpStatusCode.Conflict);
        Assert.Equal("catalog_changed", conflict.GetProperty("code").GetString());
        var legacyDelta = await FeedAsync(http, cursor);
        Assert.Single(legacyDelta.GetProperty("groups").EnumerateArray());
    }

    static async Task<HttpClient> LoginAsync(ApiFactory factory)
    {
        const string password = "Rynda tests only 12";
        await factory.SetPasswordAsync(password, temporary: false);
        return (await factory.LoginAsync(password)).Client;
    }

    static long Cursor(JsonElement feed) => feed.GetProperty("cursor").GetInt64();

    static async Task<JsonElement> FeedAsync(HttpClient http, long? since = null)
    {
        using var response = await http.GetAsync(since is null ? Path : Path + $"?since={since}", Ct);
        return await ReadAsync(response, HttpStatusCode.OK);
    }

    static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
