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
    [InlineData("0123456789abcdef0123456789abcdef0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("SPB", false)]
    [InlineData("web.1", false)]
    [InlineData("spb\n", false)]
    [InlineData("10.0.0.1:9100", false)]
    [InlineData("spb\"} or vector(1)", false)]
    public void Format(string? code, bool valid) => Assert.Equal(valid, Rynda.Core.ServerCodes.IsValid(code));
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

    /* Адрес по умолчанию — путь Rynda под panel.deev.su, а не /api/ самой панели (там /api/hub и /api/alerts) */
    [Fact]
    public void Client_default_api_is_rynda_path_on_panel() =>
        Assert.Equal("https://panel.deev.su/rynda/api/", new ClientOptions().ApiBase.ToString());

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
