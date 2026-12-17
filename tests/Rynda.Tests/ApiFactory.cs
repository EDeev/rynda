using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rynda.Api.Auth;
using Testcontainers.PostgreSql;

namespace Rynda.Tests;

/* Один PostgreSQL 18 (как на dorm) в Docker на весь прогон, у каждого теста — своя чистая база: тесты не мешают друг
   другу и идут параллельно. Контейнер убирает сам Testcontainers (Ryuk) после завершения прогона */
static class TestPostgres
{
    static readonly Lazy<Task<PostgreSqlContainer>> Container = new(async () =>
    {
        /* Тестов много, и каждый — со своей базой и пулом соединений: стандартных 100 соединений мало */
        var c = new PostgreSqlBuilder("postgres:18").WithCommand("-c", "max_connections=500").Build();
        await c.StartAsync();
        return c;
    });

    public static async Task<string> NewDatabaseAsync()
    {
        var c = await Container.Value;
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var conn = new NpgsqlConnection(c.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        return new NpgsqlConnectionStringBuilder(c.GetConnectionString()) { Database = name }.ConnectionString;
    }

    public static async Task DropDatabaseAsync(string connection)
    {
        var c = await Container.Value;
        var name = new NpgsqlConnectionStringBuilder(connection).Database;
        await using var conn = new NpgsqlConnection(c.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

/* Список серверов и каталог, с которыми идут проверки API: новая установка пустая (EmptyInstallTests), а здесь нужны данные */
static class ParkSeed
{
    public static async Task FillAsync(string connection)
    {
        await using var conn = new NpgsqlConnection(connection);
        await conn.OpenAsync();
        async Task Run(string sql, params object?[] values)
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var v in values) cmd.Parameters.Add(new() { Value = v ?? DBNull.Value });
            await cmd.ExecuteNonQueryAsync();
        }
        (string, string)[] servers = [("spb", "Санкт-Петербург"), ("ams", "Амстердам"), ("prg", "Прага"), ("msk", "Москва"), ("dorm", "Домашний сервер")];
        foreach (var (i, (name, title)) in servers.Index())
            await Run("INSERT INTO servers (name, title, sort, hidden, needs_title) VALUES ($1, $2, $3, false, false)", name, title, i + 1);
        foreach (var g in CatalogPanelSeed.Groups)
            await Run("INSERT INTO catalog_groups (id, code, title, sort) VALUES ($1, $2, $3, $4)", g.Id, g.Code, g.Title, g.Sort);
        foreach (var x in CatalogPanelSeed.Items)
            await Run("INSERT INTO catalog_items (id, group_id, title, url, sort, tags, check_kind, check_target) VALUES ($1, $2, $3, $4, $5, ARRAY[]::text[], $6::text, $7::text)",
                x.Id, x.GroupId, x.Title, x.Url, x.Sort, x.CheckKind, x.CheckTarget);
    }
}

/* API с настоящей базой: миграции применяются при старте, как на dorm. Argon2 — дешёвый, пауза после неверного
   пароля — 0: иначе прогон шёл бы минутами */
sealed class ApiFactory : WebApplicationFactory<Rynda.Api.Data.RyndaDb>
{
    public string Connection { get; private init; } = "";

    public static async Task<ApiFactory> StartAsync()
    {
        var f = new ApiFactory { Connection = await TestPostgres.NewDatabaseAsync() };
        _ = f.Services;   // старт приложения и миграции — сейчас, а не в первом запросе
        await ParkSeed.FillAsync(f.Connection);
        return f;
    }

    /* Настройки для отдельных тестов (срок временного пароля и т.п.) */
    public Dictionary<string, string> Settings { get; init; } = [];

    /* Подмена служб для отдельных тестов (Prometheus и т.п.) */
    public Action<IServiceCollection>? TestServices { get; init; }

    public static async Task<ApiFactory> StartAsync(Dictionary<string, string> settings, Action<IServiceCollection>? services = null, bool empty = false)
    {
        var f = new ApiFactory { Connection = await TestPostgres.NewDatabaseAsync(), Settings = settings, TestServices = services };
        _ = f.Services;
        if (!empty) await ParkSeed.FillAsync(f.Connection);
        return f;
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseEnvironment("Production");   // как на dorm: в разработке ASP.NET отвечает на кривые запросы иначе
        b.UseSetting("ConnectionStrings:Rynda", Connection);
        b.UseSetting("Auth:Argon2:MemoryKiB", "1024");
        b.UseSetting("Auth:Argon2:Iterations", "1");
        b.UseSetting("Auth:Throttle:FailureDelayMs", "0");
        foreach (var (k, v) in Settings) b.UseSetting(k, v);
        if (TestServices is not null) b.ConfigureTestServices(TestServices);
    }

    public async Task SetPasswordAsync(string password, bool temporary)
    {
        using var scope = Services.CreateScope();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        await scope.ServiceProvider.GetRequiredService<PasswordStore>().SetAsync(await hasher.HashAsync(password), temporary);
    }

    public HttpClient Anonymous() => CreateClient();

    public async Task<(HttpClient Client, Rynda.Core.LoginResponse Login)> LoginAsync(string password, string device = "тест",
        Guid? installation = null)
    {
        var r = await CreateClient().PostAsJsonAsync("/rynda/api/auth/login",
            new { password, deviceName = device, platform = "test", installationId = installation }, TestContext.Current.CancellationToken);
        r.EnsureSuccessStatusCode();
        var login = (await r.Content.ReadFromJsonAsync<Rynda.Core.LoginResponse>(TestContext.Current.CancellationToken))!;
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return (client, login);
    }
}
