using System.Text.RegularExpressions;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Код сервера — одна проверка у API и клиентов */
public class ServerCodesTests
{
    [Theory]
    [InlineData("spb", true)]
    [InlineData("vps-2_a", true)]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("SPB", false)]
    [InlineData("web.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("web..1", false)]
    [InlineData("..", false)]
    [InlineData(".web", false)]
    [InlineData("web.", false)]
    [InlineData("../web", false)]
    [InlineData("spb\n", false)]
    [InlineData("10.0.0.1:9100", false)]
    [InlineData("spb\"} or vector(1)", false)]
    public void Format(string? code, bool valid) => Assert.Equal(valid, Rynda.Core.ServerCodes.IsValid(code));

    [Theory]
    [InlineData("192.168.1.10:9100", "192.168.1.10")]
    [InlineData("Web-1.Example.org:9100", "web-1.example.org")]
    [InlineData("http://web.example.org:8080/metrics", "web.example.org")]
    [InlineData("[fe80::1]:9100", "fe80--1")]
    [InlineData("localhost", "localhost")]
    [InlineData("../../etc/passwd", null)]
    [InlineData("", null)]
    [InlineData("::", null)]
    public void From_address(string raw, string? code) => Assert.Equal(code, Rynda.Core.ServerCodes.From(raw));

    [Fact]
    public void Long_names_with_the_same_beginning_stay_different()
    {
        var a = Rynda.Core.ServerCodes.From(new string('a', 60) + ".prod-a.example.org:9100");
        var b = Rynda.Core.ServerCodes.From(new string('a', 60) + ".prod-b.example.org:9100");
        Assert.NotEqual(a, b);
        Assert.All([a, b], code => Assert.True(Rynda.Core.ServerCodes.IsValid(code)));
    }
}

public class BasicsTests
{
    /* Версия должна быть той, что в Directory.Build.props, а не правдоподобной заглушкой: из неё живут
       «О программе» и rynda --version. Сравниваем с самим файлом — иначе тест пропустил бы и «0.0.0» */
    [Fact]
    public void AppInfo_version_is_the_one_from_build_props()
    {
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"));
        var expected = Regex.Match(props, @"<Version>([^<]+)</Version>").Groups[1].Value;
        Assert.NotEqual("", expected);
        Assert.Equal("Rynda", AppInfo.Name);
        Assert.Equal(expected, AppInfo.Version);
    }

    /* Своего сервера в программе нет: пока адрес не задан, обращаться не к кому */
    [Fact]
    public void Client_has_no_default_server()
    {
        Assert.False(new ClientOptions().IsSet);
        Assert.EndsWith(".invalid", new ClientOptions().ApiBase.Host);
        Assert.True(new ClientOptions { ApiBase = new Uri("https://rynda.test/rynda/api/") }.IsSet);
    }

    [Theory]
    [InlineData("rynda.test", "https://rynda.test/rynda/api/")]
    [InlineData(" https://rynda.test/ ", "https://rynda.test/rynda/api/")]
    [InlineData("rynda.test:8443", "https://rynda.test:8443/rynda/api/")]
    [InlineData("localhost:5089", "http://localhost:5089/rynda/api/")]
    [InlineData("https://rynda.test/rynda/api", "https://rynda.test/rynda/api/")]
    [InlineData("rynda.test/rynda", "https://rynda.test/rynda/api/")]
    public void Typed_address_becomes_api_address(string typed, string api) =>
        Assert.Equal(api, ServerAddress.Candidates(typed)[0].ToString());

    [Theory]
    [InlineData("")]
    [InlineData("мой сервер")]
    [InlineData("http://rynda.test")]
    [InlineData("https://user:secret@rynda.test")]
    public void Bad_typed_address_is_refused(string typed)
    {
        var e = Assert.Throws<ArgumentException>(() => ServerAddress.Candidates(typed));
        Assert.DoesNotContain("secret", e.Message);
    }

    sealed class Site(Func<Uri, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(answer(r.RequestUri!));
    }

    static HttpResponseMessage Json(string body, int status = 200) =>
        new((System.Net.HttpStatusCode)status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    /* Пароль уйдёт только туда, где отвечает Rynda */
    [Fact]
    public async Task Server_is_checked_before_the_password_is_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("https://a.test/rynda/api/", (await ServerAddress.FindAsync("a.test", new Site(u =>
            u.AbsolutePath == "/rynda/api/health" ? Json("""{"status":"ok"}""") : Json("{}", 404)), ct: ct)).Api.AbsoluteUri);
        Assert.Equal("https://a.test/mon/", (await ServerAddress.FindAsync("a.test/mon", new Site(u =>
            u.AbsolutePath == "/mon/health" ? Json("""{"status":"ok"}""") : Json("{}", 404)), ct: ct)).Api.AbsoluteUri);

        async Task<string> Problem(Func<Uri, HttpResponseMessage> answer) =>
            (await Assert.ThrowsAsync<ApiUnavailableException>(() => ServerAddress.FindAsync("a.test", new Site(answer), ct: ct))).Message;
        Assert.Contains("не Rynda", await Problem(_ => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("<html>") }));
        Assert.Contains("не Rynda", await Problem(_ => Json("[1]")));
        Assert.Contains("сейчас не работает", await Problem(_ => Json("{}", 502)));
        Assert.Contains("не отвечает", await Problem(_ => throw new HttpRequestException("refused")));
    }

    /* Адрес из настроек или --api без «/» в конце дополняется: иначе относительные пути склеились бы мимо /rynda/api */
    [Fact]
    public void Client_api_without_trailing_slash_is_normalized()
    {
        var options = new ClientOptions { ApiBase = new Uri("http://127.0.0.1:5089/rynda/api") };
        Assert.Equal("http://127.0.0.1:5089/rynda/api/", options.ApiBase.ToString());
        Assert.Equal("http://127.0.0.1:5089/rynda/api/health", new Uri(options.ApiBase, "health").ToString());
    }

    /* http — только для своего компьютера: на чужой хост токен устройства ушёл бы открытым текстом */
    [Theory]
    [InlineData("http://panel.deev.su/rynda/api/")]
    [InlineData("ftp://panel.deev.su/rynda/api/")]
    [InlineData("http://localhost.evil.example/rynda/api/")]   // «localhost» в имени — ещё не свой компьютер
    [InlineData("https://user:pass@panel.deev.su/rynda/api/")]  // логин и пароль в адресе попали бы на экран
    [InlineData("https://panel.deev.su/rynda/api/?x=1")]
    [InlineData("https://panel.deev.su/rynda/api/#top")]
    [InlineData("https://panel.deev.su/rynda/api?")]            // пустые «?» и «#» тоже ломают склейку путей
    [InlineData("https://panel.deev.su/rynda/api#")]
    public void Client_rejects_unsafe_or_broken_api(string address) =>
        Assert.Throws<ArgumentException>(() => new ClientOptions { ApiBase = new Uri(address) });

    /* Свой компьютер — можно и по http: разработка с локальным API */
    [Theory]
    [InlineData("http://localhost:5089/rynda/api", "http://localhost:5089/rynda/api/")]
    [InlineData("http://[::1]:5089/rynda/api/", "http://[::1]:5089/rynda/api/")]
    public void Client_allows_http_on_loopback(string address, string expected) =>
        Assert.Equal(expected, new ClientOptions { ApiBase = new Uri(address) }.ApiBase.ToString());

    /* Сообщение об адресе с паролем не повторяет сам адрес — иначе пароль попал бы в текст ошибки на экране */
    [Theory]
    [InlineData("https://user:secret@h/rynda/api/")]
    [InlineData("http://user:secret@panel.deev.su/rynda/api/")]   // и когда сначала не устроила бы схема
    [InlineData("ftp://user:secret@h/rynda/api/")]
    [InlineData("https://h/rynda/api/?token=secret")]
    [InlineData("http://h/rynda/api/#secret")]
    public void Address_errors_do_not_echo_secrets(string address)
    {
        var e = Assert.Throws<ArgumentException>(() => new ClientOptions { ApiBase = new Uri(address) });
        Assert.DoesNotContain("secret", e.Message);
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Rynda.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Не найден корень репозитория (Rynda.slnx)");
    }
}
