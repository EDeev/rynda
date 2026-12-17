using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Rynda.Api.Watches;

namespace Rynda.Api.Setup;

/* Мастер установки: база, графики, адрес. Каждый ответ сразу проверяется. Своё, что уже есть на сервере, используется и не
   меняется; недостающее ставится из пакетов системы. Повторный запуск начинает с прежних ответов */
[SupportedOSPlatform("linux")]
public sealed partial class Wizard(Machine machine, Service service, Ui ui)
{
    const int Steps = 4, OwnPort = 8790;
    const string Sockets = "/var/run/postgresql", PromDir = "/etc/prometheus";
    static string Rules => $"/usr/share/rynda-server/rynda-rules{(IsEnglish ? ".en" : "")}.yml";
    readonly ServerConfig config = ServerConfig.LoadDraft();

    public async Task<int> RunAsync(string? lang)
    {
        /* Язык спрашивается один раз; на нём же служба пишет уведомления и готовые правила алертов */
        config.Language = lang is not null ? Known(lang) : config.Language ?? (ui.Ask("Язык / Language: 1 - Русский, 2 - English", "1").Trim() is "2" or "en" or "English" ? English : Russian);   /* ru */
        Use(config.Language);
        if (!Directory.Exists("/run/systemd/system")) throw new SetupStopped(Tr("Rynda работает службой systemd, а здесь её нет. Поставьте на обычный сервер с Debian или Ubuntu."));
        if (Machine.IsBusy(Service.LocalPort) && !await machine.ActiveAsync(Service.Unit))
            throw new SetupStopped(Tr($"Порт {Service.LocalPort} занят другой программой, а он нужен Rynda. Посмотрите, кем: ss -ltnp 'sport = :{Service.LocalPort}'"));
        config["Kestrel:Endpoints:Local:Url"] = Service.Local;
        config["Secrets:KeyFile"] = "/var/lib/rynda/secret.key";

        ui.Step(1, Steps, Tr("База для самой Rynda"));
        await DatabaseAsync();
        ui.Step(2, Steps, Tr("Графики и оповещения"));
        var theirs = await PrometheusAsync();
        await ApplyAsync();
        if (config.OwnPrometheus) await OwnPrometheusAsync();
        ui.Step(3, Steps, Tr("Адрес для приложения"));
        await AddressAsync();
        if (theirs) await ConnectPrometheusAsync();
        ui.Step(4, Steps, Tr("Уведомления на телефон"));
        await PushAsync();

        ui.Line();
        ui.Ok(Tr("Готово."));
        return await service.PrintCodeAsync(ui);
    }

    // ---------- 1. база ----------

    async Task DatabaseAsync()
    {
        if (config["ConnectionStrings:Rynda"] is not null && await service.CheckAsync() is { Database: null })
        {
            ui.Ok(Tr("База уже настроена и отвечает"));
            return;
        }
        var ports = LocalPostgres();
        if (ports.Count == 0)
        {
            if (Machine.IsBusy(5432)) ui.Note(Tr("На порту 5432 что-то отвечает, но это не PostgreSQL из пакетов системы. Её можно указать адресом."));
            if (!ui.Confirm(Tr("PostgreSQL не найдена. Поставить её из пакетов системы?"))) { await RemoteDatabaseAsync(); return; }
            ui.Note(Tr("Ставлю, это займёт пару минут"));
            Must(await machine.InstallAsync("postgresql"), Tr("PostgreSQL не поставилась"));
            for (var i = 0; i < 30 && (ports = LocalPostgres()).Count == 0; i++) await Task.Delay(1000);
            if (ports.Count == 0) throw new SetupStopped(Tr("PostgreSQL поставлена, но не запустилась: systemctl status postgresql"));
        }
        else
        {
            var found = new List<string>();
            foreach (var p in ports) found.Add($"PostgreSQL {(await Psql(p, "SHOW server_version")).Out.Split(' ', '\n')[0]}" + (ports.Count > 1 ? Tr($" на порту {p}") : ""));
            if (!ui.Confirm(Tr($"На сервере найдена {string.Join(", ", found)}. Использовать её?"))) { await RemoteDatabaseAsync(); return; }
            if (ports.Count > 1) ports = [int.TryParse(ui.Ask(Tr("На каком порту та, что нужна"), ports[0].ToString()), out var chosen) && ports.Contains(chosen) ? chosen : ports[0]];
        }
        await LocalDatabaseAsync(ports[0]);
    }

    static List<int> LocalPostgres() => Directory.Exists(Sockets)
        ? Directory.GetFileSystemEntries(Sockets, ".s.PGSQL.*").Select(f => f.Split('.')[^1]).Where(x => x != "lock").Select(x => int.TryParse(x, out var n) ? n : 0).Where(n => n > 0).Order().ToList() : [];

    Task<Ran> Psql(int port, string sql, string database = "postgres") =>
        machine.RunAsync("runuser", ["-u", "postgres", "--", "psql", "-p", port.ToString(), "-d", database, "-tAqX", "-v", "ON_ERROR_STOP=1"], sql + "\n");

    async Task LocalDatabaseAsync(int port)
    {
        var owner = Must(await Psql(port, "SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = 'rynda'"), Tr("PostgreSQL не отвечает")).Out.Trim();
        if (owner is not ("" or "rynda")) throw new SetupStopped(Tr($"База rynda уже есть, и её владелец {owner}. Переименуйте её или укажите другую: ответьте \"н\" на вопрос о найденной PostgreSQL."));
        /* Знаки только простые: пароль уходит в запрос и в строку подключения без экранирования. Через сокет служба входит и без
           него (peer), пароль нужен там, где этот вход отключён */
        var password = RandomNumberGenerator.GetString("abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789", 32);
        var exists = (await Psql(port, "SELECT 1 FROM pg_roles WHERE rolname = 'rynda'")).Out.Trim() == "1";
        Must(await Psql(port, $"{(exists ? "ALTER" : "CREATE")} ROLE rynda LOGIN PASSWORD '{password}'"), Tr("Пользователь базы не создался"));
        if (owner == "") Must(await Psql(port, "CREATE DATABASE rynda OWNER rynda ENCODING 'UTF8' TEMPLATE template0"), Tr("База не создалась"));
        config["ConnectionStrings:Rynda"] = new NpgsqlConnectionStringBuilder { Host = Sockets, Port = port, Database = "rynda", Username = "rynda", Password = password }.ConnectionString;
        await DraftAsync();
        if ((await service.CheckAsync()).Database is { } problem) throw new SetupStopped(Tr("База создана, но войти в неё не вышло. ") + problem);
        ui.Ok(owner == "" ? Tr("Создана отдельная база rynda, остальные базы не тронуты") : Tr("База rynda уже была, её данные сохранены"));
    }

    async Task RemoteDatabaseAsync()
    {
        ui.Line(Tr("Создайте на том сервере пользователя и пустую базу:"));
        ui.Block(Tr("CREATE ROLE rynda LOGIN PASSWORD 'свой пароль';\nCREATE DATABASE rynda OWNER rynda;"));
        while (true)
        {
            var address = ui.Ask(Tr("Адрес базы, например db.lan или db.lan:5432"));
            if (address.Length == 0) throw new SetupStopped(Tr("Без базы Rynda не работает."));
            var parts = address.Split(':');
            var port = parts.Length > 1 && int.TryParse(parts[^1], out var p) ? p : 5432;
            var b = new NpgsqlConnectionStringBuilder
            {
                Host = parts.Length > 1 ? address[..address.LastIndexOf(':')].Trim('[', ']') : address, Port = port, Database = ui.Ask(Tr("Имя базы"), "rynda"),
                Username = ui.Ask(Tr("Пользователь"), "rynda"), Password = ui.Secret(Tr("Пароль")), Timeout = 10,
            };
            /* Сначала с проверкой сертификата. Слабее - только с согласия: посредник мог бы выдать себя за базу и выпросить пароль */
            var check = new SetupCheck(null, null, null);
            foreach (var (mode, question) in new[]
            {
                (SslMode.VerifyFull, null),
                (SslMode.Require, Tr("Сертификату базы система не доверяет. Подключаться с шифрованием, но без проверки? В своей сети это обычно, через интернет опасно")),
                (SslMode.Disable, Tr("База не шифрует соединение: пароль и данные пойдут открытым текстом. Подключаться так?")),
            })
            {
                if (mode == SslMode.Require && check.Tls != DatabaseTlsProblem.Untrusted || mode == SslMode.Disable && check.Tls != DatabaseTlsProblem.Off) continue;
                if (question is not null && !ui.Confirm(question, byDefault: false)) break;
                b.SslMode = mode;
                config["ConnectionStrings:Rynda"] = b.ConnectionString;
                await DraftAsync();
                check = await service.CheckAsync();
                if (check.Database is null) { ui.Ok(Tr("Подключился, база подходит")); return; }
            }
            ui.Bad(check.Database!);
            if (!ui.Confirm(Tr("Попробовать ещё раз?"))) throw new SetupStopped(Tr("Без базы Rynda не работает. Продолжить позже: sudo rynda-setup"));
        }
    }

    // ---------- 2. Prometheus ----------

    /* true - Prometheus чужой: ему ещё нужно показать блок для prometheus.yml */
    async Task<bool> PrometheusAsync()
    {
        if (config.OwnPrometheus && await machine.InstalledAsync("prometheus"))
        {
            ui.Ok(Tr("Prometheus поставлен вместе с Rynda"));
            return false;
        }
        const string local = "http://127.0.0.1:9090/";
        var known = config["Prometheus:Url"];
        if (known is not null && known != local && (config["Prometheus:Token"] is null || MayCarryToken(known)) && await IsPrometheusAsync(known, config["Prometheus:Token"]) is null)
        {
            ui.Ok(Tr($"Prometheus по адресу {known} отвечает"));
            await AlertmanagerAsync(new UriBuilder(known) { Port = 9093, Path = "/" }.Uri.AbsoluteUri);
            return true;
        }
        if (await IsPrometheusAsync(local, null) is null)
        {
            if (ui.Confirm(Tr("Найден Prometheus на 127.0.0.1:9090. Использовать его?")))
            {
                config["Prometheus:Url"] = local;
                config["Prometheus:Token"] = null;
                ui.Ok(Tr("Подключился, второй ставить не буду"));
                await AlertmanagerAsync(LocalAlertmanager, mayInstall: true);
                return true;
            }
        }
        else if (!ui.Confirm(Tr("На этом сервере Prometheus нет. Он есть на другом?"), byDefault: false))
        {
            if (await machine.InstalledAsync("prometheus") || Machine.IsBusy(9090))
                throw new SetupStopped(Tr("Prometheus на этом сервере стоит, но на 127.0.0.1:9090 не отвечает. Запустите его (systemctl status prometheus) и повторите: sudo rynda-setup"));
            if (!ui.Confirm(Tr("Поставить Prometheus и Alertmanager из пакетов системы?"))) throw new SetupStopped(Tr("Без Prometheus Rynda нечего показывать. Продолжить позже: sudo rynda-setup"));
            /* Что уже стоит, кем-то настроено: берём как есть. Свои настройки пишутся только тому, что ставим сейчас */
            var (hasAlerts, hasNode) = (await machine.InstalledAsync("prometheus-alertmanager") || Machine.IsBusy(9093), await machine.InstalledAsync("prometheus-node-exporter") || Machine.IsBusy(9100));
            if (hasAlerts && await AlertmanagerProblemAsync(LocalAlertmanager, null) is { } problem)
                throw new SetupStopped(Tr($"Alertmanager на этом сервере уже есть, но подключиться к нему на 127.0.0.1:9093 не вышло. {problem} Запустите его и повторите: sudo rynda-setup"));
            ui.Note(Tr("Ставлю, это займёт пару минут"));
            Must(await machine.InstallAsync(["prometheus", .. hasAlerts ? Array.Empty<string>() : ["prometheus-alertmanager"], .. hasNode ? Array.Empty<string>() : ["prometheus-node-exporter"]]), Tr("Prometheus не поставился"));
            if (hasAlerts) ui.Ok(Tr("Alertmanager на этом сервере уже есть, его настройки не меняю"));
            (config.OwnPrometheus, config.OwnAlertmanager, config.OwnNode) = (true, !hasAlerts, !hasNode);
            (config["Prometheus:Url"], config["Prometheus:Token"]) = (local, null);
            (config["Alertmanager:Url"], config["Alertmanager:Token"]) = (LocalAlertmanager, null);
            return false;
        }
        await RemotePrometheusAsync();
        return true;
    }

    async Task RemotePrometheusAsync()
    {
        while (true)
        {
            var (url, problem, token) = (default(string), default(string), default(string));
            foreach (var candidate in Urls(ui.Ask(Tr("Адрес Prometheus, например https://prometheus.example.org"))))
                if (await IsPrometheusAsync(url = candidate, null) is var answer && ((problem = answer) is null || problem == NeedsLogin)) break;
            if (url is null) { ui.Bad(Tr("Нужен адрес с http или https.")); continue; }
            if (problem == NeedsLogin) problem = MayCarryToken(url) ? await IsPrometheusAsync(url, token = ui.Secret(Tr("Он просит вход. Токен (Bearer)"))) : NeedsHttps;
            if (problem is null)
            {
                (config["Prometheus:Url"], config["Prometheus:Token"]) = (url, token);
                ui.Ok(Tr("Подключился, второй ставить не буду"));
                await AlertmanagerAsync(new UriBuilder(url) { Port = 9093, Path = "/" }.Uri.AbsoluteUri);
                return;
            }
            ui.Bad(problem);
            if (!ui.Confirm(Tr("Попробовать ещё раз?"))) throw new SetupStopped(Tr("Без Prometheus Rynda нечего показывать. Продолжить позже: sudo rynda-setup"));
        }
    }

    const string LocalAlertmanager = "http://127.0.0.1:9093/";
    static string NeedsLogin => Tr("Не пустил: нужен токен.");

    static string NeedsHttps => Tr("Он просит вход, а по http токен увидит любой по дороге. Нужен адрес с https.");

    /* Токен - только по https или внутри этого сервера */
    internal static bool MayCarryToken(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.IsLoopback);

    /* Адрес набрали без схемы - сначала https */
    internal static IReadOnlyList<string> Urls(string typed) => (typed.Contains("://", StringComparison.Ordinal) ? [typed] : typed.Length == 0 ? Array.Empty<string>() : ["https://" + typed, "http://" + typed])
        .Select(t => Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0 ? u.AbsoluteUri.TrimEnd('/') + "/" : null).OfType<string>().ToList();

    static async Task<string?> IsPrometheusAsync(string url, string? token) => await Machine.GetAsync(url + "api/v1/status/buildinfo", token) switch
    {
        null => Tr("По этому адресу никто не отвечает."),
        { Status: 401 or 403 } => NeedsLogin,
        { Status: 200, Body: var b } when b.Contains("\"success\"", StringComparison.Ordinal) && b.Contains("version", StringComparison.Ordinal) => null,
        _ => Tr("По этому адресу отвечает не Prometheus."),
    };

    static async Task<string?> AlertmanagerProblemAsync(string url, string? token) => await Machine.GetAsync(url + "api/v2/status", token) switch
    {
        null => Tr("По этому адресу никто не отвечает."),
        { Status: 401 or 403 } => NeedsLogin,
        { Status: 200, Body: var b } when b.Contains("cluster", StringComparison.Ordinal) => null,
        _ => Tr("По этому адресу отвечает не Alertmanager."),
    };

    /* Без Alertmanager графики есть, а уведомлений нет: это допустимо, но сказать надо */
    async Task AlertmanagerAsync(string guess, bool mayInstall = false)
    {
        void Use(string url, string? token) => (config["Alertmanager:Url"], config["Alertmanager:Token"]) = (url, token);
        var known = config["Alertmanager:Url"];
        if (known is not null)
        {
            var token = config["Alertmanager:Token"];
            if ((token is null || MayCarryToken(known) ? await AlertmanagerProblemAsync(known.TrimEnd('/') + "/", token) : NeedsHttps) is not { } gone) { ui.Ok(Tr("Alertmanager отвечает")); return; }
            ui.Bad(Tr($"Alertmanager по адресу {known} не отвечает как раньше. {gone}"));
        }
        else if (await AlertmanagerProblemAsync(guess, null) is null) { Use(guess, null); ui.Ok(Tr("Alertmanager тоже найден")); return; }
        else if (mayInstall && !Machine.IsBusy(9093) && !await machine.InstalledAsync("prometheus-alertmanager") && ui.Confirm(Tr("Alertmanager не найден, а без него нет уведомлений. Поставить его из пакетов системы?")))
        {
            Must(await machine.InstallAsync("prometheus-alertmanager"), Tr("Alertmanager не поставился"));
            await OwnAlertmanagerAsync();
            config.OwnAlertmanager = true;
            Use(guess, null);
            ui.Ok(Tr("Alertmanager поставлен"));
            return;
        }
        while (ui.Ask(known is null ? Tr("Адрес Alertmanager (Enter, если его нет)") : Tr("Новый адрес Alertmanager (Enter, чтобы оставить прежний)")) is { Length: > 0 } typed)
        {
            var (url, problem, secret) = (default(string), default(string), default(string));
            foreach (var candidate in Urls(typed))
                if (await AlertmanagerProblemAsync(url = candidate, null) is var answer && ((problem = answer) is null || problem == NeedsLogin)) break;
            if (url is null) { ui.Bad(Tr("Нужен адрес с http или https.")); continue; }
            if (problem == NeedsLogin) problem = MayCarryToken(url) ? await AlertmanagerProblemAsync(url, secret = ui.Secret(Tr("Он просит вход. Токен (Bearer)"))) : NeedsHttps;
            if (problem is null) { Use(url, secret); ui.Ok(Tr("Alertmanager отвечает")); return; }
            ui.Bad(problem);
        }
        ui.Warn((known is null ? Tr("Без Alertmanager") : Tr("Пока Alertmanager не отвечает,")) + Tr(" не будет алертов и уведомлений, графики работают. Поправить можно позже: sudo rynda-setup"));
    }

    /* Настройки того, что только что поставили сами. Всё слушает только этот сервер */
    async Task OwnPrometheusAsync()
    {
        var token = Must(await service.CommandAsync("prometheus-token"), Tr("Токен для Prometheus не получился")).Out.Trim();
        Machine.KeepOriginal(PromDir + "/prometheus.yml");
        await machine.WriteAsync(PromDir + "/prometheus.yml", PrometheusYml(token), "root:prometheus", "640");
        await machine.WriteAsync("/etc/default/prometheus", Args("--web.listen-address=127.0.0.1:9090 --storage.tsdb.retention.time=30d --storage.tsdb.retention.size=2GB"), "root:root", "644");
        if (config.OwnNode)
        {
            await machine.WriteAsync("/etc/default/prometheus-node-exporter", Args("--web.listen-address=127.0.0.1:9100"), "root:root", "644");
            await RestartAsync("prometheus-node-exporter");
        }
        if (config.OwnAlertmanager) await OwnAlertmanagerAsync();
        Must(await machine.RunAsync("promtool", ["check", "config", PromDir + "/prometheus.yml"]), Tr("Настройки Prometheus не прошли проверку"));
        await RestartAsync("prometheus");
        for (var i = 0; i < 30 && await IsPrometheusAsync("http://127.0.0.1:9090/", null) is not null; i++) await Task.Delay(1000);
        ui.Ok(config.OwnAlertmanager ? Tr("Prometheus и Alertmanager поставлены и настроены") : Tr("Prometheus поставлен и настроен"));
        ui.Note(Tr("История хранится 30 дней, срок меняется в /etc/default/prometheus"));
        /* Чужой node_exporter мог быть настроен слушать только внешний адрес */
        string? node = null;
        for (var i = 0; i < 10 && node is null; i++)
        {
            foreach (var host in new[] { "127.0.0.1", Machine.OwnAddress() }.OfType<string>())
                if (node is null && await Machine.GetAsync($"http://{host}:9100/metrics") is { Status: 200, Body: var b } && b.Contains("node_cpu_seconds_total", StringComparison.Ordinal)) node = host + ":9100";
            if (node is null) await Task.Delay(1000);
        }
        if (node is null) { ui.Warn(Tr("node_exporter на этом сервере не отвечает, поэтому самого сервера в списке нет. Добавить его можно в приложении")); return; }
        var name = Environment.MachineName;
        var added = await service.CommandAsync("add-server", node, name.Length > 0 ? name : Tr("Этот сервер"));
        if (added.Ok) ui.Ok(Tr("Этот сервер уже в списке: процессор, память, диск"));
        else ui.Warn(Tr("Этот сервер в список не добавился: ") + added.Why);
    }

    async Task OwnAlertmanagerAsync()
    {
        Machine.KeepOriginal(PromDir + "/alertmanager.yml");
        await machine.WriteAsync(PromDir + "/alertmanager.yml", AlertmanagerYml, "root:prometheus", "640");
        await machine.WriteAsync("/etc/default/prometheus-alertmanager", Args("--web.listen-address=127.0.0.1:9093 --cluster.listen-address="), "root:root", "644");
        await RestartAsync("prometheus-alertmanager");
    }

    async Task RestartAsync(string unit)
    {
        await machine.ServiceAsync("enable", "--quiet", unit);
        Must(await machine.ServiceAsync("restart", unit), Tr($"Служба {unit} не запустилась"));
    }

    static string Args(string args) => Tr($"# Записано мастером rynda-setup\nARGS=\"{args}\"\n");

    internal static string PrometheusYml(string token) => Tr($"""
        # Записано мастером rynda-setup. Прежний файл рядом: prometheus.yml.before-rynda. Повторный запуск мастера перепишет этот.
        # Сайты, серверы, порты и базы добавляются в приложении, сюда их вписывать не нужно.
        global:
          scrape_interval: 1m
          evaluation_interval: 30s
        rule_files:
          - {Rules}
        alerting:
          alertmanagers:
            - static_configs:
                - targets: ["127.0.0.1:9093"]
        scrape_configs:
          - job_name: prometheus
            static_configs:
              - targets: ["127.0.0.1:9090"]
        {PrometheusAccess.Job(Service.Local, token)}

        """);

    /* Уведомления рассылает сама Rynda: Alertmanager только собирает и группирует */
    internal static string AlertmanagerYml => Tr("""
        # Записано мастером rynda-setup. Уведомления отправляет Rynda, поэтому получатель здесь пустой.
        route:
          receiver: rynda
        receivers:
          - name: rynda

        """);

    // ---------- 3. адрес ----------

    async Task AddressAsync()
    {
        var known = config.Address;
        while (true)
        {
            var domain = ui.Ask(Tr("Домен, если есть (Enter, если нет)"), known is not null && !config.OwnCertificate ? known : "");
            if (domain.Length == 0) { await OwnAddressAsync(); return; }
            domain = domain.Trim().TrimEnd('/', '.').ToLowerInvariant();
            if (domain.StartsWith("https://", StringComparison.Ordinal)) domain = domain["https://".Length..];
            if (!Domain().IsMatch(domain)) { ui.Bad(Tr("Это не похоже на домен. Пример: rynda.example.org")); continue; }
            if (await DomainAsync(domain)) return;
        }
    }

    [GeneratedRegex(@"^([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z]([a-z0-9-]*[a-z0-9])$")] private static partial Regex Domain();

    async Task<bool> DomainAsync(string domain)
    {
        IPAddress[] addresses = [];
        try { addresses = await Dns.GetHostAddressesAsync(domain); } catch (System.Net.Sockets.SocketException) { }
        if (addresses.Length == 0)
        {
            ui.Bad(Tr($"Домен {domain} пока никуда не ведёт. Создайте у регистратора запись A с адресом этого сервера."));
            return false;
        }
        var ours = await Is(domain);
        if (!ours && await machine.ActiveAsync("caddy") && File.Exists("/etc/caddy/Caddyfile") && (await File.ReadAllTextAsync("/etc/caddy/Caddyfile")).Contains(Ours, StringComparison.Ordinal))
        {
            await WriteCaddyAsync(domain);   // Caddy ставили мы: сменился домен
        }
        else if (!ours && (Machine.IsBusy(443) || Machine.IsBusy(80) || await machine.InstalledAsync("caddy")))
        {
            ui.Line(Tr($"На сервере уже есть веб-сервер{(await WebServerAsync() is { } name ? " " + name.Title : "")}. Добавьте в его настройки и перечитайте их:"));
            ui.Block(await WebServerAsync() is { Title: "nginx" } ? Nginx(domain) : Caddy(domain));
        }
        else if (!ours)
        {
            if (!await machine.AvailableAsync("caddy"))
            {
                ui.Bad(Tr("В пакетах этой системы нет Caddy, который получает сертификат. Поставьте его по инструкции caddyserver.com/docs/install и запустите мастер снова, или ответьте без домена."));
                return false;
            }
            if (!ui.Confirm(Tr("Поставить Caddy? Он получит сертификат и будет его продлевать"))) return false;
            Must(await machine.InstallAsync("caddy"), Tr("Caddy не поставился"));
            await WriteCaddyAsync(domain);
        }
        while (!ours)
        {
            for (var i = 0; i < 12 && !(ours = await Is(domain)); i++) await Task.Delay(5000);
            if (ours) break;
            ui.Bad(Tr($"https://{domain} пока не открывается. Проверьте, что домен ведёт на этот сервер ({string.Join(", ", addresses.Select(a => a.ToString()))}) и порты 80 и 443 открыты снаружи."));
            if (!ui.Confirm(Tr("Проверить ещё раз?"))) return false;
        }
        (config["Kestrel:Endpoints:Own"], config.Address) = (null, domain);
        await ApplyAsync();
        ui.Ok(Tr($"Адрес https://{domain} открывается, сертификат действует"));
        return true;

        static async Task<bool> Is(string domain) => await Machine.GetAsync($"https://{domain}/rynda/api/health") is { Status: 200, Body: var b } && b.Contains("\"ok\"", StringComparison.Ordinal);
    }

    const string Ours = "# rynda-setup";

    async Task WriteCaddyAsync(string domain)
    {
        Machine.KeepOriginal("/etc/caddy/Caddyfile");
        await machine.WriteAsync("/etc/caddy/Caddyfile", $"{Ours}\n{Caddy(domain)}\n", "root:root", "644");
        if (await machine.UfwActiveAsync() && ui.Confirm(Tr("Включён файрвол ufw. Открыть порты 80 и 443?")))
            foreach (var port in new[] { "80/tcp", "443/tcp" }) Must(await machine.RunAsync("ufw", ["allow", port]), Tr("Порт не открылся"));
        await machine.ServiceAsync("enable", "--quiet", "caddy");
        Must(await machine.ServiceAsync("restart", "caddy"), Tr("Caddy не запустился"));
    }

    async Task<(string Title, string Unit)?> WebServerAsync()
    {
        foreach (var (title, unit) in new[] { ("nginx", "nginx"), ("Caddy", "caddy"), ("Apache", "apache2") })
            if (await machine.ActiveAsync(unit)) return (title, unit);
        return null;
    }

    internal static string Caddy(string domain) => $$"""
        {{domain}} {
            handle /rynda/api/* {
                reverse_proxy 127.0.0.1:{{Service.LocalPort}}
            }
            respond "Rynda" 404
        }
        """;

    internal static string Nginx(string domain) => Tr($$"""
        server {
            listen 443 ssl;
            server_name {{domain}};
            ssl_certificate     /etc/letsencrypt/live/{{domain}}/fullchain.pem;   # ваш сертификат
            ssl_certificate_key /etc/letsencrypt/live/{{domain}}/privkey.pem;
            location /rynda/api/ {
                proxy_pass http://127.0.0.1:{{Service.LocalPort}};
                proxy_set_header Host $host;
                proxy_set_header X-Forwarded-Proto https;
                proxy_http_version 1.1;
                proxy_set_header Upgrade $http_upgrade;
                proxy_set_header Connection "upgrade";
                proxy_read_timeout 1h;
            }
        }
        """);

    /* Без домена: свой сертификат, приложение узнаёт его по отпечатку из кода */
    async Task OwnAddressAsync()
    {
        var known = config.OwnCertificate ? config.Address : null;
        var port = known is not null && int.TryParse(known[(known.LastIndexOf(':') + 1)..], out var p) ? p : OwnPort;
        if (known is null) while (Machine.IsBusy(port)) port++;
        string host;
        while (true)
        {
            host = ui.Ask(Tr("По какому адресу до этого сервера доходят телефон и компьютер"), known is null ? Machine.OwnAddress() ?? "" : known[..known.LastIndexOf(':')]);
            if (Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4) break;
            if (Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.IPv6) { host = $"[{host.Trim('[', ']')}]"; break; }
            ui.Bad(Tr("Нужен адрес вида 192.168.1.5 или имя сервера."));
        }
        var (key, certificate) = Certificates.Issue(host, File.Exists(Certificates.KeyFile) ? await File.ReadAllTextAsync(Certificates.KeyFile) : null, DateTimeOffset.UtcNow);
        await machine.WriteAsync(Certificates.KeyFile, key, "root:rynda", "640");
        await machine.WriteAsync(Certificates.CertFile, certificate, "root:root", "644");
        config["Kestrel:Endpoints:Own:Url"] = $"https://*:{port}";
        config["Kestrel:Endpoints:Own:Certificate:Path"] = Certificates.CertFile;
        config["Kestrel:Endpoints:Own:Certificate:KeyPath"] = Certificates.KeyFile;
        config.Address = $"{host}:{port}";
        await ApplyAsync();
        if (await machine.UfwActiveAsync() && ui.Confirm(Tr($"Включён файрвол ufw. Открыть порт {port}, чтобы приложение доходило?"))) Must(await machine.RunAsync("ufw", ["allow", $"{port}/tcp"]), Tr("Порт не открылся"));
        if (await Machine.GetAsync($"https://{config.Address}/rynda/api/health", anyCertificate: true) is { Status: 200 }) ui.Ok(Tr($"Свой сертификат создан, адрес {config.Address}"));
        else ui.Warn(Tr($"Сертификат создан, но по адресу {config.Address} Rynda с этого же сервера не открылась. Проверьте адрес."));
        ui.Note(Tr($"Из интернета приложение дойдёт, только если порт {port} открыт на роутере или у хостинга"));
    }

    /* Ответы проверяются на черновике; в рабочий файл они попадают здесь. Мастер прервали раньше - служба живёт по-прежнему, а
       не поднялась с новыми - прежние возвращаются */
    Task DraftAsync()
    {
        service.Config = ServerConfig.Draft;
        return config.SaveAsync(machine, ServerConfig.Draft);
    }

    async Task ApplyAsync()
    {
        var before = ServerConfig.Exists ? await File.ReadAllTextAsync(ServerConfig.Path) : null;
        await config.SaveAsync(machine, ServerConfig.Path);
        service.Config = ServerConfig.Path;
        if (await service.StartAsync()) { File.Delete(ServerConfig.Draft); return; }
        var journal = await service.JournalAsync();
        if (before is not null)
        {
            await machine.WriteAsync(ServerConfig.Path, before, "root:rynda", "640");
            await service.StartAsync();
        }
        throw new SetupStopped(Tr($"Служба не запустилась{(before is null ? "" : Tr(", прежние настройки возвращены"))}. Вот конец её журнала:\n{journal}"));
    }

    // ---------- блок для чужого Prometheus ----------

    async Task ConnectPrometheusAsync()
    {
        if ((await service.CheckAsync()).Prometheus is { Problem: null } seen && seen.Servers + seen.Sites > 0) ui.Ok(Tr($"Prometheus уже видит: серверов {seen.Servers}, сайтов {seen.Sites}. Они сразу есть в приложении"));
        ui.Line();
        ui.Line(Tr("Чтобы добавлять новое из приложения, Prometheus должен один раз узнать про Rynda."));
        if (!ui.Confirm(Tr("Показать, что вставить в prometheus.yml?"))) { ui.Note(Tr("Позже: sudo rynda-setup prometheus")); return; }
        var token = await PrintBlockAsync();
        while (ui.Ask(Tr("Вставили и перечитали настройки? Enter, чтобы проверить, \"п\", чтобы пропустить")).ToLowerInvariant() is not ("п" or "пропустить" or "s" or "skip"))   /* ru */
        {
            for (var i = 0; i < 9; i++)
            {
                if (await Machine.GetAsync(Service.Local + "/rynda/api/prometheus/seen", token) is { Status: 200, Body: var b } && JsonDocument.Parse(b).RootElement.GetProperty("connected") is { ValueKind: JsonValueKind.True })
                {
                    ui.Ok(Tr("Prometheus видит Rynda, добавлять можно из приложения"));
                    return;
                }
                await Task.Delay(5000);
            }
            ui.Bad(Tr("Prometheus пока не приходил. Проверьте файл командой promtool check config и перечитайте настройки: systemctl reload prometheus"));
        }
        ui.Note(Tr("Показать блок снова: sudo rynda-setup prometheus"));
    }

    public async Task<int> PrintPrometheusAsync()
    {
        if (config["Prometheus:Url"] is not { } url || config.Address is null) throw new SetupStopped(Tr("Rynda ещё не настроена. Запустите sudo rynda-setup"));
        if (config.OwnPrometheus) { ui.Ok(Tr($"Prometheus на этом сервере ({url}) настроен мастером, вставлять ничего не нужно.")); return 0; }
        await PrintBlockAsync();
        return 0;
    }

    async Task<string> PrintBlockAsync()
    {
        var token = Must(await service.CommandAsync("prometheus-token"), Tr("Токен не получился")).Out.Trim();
        var near = new Uri(config["Prometheus:Url"]!).IsLoopback;
        const string certificate = "/etc/prometheus/rynda.crt";
        ui.Block(Tr($"""
            # в раздел scrape_configs; прежний такой блок уберите, его токен больше не действует
            {PrometheusAccess.Job(near ? Service.Local : "https://" + config.Address, token, !near && config.OwnCertificate ? certificate : null)}

            # в раздел rule_files: готовые правила алертов{(near ? "" : Tr($" (скопируйте файл {Rules} с этого сервера)"))}
              - {(near ? Rules : PromDir + "/rynda-rules.yml")}{(!config.OwnAlertmanager ? "" : Tr($"\n\n# в раздел alerting, в список alertmanagers\n    - static_configs:\n        - targets: [\"127.0.0.1:9093\"]"))}
            """));
        if (!near && config.OwnCertificate)
        {
            ui.Line(Tr($"Сертификат Rynda сохраните на том сервере в {certificate}:"));
            ui.Block(await File.ReadAllTextAsync(Certificates.CertFile));
        }
        return token;
    }

    // ---------- 4. уведомления ----------

    async Task PushAsync()
    {
        if (config["Firebase:ServiceAccountFile"] is { Length: > 0 }) { ui.Ok(Tr("Уходят через ваш Firebase, менять ничего не нужно")); return; }
        var on = ui.Confirm(Tr("Отправлять через сервис Rynda? Текст шифруется, его видит только ваш телефон."));
        var r = await service.CommandAsync("push-relay", on ? "on" : "off");
        if (!on) ui.Warn(Tr("Уведомления будут приходить, только пока приложение открыто"));
        else if (r.Ok) ui.Ok(Tr("Готово, настраивать ничего не нужно"));
        else ui.Warn(Tr($"Подключить не вышло: {r.Why}. Включить можно позже в настройках приложения"));
    }

    static Ran Must(Ran r, string problem) => r.Ok ? r : throw new SetupStopped(Tr($"{problem}: {r.Why}\nПодробности в журнале {Machine.Log}"));
}
