using System.Runtime.Versioning;
using System.Text.Json;
using Rynda.Core;

namespace Rynda.Api.Setup;

/* Служба rynda-server: запуск, команды от её имени, код подключения */
[SupportedOSPlatform("linux")]
public sealed class Service(Machine machine)
{
    public const string Unit = "rynda-server";
    public const int LocalPort = 8791;
    public static readonly string Local = $"http://127.0.0.1:{LocalPort}";

    /* С какими настройками выполнять команды: мастер сначала пробует черновик */
    public string Config { get; set; } = ServerConfig.Path;

    /* Команда от имени службы: её настройки, её права, её вход в базу */
    public Task<Ran> CommandAsync(params string[] args) =>
        machine.RunAsync("runuser", ["-u", "rynda", "--", "env", "RYNDA_CONFIG=" + Config, Environment.ProcessPath!, .. args]);

    public async Task<SetupCheck> CheckAsync()
    {
        var r = await CommandAsync("check");
        try { return JsonSerializer.Deserialize<SetupCheck>(r.Out, JsonSerializerOptions.Web)!; }
        catch (JsonException) { return new SetupCheck(r.Why, null, null); }
    }

    public static async Task<bool> AnswersAsync() => await Machine.GetAsync(Local + "/rynda/api/health", seconds: 2) is { Status: 200 };

    public async Task<bool> StartAsync(int seconds = 60)
    {
        await machine.ServiceAsync("enable", "--quiet", Unit);
        await machine.ServiceAsync("restart", Unit);
        return await WaitAsync(seconds);
    }

    public async Task<bool> WaitAsync(int seconds)
    {
        for (var until = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < until; await Task.Delay(500))
        {
            if (await AnswersAsync()) return true;
            if ((await machine.ServiceAsync("is-failed", "--quiet", Unit)).Ok) return false;
        }
        return false;
    }

    /* Почему служба не поднялась: последние строки её журнала */
    public async Task<string> JournalAsync() => (await machine.RunAsync("journalctl", ["-u", Unit, "-n", "15", "--no-pager", "-o", "cat"])).Out.TrimEnd();

    public async Task<int> PrintCodeAsync(Ui ui)
    {
        var config = ServerConfig.Load();
        if (config.Address is not { } address) throw new SetupStopped(Tr("Rynda ещё не настроена. Запустите sudo rynda-setup"));
        if (!await AnswersAsync()) throw new SetupStopped(Tr($"Служба {Unit} не отвечает. Посмотрите её журнал: journalctl -u {Unit}"));
        var made = await CommandAsync("pairing-code");
        if (!made.Ok) throw new SetupStopped(Tr("Код не получился: ") + made.Why);
        var code = new ConnectCode(address, made.Out.Trim(), config.OwnCertificate ? Certificates.Pin() : null);
        ui.Line(Tr("Откройте Rynda на телефоне или компьютере и введите код. Он действует 15 минут:"));
        ui.Line();
        if (!Console.IsOutputRedirected) ui.Line(QrText.Draw(code.Link));
        ui.Strong("  " + code.Text);
        ui.Line();
        ui.Note(Tr("Ещё одно устройство подключит новый код: sudo rynda-setup code"));
        return 0;
    }

    public async Task<int> PasswordAsync(Ui ui)
    {
        var r = await CommandAsync("set-temporary-password");
        if (!r.Ok) throw new SetupStopped(r.Why);
        ui.Line(r.Out.TrimEnd());
        return 0;
    }

    public async Task<int> PrintCheckAsync(Ui ui)
    {
        var config = ServerConfig.Load();
        if (!ServerConfig.Exists) throw new SetupStopped(Tr("Rynda ещё не настроена. Запустите sudo rynda-setup"));
        var good = true;
        void Say(bool ok, string yes, string no) { if (ok) ui.Ok(yes); else { ui.Bad(no); good = false; } }
        Say(await AnswersAsync(), Tr($"Служба {Unit} работает, версия {AppInfo.Version}"), Tr($"Служба {Unit} не отвечает: journalctl -u {Unit}"));
        var check = await CheckAsync();
        Say(check.Database is null, Tr("База Rynda отвечает"), check.Database ?? "");
        if (check.Prometheus is { } p) Say(p.Problem is null, Tr($"Prometheus отвечает, серверов: {p.Servers}, сайтов: {p.Sites}"), "Prometheus: " + p.Problem);
        if (check.Alertmanager is { } a) Say(a.Problem is null, Tr("Alertmanager отвечает"), "Alertmanager: " + a.Problem);
        if (check.Push is { } push)
            Say(check.PushProblem is null, push switch { "direct" => Tr("Уведомления на телефон: через свой Firebase"), "relay" => Tr("Уведомления на телефон: через сервис Rynda"), _ => Tr("Уведомления на телефон: только пока приложение открыто") }, Tr("Уведомления на телефон: ") + check.PushProblem);
        if (config.Address is { } address)
            Say(await Machine.GetAsync($"https://{address}/rynda/api/health", anyCertificate: config.OwnCertificate, seconds: 10) is { Status: 200 },
                Tr($"Адрес {address} открывается"), Tr($"Адрес {address} с этого сервера не открывается"));
        return good ? 0 : 1;
    }
}
