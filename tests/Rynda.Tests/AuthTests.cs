using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Auth;
using Rynda.Api.Data;

namespace Rynda.Tests;

/* Вход по docs/api-design.md §2 — на настоящем PostgreSQL 18, у каждого теста своя база */
public class AuthTests
{
    const string Temp = "временный-пароль-1";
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

    /* Свежая установка: пароля ещё нет — вход объясняет, как его задать, а не «неверный пароль» */
    [Fact]
    public async Task Login_before_password_is_set_says_how_to_set_it()
    {
        await using var api = await ApiFactory.StartAsync();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "password_not_set"), await Problem(await Login(api.Anonymous(), "что-угодно-12")));
    }

    [Fact]
    public async Task Wrong_password_is_rejected_with_code()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        Assert.Equal((HttpStatusCode.Unauthorized, "wrong_password"), await Problem(await Login(api.Anonymous(), "не-тот-пароль-1")));
    }

    /* С временным паролем — только /me, смена пароля и выход; после смены открывается остальное */
    [Fact]
    public async Task Temporary_password_opens_only_password_change()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Temp, temporary: true);
        var (http, login) = await api.LoginAsync(Temp);
        Assert.True(login.MustChangePassword);

        var me = await http.GetFromJsonAsync<Rynda.Core.MeResponse>("/rynda/api/me", Ct);
        Assert.True(me!.MustChangePassword);
        Assert.Equal(login.DeviceId, me.DeviceId);
        Assert.Equal((HttpStatusCode.Forbidden, "password_change_required"), await Problem(await http.GetAsync("/rynda/api/auth/devices", Ct)));

        var change = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = Temp, @new = Perm }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/rynda/api/auth/devices", Ct)).StatusCode);
        Assert.False((await http.GetFromJsonAsync<Rynda.Core.MeResponse>("/rynda/api/me", Ct))!.MustChangePassword);
    }

    /* Смена пароля выкидывает все остальные устройства (пароль могли сменить из-за утечки), текущее остаётся;
       старый пароль больше не подходит */
    [Fact]
    public async Task Password_change_signs_out_other_devices()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (phone, _) = await api.LoginAsync(Perm, "телефон");
        var (laptop, _) = await api.LoginAsync(Perm, "ноутбук");

        const string next = "ещё-один-пароль-3";
        Assert.Equal(HttpStatusCode.NoContent,
            (await phone.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = next }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/rynda/api/me", Ct)).StatusCode);
        Assert.Equal((HttpStatusCode.Unauthorized, "token_invalid"), await Problem(await laptop.GetAsync("/rynda/api/me", Ct)));
        Assert.Equal((HttpStatusCode.Unauthorized, "wrong_password"), await Problem(await Login(api.Anonymous(), Perm)));
        Assert.Equal(HttpStatusCode.OK, (await Login(api.Anonymous(), next)).StatusCode);
    }

    [Theory]
    [InlineData("короткий", "weak_password")]
    [InlineData(Perm, "same_password")]
    public async Task New_password_must_be_long_and_different(string next, string code)
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        var r = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = Perm, @new = next }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, code), await Problem(r));
    }

    [Fact]
    public async Task Wrong_current_password_does_not_change_it()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        var r = await http.PostAsJsonAsync("/rynda/api/auth/password", new { current = "не-тот-пароль-1", @new = "новый-пароль-555" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "wrong_password"), await Problem(r));
        Assert.Equal(HttpStatusCode.OK, (await Login(api.Anonymous(), Perm)).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_token()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync("/rynda/api/auth/logout", null, Ct)).StatusCode);
        Assert.Equal((HttpStatusCode.Unauthorized, "token_invalid"), await Problem(await http.GetAsync("/rynda/api/me", Ct)));
    }

    /* «Потерял телефон»: с ноутбука видно телефон в списке и его можно отозвать */
    [Fact]
    public async Task Lost_device_can_be_revoked_from_another()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (phone, phoneLogin) = await api.LoginAsync(Perm, "телефон");
        var (laptop, _) = await api.LoginAsync(Perm, "ноутбук");

        var list = await laptop.GetFromJsonAsync<List<Rynda.Core.DeviceInfo>>("/rynda/api/auth/devices", Ct);
        Assert.Equal(["телефон", "ноутбук"], list!.Select(d => d.Name));
        Assert.True(list!.Single(d => d.Name == "ноутбук").Current);

        Assert.Equal(HttpStatusCode.NoContent, (await laptop.DeleteAsync($"/rynda/api/auth/devices/{phoneLogin.DeviceId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync("/rynda/api/me", Ct)).StatusCode);
        Assert.Equal((HttpStatusCode.NotFound, "device_not_found"),
            await Problem(await laptop.DeleteAsync($"/rynda/api/auth/devices/{phoneLogin.DeviceId}", Ct)));
    }

    /* Перебор: после 10 неверных паролей вход закрыт — и для верного тоже, с подсказкой, сколько ждать */
    [Fact]
    public async Task Brute_force_is_throttled()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var http = api.Anonymous();
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Login(http, $"не-тот-пароль-{i}")).StatusCode);
        var r = await Login(http, Perm);
        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_attempts"), await Problem(r));
        Assert.True(int.Parse(r.Headers.GetValues("Retry-After").Single()) > 0);
    }

    /* В базе нет ни токена, ни пароля в открытом виде */
    [Fact]
    public async Task Secrets_are_stored_only_as_hashes()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (_, login) = await api.LoginAsync(Perm);
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var device = await db.Devices.SingleAsync(Ct);
        Assert.Equal(DeviceTokens.Hash(login.Token), device.TokenHash);
        var stored = (await db.AuthSecrets.SingleAsync(s => s.Key == PasswordStore.Key, Ct)).Value;
        Assert.DoesNotContain(Perm, stored);
        Assert.Contains("$argon2id$", stored);
        Assert.Empty(await db.Settings.ToListAsync(Ct));   // в общих настройках (GET /settings, #23) пароля нет
    }

    /* База пропала (dorm, PostgreSQL перезапускается) — 503 «попробуйте позже», а не 401: приложение не должно решить,
       что вход больше не действует */
    [Fact]
    public async Task Database_down_is_503_not_401()
    {
        await using var api = await ApiFactory.StartAsync();
        await api.SetPasswordAsync(Perm, temporary: false);
        var (http, _) = await api.LoginAsync(Perm);
        await TestPostgres.DropDatabaseAsync(api.Connection);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "db_unavailable"), await Problem(await http.GetAsync("/rynda/api/me", Ct)));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/rynda/api/health", Ct)).StatusCode);
    }
}

public class PasswordHasherTests
{
    static readonly PasswordHasher Hasher = new(Microsoft.Extensions.Options.Options.Create(
        new Argon2Options { MemoryKiB = 1024, Iterations = 1 }));

    [Fact]
    public async Task Hash_verifies_only_the_same_password()
    {
        var h = await Hasher.HashAsync("пароль-владельца", TestContext.Current.CancellationToken);
        Assert.StartsWith("$argon2id$v=19$m=1024,t=1,p=1$", h);
        Assert.True(await Hasher.VerifyAsync("пароль-владельца", h, TestContext.Current.CancellationToken));
        Assert.False(await Hasher.VerifyAsync("пароль-владельцА", h, TestContext.Current.CancellationToken));
        Assert.NotEqual(h, await Hasher.HashAsync("пароль-владельца", TestContext.Current.CancellationToken));   // соль своя у каждого хеша
    }

    /* Испорченная запись в базе — «не пускать», а не исключение и 500 */
    [Theory]
    [InlineData("")]
    [InlineData("plain")]
    [InlineData("$argon2i$v=19$m=1024,t=1,p=1$AAAA$AAAA")]
    [InlineData("$argon2id$v=19$m=0,t=1,p=1$AAAA$AAAA")]
    [InlineData("$argon2id$v=19$m=1024,t=1,p=1$!!!$AAAA")]
    [InlineData("$argon2id$v=19$m=4000000,t=1,p=1$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // память — не съесть
    public async Task Broken_hash_never_verifies(string phc) =>
        Assert.False(await Hasher.VerifyAsync("x", phc, TestContext.Current.CancellationToken));

    [Fact]
    public void Tokens_are_long_random_and_recognizable()
    {
        var a = DeviceTokens.New();
        Assert.True(DeviceTokens.LooksValid(a));
        Assert.NotEqual(a, DeviceTokens.New());
        Assert.False(DeviceTokens.LooksValid("rynda_short"));
        Assert.False(DeviceTokens.LooksValid(a.Replace("rynda_", "other_")));
    }
}
