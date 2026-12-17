using System.Security.Cryptography.X509Certificates;
using Rynda.Api.Setup;
using Rynda.Api.Watches;
using Rynda.Core;

namespace Rynda.Tests;

/* Куски мастера, которые проверяются без сервера. Сам мастер на чистых системах гоняет packaging/server/test.sh */
public sealed class SetupTests
{
    [Fact]
    public void Config_keeps_what_the_owner_added()
    {
        var c = ServerConfig.Parse("""{"Names":{"Services":{"shop":"Лавка"}},"Kestrel":{"Endpoints":{"Own":{"Url":"https://*:8790"}}}}""");
        Assert.True(c.OwnCertificate);
        c["ConnectionStrings:Rynda"] = "Host=db;Password=a\"b\\c";
        c["Kestrel:Endpoints:Own"] = null;
        c["Нет:Такого:Ключа"] = null;
        c.OwnPrometheus = true;
        var back = ServerConfig.Parse(c.ToString());
        Assert.Equal(("Лавка", "Host=db;Password=a\"b\\c", null), (back["Names:Services:shop"], back["ConnectionStrings:Rynda"], back["Kestrel:Endpoints:Own:Url"]));
        Assert.True(back.OwnPrometheus);
        Assert.False(back.OwnCertificate);
        Assert.DoesNotContain("Нет", c.ToString());
        Assert.Contains("Лавка", c.ToString());   // по-русски, а не \u041b
    }

    /* Адрес сервера сменился - сертификат новый, а отпечаток прежний: подключённые устройства не отваливаются */
    [Fact]
    public void Certificate_is_reissued_with_the_same_key()
    {
        var now = DateTimeOffset.UtcNow;
        var (key, first) = Certificates.Issue("192.168.1.5", null, now);
        var (_, second) = Certificates.Issue("home.lan", key, now);
        using var a = X509Certificate2.CreateFromPem(first, key);
        using var b = X509Certificate2.CreateFromPem(second, key);
        Assert.True(a.MatchesHostname("192.168.1.5"));
        Assert.True(b.MatchesHostname("home.lan"));
        Assert.True(a.NotAfter > DateTime.Now.AddYears(19));
        Assert.Equal(ConnectCode.PinOf(a), ConnectCode.PinOf(b));
        using var other = X509Certificate2.CreateFromPem(Certificates.Issue("192.168.1.5", null, now).Certificate);
        Assert.NotEqual(ConnectCode.PinOf(a), ConnectCode.PinOf(other));
    }

    [Fact]
    public void Job_for_prometheus_is_valid_yaml()
    {
        static YamlDotNet.RepresentationModel.YamlNode Job(string text)
        {
            var yaml = new YamlDotNet.RepresentationModel.YamlStream();
            yaml.Load(new StringReader("scrape_configs:\n" + text));
            return yaml.Documents[0].RootNode["scrape_configs"][0];
        }
        var near = Job(PrometheusAccess.Job("http://127.0.0.1:8791", "t0ken"));
        Assert.Equal("Bearer", near["http_sd_configs"][0]["authorization"]["type"].ToString());   // Prometheus до 2.50 сам его не подставляет
        Assert.Equal("http://127.0.0.1:8791" + WatchEndpoints.TargetsPath, near["http_sd_configs"][0]["url"].ToString());
        var far = Job(PrometheusAccess.Job("https://192.168.1.5:8790", "t0ken", "/etc/prometheus/rynda.crt"));
        Assert.Equal("/etc/prometheus/rynda.crt", far["tls_config"]["ca_file"].ToString());
        Assert.Equal("/etc/prometheus/rynda.crt", far["http_sd_configs"][0]["tls_config"]["ca_file"].ToString());
        Assert.Equal("rynda", Job(Wizard.PrometheusYml("t0ken")[(Wizard.PrometheusYml("t0ken").IndexOf("scrape_configs:", StringComparison.Ordinal) + 16)..].Split("  - job_name: prometheus")[1].Split('\n', 4)[3])["job_name"].ToString());
    }

    /* Токен не уходит по открытому каналу, а адрес без схемы сначала пробуется по https */
    [Fact]
    public void Tokens_travel_only_over_https()
    {
        Assert.Equal(["https://prom.lan:9090/", "http://prom.lan:9090/"], Wizard.Urls("prom.lan:9090"));
        Assert.Equal(["http://prom.lan/x/"], Wizard.Urls("http://prom.lan/x"));
        Assert.Empty(Wizard.Urls(""));
        Assert.Empty(Wizard.Urls("ftp://prom.lan"));
        Assert.True(Wizard.MayCarryToken("https://prom.lan/") && Wizard.MayCarryToken("http://127.0.0.1:9090/"));
        Assert.False(Wizard.MayCarryToken("http://prom.lan/"));
    }

    /* pg_dump и psql проверяют сервер так же строго, как служба */
    [Fact]
    public void Backup_keeps_the_protection_of_the_connection()
    {
        var env = Upgrade.Env(new("Host=db;Username=rynda;Password=p;SSL Mode=VerifyFull"));
        Assert.Equal(("verify-full", "/etc/ssl/certs/ca-certificates.crt", "p"), (env["PGSSLMODE"], env["PGSSLROOTCERT"], env["PGPASSWORD"]));
        Assert.Equal("/x.crt", Upgrade.Env(new("Host=db;SSL Mode=VerifyCA;Root Certificate=/x.crt"))["PGSSLROOTCERT"]);
        Assert.Equal("prefer", Upgrade.Env(new("Host=/var/run/postgresql"))["PGSSLMODE"]);
    }

    [Fact]
    public void Questions_have_defaults_and_end_of_input_stops_the_wizard()
    {
        var output = new StringWriter();
        var ui = new Ui(new StringReader("что\nН\n\n\nrynda.example.org\n"), output, color: false);
        Assert.False(ui.Confirm("Поставить?"));
        Assert.Contains("Ответьте", output.ToString());
        Assert.True(ui.Confirm("Поставить?"));
        Assert.Equal("5432", ui.Ask("Порт", "5432"));
        Assert.Equal("rynda.example.org", ui.Ask("Домен"));
        Assert.Contains("sudo rynda-setup", Assert.Throws<SetupStopped>(() => ui.Ask("Ещё")).Message);
        Assert.DoesNotContain("\e", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Qr_is_black_on_white_with_a_border()
    {
        var lines = QrText.Draw(new ConnectCode("192.168.1.5:8790", "4K7M92X0", "0123456789ABCDEF").Link).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.InRange(lines.Length, 14, 24);
        Assert.All(lines, l => Assert.StartsWith("\e[30;107m  ", l));
        Assert.All(lines, l => Assert.EndsWith("  \e[0m", l));
    }
}
