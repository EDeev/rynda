using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Rynda.Tests;

public sealed class ApiTests(WebApplicationFactory<Rynda.Api.Data.RyndaDb> factory) : IClassFixture<WebApplicationFactory<Rynda.Api.Data.RyndaDb>>
{
    readonly HttpClient http = factory.CreateClient();

    /* /health — открыт без входа (для Prometheus и клиента) и не раскрывает версию анонимно */
    [Fact]
    public async Task Health_is_open_and_says_only_ok()
    {
        var r = await http.GetAsync("/rynda/api/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<Dictionary<string, string>>(TestContext.Current.CancellationToken);
        Assert.Equal(new Dictionary<string, string> { ["status"] = "ok" }, body);
    }

    /* Открытый адрес остаётся открытым и с мусорным заголовком входа: плохой токен не должен превращать /health в 401 */
    [Fact]
    public async Task Health_ignores_bad_authorization_header()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/rynda/api/health");
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer мусор");
        var r = await http.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    /* Закрыто всё, кроме явно открытого: без входа — 401, а не данные */
    [Fact]
    public async Task Everything_else_requires_sign_in()
    {
        var r = await http.GetAsync("/rynda/api/me", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    /* Заголовок «Bearer что-угодно», пустой или чужая схема входа — не токен Rynda: 401 без обращения к базе */
    [Theory]
    [InlineData("Bearer anything")]
    [InlineData("Bearer ")]
    [InlineData("Basic ZHNwYWNlOnBhc3M=")]
    public async Task Junk_authorization_is_rejected(string header)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/rynda/api/me");
        req.Headers.TryAddWithoutValidation("Authorization", header);
        var r = await http.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    /* API живёт только под /rynda/api — /api/… принадлежит самой панели (/api/hub, /api/alerts). Вне своего пути API
       ничего не отдаёт: 401 (правило «закрыто всё» действует и там, где адресов нет, — по ответу не понять, что есть) */
    [Theory]
    [InlineData("/api/health")]
    [InlineData("/health")]
    [InlineData("/rynda/api/no-such-method")]   // и внутри своего пути неизвестное не отличить от закрытого
    public async Task Nothing_outside_rynda_path(string path)
    {
        var r = await http.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}
