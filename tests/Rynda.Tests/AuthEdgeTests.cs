using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Auth;
using Rynda.Api.Data;

namespace Rynda.Tests;

/* Граничные случаи входа — то, что нашло ревью 11.11.2026: параллельный перебор, гонки, срок временного пароля,
   повторный вход, кривые запросы, служебная команда */
public class AuthEdgeTests
{
    const string Perm = "постоянный-пароль-2";
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static async Task<(HttpStatusCode Status, string? Code)> Problem(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync(Ct);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        return (r.StatusCode, JsonDocument.Parse(body).RootElement.TryGetProperty("code", out var c) ? c.GetString() : null);
    }

    static Task<HttpResponseMessage> Login(HttpClient http, string password, string device = "тест") =>
        http.PostAsJsonAsync("/rynda/api/auth/login", new { password, deviceName = device, platform = "test" }, Ct);

    /* Пачка параллельных неверных паролей не получает больше 10 попыток: место в счётчике занимается до проверки */
    [Fact]
    public async Task Parallel_burst_cannot_exceed_the_limit()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var http = api.Anonymous();
        var all = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Login(http, $"не-тот-пароль-{i}")));
        Assert.True(all.Count(r => r.StatusCode == HttpStatusCode.Unauthorized) <= 10);
        Assert.True(all.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests) >= 20);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(http, Perm)).StatusCode);
    }

    /* Смена пароля и вход — общий счётчик: украденный токен не даёт перебирать текущий пароль */
    [Fact]
    public async Task Password_change_is_throttled_too()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        for (var i = 0; i < 10; i++)
            await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = $"не-тот-{i}-пароль", @new = "новый-пароль-555" }, Ct);
        var r = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = "новый-пароль-555" }, Ct);
        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_attempts"), await Problem(r));
    }

    /* Временный пароль живёт ограниченное время (по умолчанию сутки): ни войти, ни сменить его с выданного токена */
    [Fact]
    public async Task Temporary_password_expires()
    {
        await using var api = await ApiFactory.StartAsync(new() { ["Auth:Password:TemporaryLifetime"] = "00:00:02" });
        await api.SetPasswordAsync("временный-пароль-1", temporary: true);
        var (http, _) = await api.LoginAsync("временный-пароль-1");
        await Task.Delay(2200, Ct);
        Assert.Equal((HttpStatusCode.Unauthorized, "temporary_password_expired"), await Problem(await Login(api.Anonymous(), "временный-пароль-1")));
        var change = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = "временный-пароль-1", @new = Perm }, Ct);
        Assert.Equal((HttpStatusCode.Unauthorized, "temporary_password_expired"), await Problem(change));
    }

    /* Повторный вход той же установки приложения заменяет прежнюю запись: старый токен больше не действует, дублей нет */
    [Fact]
    public async Task Relogin_of_the_same_installation_replaces_it()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var installation = Guid.NewGuid();
        var (old, _) = await api.LoginAsync(Perm, "телефон", installation);
        var (fresh, _) = await api.LoginAsync(Perm, "телефон", installation);
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/rynda/api/me", Ct)).StatusCode);
        var list = await fresh.GetFromJsonAsync<List<Rynda.Core.DeviceInfo>>("/rynda/api/auth/devices", Ct);
        Assert.Single(list!);
    }

    /* Два разных устройства с одинаковым названием («Ubuntu») друг друга не выкидывают */
    [Fact]
    public async Task Same_name_different_installations_coexist()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (first, _) = await api.LoginAsync(Perm, "Ubuntu", Guid.NewGuid());
        var (second, _) = await api.LoginAsync(Perm, "Ubuntu", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/rynda/api/me", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/rynda/api/me", Ct)).StatusCode);
    }

    /* Чужой перебор входа не закрывает владельцу смену пароля: у смены — свой счётчик на устройство */
    [Fact]
    public async Task Login_flood_does_not_block_password_change()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        for (var i = 0; i < 10; i++) await Login(api.Anonymous(), $"не-тот-пароль-{i}");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(api.Anonymous(), Perm)).StatusCode);
        var r = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = "новый-пароль-555" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
    }

    /* Сброс пароля на dorm снимает блокировку входа: неудачи до сброса не считаются */
    [Fact]
    public async Task Password_reset_lifts_the_login_block()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        for (var i = 0; i < 10; i++) await Login(api.Anonymous(), $"не-тот-пароль-{i}");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(api.Anonymous(), Perm)).StatusCode);
        await Task.Delay(20, Ct);   // время сброса — строго позже неудач
        Assert.Equal(0, await AdminCommands.SetTemporaryPasswordAsync(api.Services, "сброшенный-пароль-1", TextWriter.Null, TextWriter.Null, Ct));
        Assert.Equal(HttpStatusCode.OK, (await Login(api.Anonymous(), "сброшенный-пароль-1")).StatusCode);
    }

    /* Пароль не задан (строку удалили руками), а токен жив — смена пароля говорит «не задан», а не «неверный» */
    [Fact]
    public async Task Password_change_without_password_says_not_set()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        using (var scope = api.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<RyndaDb>().AuthSecrets.ExecuteDeleteAsync(Ct);
        var r = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = "новый-пароль-555" }, Ct);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "password_not_set"), await Problem(r));
    }

    /* Временный пароль без срока (ручная правка записи) — считается истёкшим */
    [Fact]
    public void Temporary_without_expiry_is_expired() =>
        Assert.True(new StoredPassword("h", Temporary: true, DateTimeOffset.UtcNow, ExpiresAt: null).Expired(DateTimeOffset.UtcNow));

    /* С временным паролем можно выйти, но нельзя отзывать чужие устройства */
    [Fact]
    public async Task Temporary_password_can_logout_but_not_revoke()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync("временный-пароль-1", temporary: true);
        var (http, login) = await api.LoginAsync("временный-пароль-1");
        Assert.Equal((HttpStatusCode.Forbidden, "password_change_required"),
            await Problem(await http.DeleteAsync($"/rynda/api/auth/devices/{login.DeviceId}", Ct)));
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync("/rynda/api/auth/logout", null, Ct)).StatusCode);
    }

    /* Всё, кроме /health и входа, без токена закрыто — и с понятным кодом */
    [Theory]
    [InlineData("GET", "/rynda/api/me")]
    [InlineData("GET", "/rynda/api/auth/devices")]
    [InlineData("POST", "/rynda/api/auth/logout")]
    [InlineData("POST", "/rynda/api/auth/password")]
    [InlineData("DELETE", "/rynda/api/auth/devices/00000000-0000-0000-0000-000000000001")]
    public async Task Closed_endpoints_need_sign_in(string method, string path)
    {
        await using var api = await ApiFactory.StartAsync();
        var r = await api.Anonymous().SendAsync(new HttpRequestMessage(new HttpMethod(method), path), Ct);
        Assert.Equal((HttpStatusCode.Unauthorized, "auth_required"), await Problem(r));
    }

    /* Токен правильного вида, но чужой — 401 после поиска в базе, а не по виду */
    [Fact]
    public async Task Unknown_token_of_valid_format_is_rejected()
    {
        await using var api = await ApiFactory.StartAsync();
        var http = api.Anonymous();
        http.DefaultRequestHeaders.Authorization = new("Bearer", DeviceTokens.New());
        Assert.Equal((HttpStatusCode.Unauthorized, "token_invalid"), await Problem(await http.GetAsync("/rynda/api/me", Ct)));
    }

    /* Кривые запросы — 400/413/415 с кодом, а не 500 и не «база недоступна» */
    [Fact]
    public async Task Bad_requests_get_clear_codes()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var http = api.Anonymous();
        const string url = "/rynda/api/auth/login";

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),
            await Problem(await http.PostAsync(url, new StringContent("", Encoding.UTF8, "application/json"), Ct)));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),
            await Problem(await http.PostAsync(url, new StringContent("{не json", Encoding.UTF8, "application/json"), Ct)));
        /* Не JSON по типу: ASP.NET отвечает служебной точкой, а она закрыта политикой «всё закрыто» — аноним получает 401;
           главное — ответ с кодом, а не 500 */
        var (st, code) = await Problem(await http.PostAsync(url, new StringContent("password=x", Encoding.UTF8, "text/plain"), Ct));
        Assert.True(st is HttpStatusCode.UnsupportedMediaType or HttpStatusCode.Unauthorized && code is not null);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),   // \0 PostgreSQL не принимает — отсекаем раньше
            await Problem(await Login(http, Perm, "теле\0фон")));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await Problem(await Login(http, Perm, new string('я', 101))));
        var huge = JsonSerializer.Serialize(new { password = new string('x', 100_000), deviceName = "a", platform = "b" });
        /* Огромное тело: на dorm его отрежет Kestrel (413), тестовый сервер лимиты Kestrel не применяет — тогда 400 по
           длине пароля. В обоих случаях отказ с кодом */
        var (big, bigCode) = await Problem(await http.PostAsync(url, new StringContent(huge, Encoding.UTF8, "application/json"), Ct));
        Assert.True(big is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest && bigCode is not null);
    }

    /* Две смены пароля одновременно с двух устройств: проходит ровно одна, вторая видит уже новый пароль — и хотя бы
       одно устройство остаётся в системе (раньше обе могли выкинуть друг друга) */
    [Fact]
    public async Task Two_simultaneous_password_changes_do_not_lock_out_everyone()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (a, _) = await api.LoginAsync(Perm, "телефон");
        var (b, _) = await api.LoginAsync(Perm, "ноутбук");
        var results = await Task.WhenAll(
            a.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = "пароль-с-телефона-1" }, Ct),
            b.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = "пароль-с-ноутбука-2" }, Ct));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Forbidden);
        var alive = await Task.WhenAll(a.GetAsync("/rynda/api/me", Ct), b.GetAsync("/rynda/api/me", Ct));
        Assert.Single(alive, r => r.StatusCode == HttpStatusCode.OK);
    }

    /* Служебная команда: задаёт временный пароль (как есть, с пробелами), выкидывает все устройства, проверяет длину */
    [Fact]
    public async Task Admin_command_sets_temporary_password_and_signs_everyone_out()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);

        var o = new StringWriter();
        Assert.Equal(0, await AdminCommands.SetTemporaryPasswordAsync(api.Services, " сброс пароля  \n", o, TextWriter.Null, Ct));
        Assert.Contains("Устройств вышло: 1", o.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/rynda/api/me", Ct)).StatusCode);
        var (_, login) = await api.LoginAsync(" сброс пароля  ");
        Assert.True(login.MustChangePassword);

        Assert.Equal(2, await AdminCommands.SetTemporaryPasswordAsync(api.Services, "короткий", TextWriter.Null, TextWriter.Null, Ct));
        Assert.Equal(2, await AdminCommands.SetTemporaryPasswordAsync(api.Services, new string('x', 257), TextWriter.Null, TextWriter.Null, Ct));

        var generated = new StringWriter();
        Assert.Equal(0, await AdminCommands.SetTemporaryPasswordAsync(api.Services, null, generated, TextWriter.Null, Ct));
        var password = generated.ToString().Split('\n')[0].Replace("Временный пароль: ", "").Trim();
        Assert.True(password.Length >= AuthEndpoints.MinPasswordLength);
        Assert.Equal(HttpStatusCode.OK, (await Login(api.Anonymous(), password)).StatusCode);
    }

    /* Ошибка данных при живой базе — не «база недоступна» (иначе клиент повторял бы бесконечно) */
    [Fact]
    public void Data_errors_are_not_database_down()
    {
        static Npgsql.PostgresException Pg(string state) => new("x", "ERROR", "ERROR", state);
        Assert.False(Rynda.Api.ErrorHandler.IsDatabaseDown(Pg("23505")));   // уникальность
        Assert.False(Rynda.Api.ErrorHandler.IsDatabaseDown(Pg("22021")));   // кривая кодировка
        Assert.True(Rynda.Api.ErrorHandler.IsDatabaseDown(Pg("57P01")));    // сервер останавливается
        Assert.True(Rynda.Api.ErrorHandler.IsDatabaseDown(Pg("08006")));    // связь оборвалась
        Assert.True(Rynda.Api.ErrorHandler.IsDatabaseDown(new Npgsql.NpgsqlException("connection refused")));
    }
}
