using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rynda.Api.Metrics;
using Rynda.Cli;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Командная строка и клиентская библиотека на настоящем API (тестовый сервер, PostgreSQL 18, снимок Prometheus):
   вся цепочка, которой пользуются окно, телефон и rynda */
public class CliEndToEndTests
{
    const string Perm = "постоянный-пароль-2";
    const string Api = "http://localhost/rynda/api/";   // http — только для своего компьютера; тестовый сервер — localhost
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Rig : IAsyncDisposable
    {
        public required ApiFactory Factory { get; init; }
        public required FakePrometheus Prom { get; init; }
        public required string Dir { get; init; }
        public Queue<string> Secrets { get; } = new();
        /* Нет связи с API вообще (dorm лёг, нет сети) */
        public bool Broken { get; set; }

        public CliEnvironment Env => new()
        {
            DataDirectory = Dir, Handler = Broken ? new BrokenHandler() : Factory.Server.CreateHandler(),
            ReadSecret = _ => Secrets.Count > 0 ? Secrets.Dequeue() : null, Zone = TimeZoneInfo.Utc,
        };

        public async Task<(int Code, string Out, string Err)> Run(params string[] args)
        {
            var (o, e) = (new StringWriter(), new StringWriter());
            var code = await CliApp.RunAsync(["--api", Api, .. args], o, e, Env);
            return (code, o.ToString(), e.ToString());
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }
    }

    sealed class BrokenHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("Connection refused");
    }

    static async Task<Rig> Start(string password, bool temporary)
    {
        var prom = new FakePrometheus();
        var f = await ApiFactory.StartAsync(new(), s => s.AddHttpClient(MetricsService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => prom));
        await f.SetPasswordAsync(password, temporary);
        return new Rig { Factory = f, Prom = prom, Dir = Directory.CreateTempSubdirectory("rynda-cli-").FullName };
    }

    [Fact]
    public async Task Login_then_servers_services_certs()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        var login = await rig.Run("login", "--name", "тестовый терминал");
        Assert.Equal(0, login.Code);
        Assert.Contains("Вход выполнен", login.Out);

        var servers = await rig.Run("servers");
        Assert.Equal(0, servers.Code);
        Assert.Contains("Санкт-Петербург", servers.Out);
        Assert.Contains("Домашний сервер", servers.Out);
        Assert.DoesNotContain("НЕТ СВЯЗИ", servers.Out);

        var services = await rig.Run("services");
        Assert.Equal(0, services.Code);
        Assert.Contains("Сайты: 30", services.Out);

        var certs = await rig.Run("certs");
        Assert.Equal(0, certs.Code);
        Assert.Contains("дн.", certs.Out);

        /* --json — для скриптов: разбирается и говорит, откуда данные */
        var json = JsonDocument.Parse((await rig.Run("--json", "servers")).Out).RootElement;
        Assert.Equal("live", json.GetProperty("origin").GetString());
        Assert.Equal(5, json.GetProperty("data").GetProperty("servers").GetArrayLength());
    }

    static async Task<Rig> SignedIn()
    {
        var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        Assert.Equal(0, (await rig.Run("login", "--name", "тестовый терминал")).Code);
        return rig;
    }

    /* Температура — свой столбец у всех: у кого датчика нет — прочерк; новый сервер — с подсказкой, как назвать */
    [Fact]
    public async Task Servers_have_temperature_column_and_new_server_hint()
    {
        await using var rig = await SignedIn();
        rig.Prom.Override[PromQueries.Up] = FakePrometheus.UpWith("vps9");
        var r = await rig.Run("servers");
        var lines = r.Out.Split('\n');
        Assert.Contains("темп.     —", lines.Single(l => l.Contains("Санкт-Петербург")));
        Assert.Matches(@"темп\.\s+\d+°C", lines.Single(l => l.Contains("Домашний сервер")));
        Assert.Contains("rynda servers rename vps9", r.Out);
        /* Столбец на одном месте у всех строк серверов */
        var cols = lines.Where(l => l.Contains("темп.")).Select(l => l.IndexOf("темп.", StringComparison.Ordinal)).Distinct();
        Assert.Single(cols);
    }

    [Fact]
    public async Task Servers_list_rename_move_remove_restore()
    {
        await using var rig = await SignedIn();
        var list = await rig.Run("servers", "list");
        Assert.Equal(0, list.Code);
        Assert.Contains("5. dorm", list.Out);

        var rename = await rig.Run("servers", "rename", "dorm", "Общага");
        Assert.Equal(0, rename.Code);
        Assert.Contains("«Общага»", rename.Out);
        Assert.Contains("Общага", (await rig.Run("servers")).Out);

        var move = await rig.Run("servers", "move", "dorm", "1");
        Assert.Contains("на месте 1", move.Out);
        Assert.Contains("1. dorm", move.Out);

        var remove = await rig.Run("servers", "remove", "ams");
        Assert.Equal(0, remove.Code);
        Assert.Contains("Сервер ams скрыт: мониторинг его ещё видит", remove.Out);
        Assert.DoesNotContain("Амстердам", (await rig.Run("servers")).Out);
        Assert.Contains("Амстердам", (await rig.Run("servers", "restore", "ams")).Out);
        Assert.Contains("Амстердам", (await rig.Run("servers")).Out);

        var bad = await rig.Run("servers", "rename", "nope", "x");
        Assert.Equal(1, bad.Code);
        Assert.Contains("нет в списке", bad.Err);
    }

    [Fact]
    public async Task Server_card_with_charts()
    {
        await using var rig = await SignedIn();
        var r = await rig.Run("server", "dorm", "--range", "1h");
        Assert.Equal(0, r.Code);
        Assert.Contains("Домашний сервер (dorm)", r.Out);
        Assert.Contains("За час:", r.Out);
        /* Точки — по всему окну: график начинается в первом отрезке и кончается в последнем (слева давно, справа сейчас) */
        var cpu = r.Out.Split('\n').Single(l => l.TrimStart().StartsWith("CPU ") && l.Contains("мин"));
        var spark = cpu[(cpu.IndexOf("CPU", StringComparison.Ordinal) + 3)..cpu.IndexOf("  мин", StringComparison.Ordinal)].TrimStart();
        Assert.Equal(TextChart.Width, spark.Length);
        Assert.NotEqual(' ', spark[0]);
        Assert.NotEqual(' ', spark[^1]);
        Assert.Contains(r.Out.Split('\n'), l => l.TrimStart().StartsWith("нагрузка") && l.Contains("мин"));
        /* Код — без учёта регистра */
        Assert.Contains("Домашний сервер (dorm)", (await rig.Run("server", "DORM")).Out);

        var json = JsonDocument.Parse((await rig.Run("--json", "server", "spb")).Out).RootElement;
        Assert.Equal("spb", json.GetProperty("data").GetProperty("server").GetProperty("id").GetString());
        var cpuJson = json.GetProperty("data").GetProperty("series").GetProperty("cpu");
        Assert.True(cpuJson.GetProperty("points").GetArrayLength() > 0);
        Assert.Equal("live", cpuJson.GetProperty("origin").GetString());
        Assert.Equal(TimeSpan.FromHours(24), cpuJson.GetProperty("to").GetDateTimeOffset() - cpuJson.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(cpuJson.GetProperty("to").GetDateTimeOffset(), cpuJson.GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, cpuJson.GetProperty("offlineReason").ValueKind);

        var none = await rig.Run("server", "nope");
        Assert.Equal(1, none.Code);
        Assert.Contains("Есть: spb", none.Err);
        Assert.NotEqual(0, (await rig.Run("server", "dorm", "--range", "1y")).Code);
    }

    /* Графиков нет (пусто за период) или не загрузились — в строке сказано почему, код 5, а не «всё свежее» */
    [Fact]
    public async Task Server_card_without_charts_is_not_ok()
    {
        await using var rig = await SignedIn();
        rig.Prom.EmptyRange = true;
        var empty = await rig.Run("server", "dorm");
        Assert.Equal(CliApp.Stale, empty.Code);
        Assert.Contains("нет данных за сутки", empty.Out);

        rig.Prom.EmptyRange = false;
        Assert.Equal(0, (await rig.Run("servers")).Code);   // карточка — из кеша API (15 с)
        rig.Prom.Down = true;
        var failed = await rig.Run("server", "msk");
        Assert.Equal(CliApp.Stale, failed.Code);
        Assert.Contains("не загрузился: нет связи", failed.Out);
        var json = JsonDocument.Parse((await rig.Run("--json", "server", "msk")).Out).RootElement;
        var cpu = json.GetProperty("data").GetProperty("series").GetProperty("cpu");
        Assert.Equal(JsonValueKind.Null, cpu.GetProperty("origin").ValueKind);
        Assert.False(string.IsNullOrEmpty(cpu.GetProperty("error").GetString()));
    }

    /* Сохранённый график в JSON — с пометкой, откуда он */
    [Fact]
    public async Task Server_card_json_marks_saved_charts()
    {
        await using var rig = await SignedIn();
        Assert.Equal(0, (await rig.Run("server", "spb")).Code);
        rig.Broken = true;
        var r = await rig.Run("--json", "server", "spb");
        Assert.Equal(CliApp.Stale, r.Code);
        var data = JsonDocument.Parse(r.Out).RootElement;
        Assert.Equal("cache", data.GetProperty("origin").GetString());
        Assert.Equal("cache", data.GetProperty("data").GetProperty("series").GetProperty("cpu").GetProperty("origin").GetString());
        Assert.False(string.IsNullOrEmpty(data.GetProperty("data").GetProperty("series").GetProperty("cpu").GetProperty("offlineReason").GetString()));
        var text = (await rig.Run("server", "spb")).Out;
        Assert.Contains("(сохранённый: с ", text);
        Assert.Contains("нет связи — ", text);
    }

    [Fact]
    public async Task Hidden_and_not_listed_servers_are_mentioned()
    {
        await using var rig = await SignedIn();
        await rig.Run("servers", "remove", "ams");
        var hidden = await rig.Run("server", "ams");
        Assert.Equal(1, hidden.Code);
        Assert.Contains("rynda servers restore ams", hidden.Err);

        rig.Prom.Override[PromQueries.Up] = FakePrometheus.UpWith("ams", "Web.1");
        await rig.Run("servers", "move", "spb", "2");   // правка сбрасывает кеш — следующий опрос увидит Web.1
        var servers = await rig.Run("servers");
        Assert.Contains("Скрыто серверов: 1", servers.Out);
        Assert.Contains("«Web.1» есть в мониторинге, но не в списке серверов", servers.Out);
        var web = await rig.Run("server", "Web.1");
        Assert.Equal(CliApp.Stale, web.Code);
        Assert.Contains("Не в списке серверов", web.Out);
        Assert.Contains("графики строятся только для серверов с кодом по формату", web.Out);
        Assert.DoesNotContain("нет в мониторинге", web.Out);
    }

    /* Сервер с кодом по формату, который ещё не в списке (больше 5 новых за раз), — графики у него есть */
    [Fact]
    public async Task Not_yet_listed_server_still_has_charts()
    {
        await using var rig = await SignedIn();
        rig.Prom.Override[PromQueries.Up] = FakePrometheus.UpWith([.. Enumerable.Range(1, 6).Select(i => $"n{i}")]);
        var r = await rig.Run("server", "n6");
        Assert.Contains("добавится в список при следующем опросе", r.Out);
        Assert.Contains(r.Out.Split('\n'), l => l.TrimStart().StartsWith("CPU ") && l.Contains("мин"));
    }

    /* Скрыт ли сервер, проверить не удалось (нет связи) — так и сказано, а не «сервера нет» */
    [Fact]
    public async Task Hidden_check_failure_is_said()
    {
        await using var rig = await SignedIn();
        await rig.Run("servers", "remove", "ams");
        Assert.Equal(0, (await rig.Run("servers")).Code);   // сохранено — уже без ams
        rig.Broken = true;
        var r = await rig.Run("server", "ams");
        Assert.Equal(1, r.Code);
        Assert.Contains("Скрыт ли он, проверить не удалось", r.Err);
    }

    /* Всё скрыто — так и сказано, а не «мониторинг ничего не прислал» */
    [Fact]
    public async Task All_hidden_is_not_monitoring_failure()
    {
        await using var rig = await SignedIn();
        foreach (var n in new[] { "spb", "ams", "prg", "msk", "dorm" }) Assert.Equal(0, (await rig.Run("servers", "remove", n)).Code);
        var r = await rig.Run("servers");
        Assert.Equal(CliApp.Stale, r.Code);
        Assert.Contains("все серверы скрыты (5)", r.Out);
        Assert.DoesNotContain("мониторинг ничего не прислал", r.Out);
    }

    /* Сейчас мониторинг сервер не видит, но за час видел — скрыт, и сказано почему и что делать */
    [Fact]
    public async Task Remove_hides_server_seen_within_hour()
    {
        await using var rig = await SignedIn();
        rig.Prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"), ("msk", "1"), ("dorm", "1"));
        rig.Prom.Override[PromQueries.SeenRecently] = FakePrometheus.UpWith();
        var r = await rig.Run("servers", "remove", "prg");
        Assert.Equal(0, r.Code);
        Assert.Contains("Сервер prg скрыт, а не удалён: мониторинг видел его за последний час", r.Out);
        Assert.Contains("rynda servers restore prg", r.Out);
        Assert.Contains(". prg", r.Out);
    }

    [Fact]
    public async Task Remove_deletes_server_gone_from_monitoring()
    {
        await using var rig = await SignedIn();
        rig.Prom.Override[PromQueries.Up] = FakePrometheus.Vector(("spb", "1"), ("ams", "1"), ("msk", "1"), ("dorm", "1"));
        var r = await rig.Run("servers", "remove", "prg");
        Assert.Equal(0, r.Code);
        Assert.Contains("удалён из списка: мониторинг не видел его больше часа", r.Out);
        Assert.DoesNotContain(". prg", r.Out);
    }

    /* У списка и устройств сохранённых данных нет — без связи так и сказано, отзыв не начат */
    [Fact]
    public async Task Offline_list_devices_and_revoke_say_what_happened()
    {
        await using var rig = await SignedIn();
        rig.Broken = true;
        var list = await rig.Run("servers", "list");
        Assert.Equal(CliApp.Offline, list.Code);
        Assert.Contains("работает только при связи", list.Err);
        Assert.DoesNotContain("сохранённых", list.Err);
        Assert.Equal(CliApp.Offline, (await rig.Run("devices")).Code);
        var revoke = await rig.Run("devices", "revoke", "abcd1234");
        Assert.Equal(CliApp.Offline, revoke.Code);
        Assert.Contains("ничего не отозвано", revoke.Err);

        rig.Broken = false;
        var unknown = await rig.Run("devices", "revoke", "zzzz");
        Assert.Equal(1, unknown.Code);
        Assert.Contains("нет", unknown.Err);
    }

    [Fact]
    public async Task Devices_list_and_revoke_other_but_not_self()
    {
        await using var rig = await SignedIn();
        var (_, other) = await rig.Factory.LoginAsync(Perm, "старый ноутбук");
        var list = await rig.Run("devices");
        Assert.Equal(0, list.Code);
        Assert.Contains("старый ноутбук", list.Out);
        Assert.Contains("← это устройство", list.Out);

        var self = list.Out.Split('\n').Single(l => l.Contains("← это устройство")).Trim()[..8];
        var refuse = await rig.Run("devices", "revoke", self);
        Assert.Equal(1, refuse.Code);
        Assert.Contains("rynda logout", refuse.Err);

        Assert.Equal(1, (await rig.Run("devices", "revoke", "ab")).Code);   // слишком короткий код
        var revoked = await rig.Run("devices", "revoke", other.DeviceId.ToString("N")[..8]);
        Assert.Equal(0, revoked.Code);
        Assert.Contains("отозвано", revoked.Out);
        Assert.DoesNotContain("старый ноутбук", (await rig.Run("devices")).Out);
    }

    /* Нет связи (Prometheus или dorm лёг) — показываются сохранённые данные с пометкой, а не ошибка */
    [Fact]
    public async Task Offline_shows_saved_data_with_a_marker()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        await rig.Run("login");
        Assert.Equal(0, (await rig.Run("servers")).Code);

        rig.Prom.Down = true;
        await Task.Delay(16_000, Ct);   // кеш API — 15 с: дальше API честно отвечает «мониторинг недоступен»
        var offline = await rig.Run("servers");
        Assert.Equal(CliApp.Stale, offline.Code);   // 5: показаны сохранённые — скрипт отличит от свежих
        Assert.Contains("НЕТ СВЯЗИ", offline.Out);
        Assert.Contains("Санкт-Петербург", offline.Out);
        var json = JsonDocument.Parse((await rig.Run("--json", "servers")).Out).RootElement;
        Assert.Equal("cache", json.GetProperty("origin").GetString());
        Assert.False(string.IsNullOrEmpty(json.GetProperty("offlineReason").GetString()));

        /* Сертификаты ещё ни разу не запрашивались — сохранённого нет: код 3 и объяснение */
        var certs = await rig.Run("certs");
        Assert.Equal(CliApp.Offline, certs.Code);
        Assert.Contains("Нет связи", certs.Err);
    }

    /* Без входа и с временным паролем — понятная подсказка и код 4 для скриптов */
    [Fact]
    public async Task Sign_in_and_temporary_password_flow()
    {
        await using var rig = await Start("временный-пароль-1", temporary: true);
        var anonymous = await rig.Run("servers");
        Assert.Equal(CliApp.SignIn, anonymous.Code);
        Assert.Contains("rynda login", anonymous.Err);

        rig.Secrets.Enqueue("временный-пароль-1");
        Assert.Contains("смените его на постоянный", (await rig.Run("login")).Out);
        var blocked = await rig.Run("servers");
        Assert.Equal(CliApp.SignIn, blocked.Code);
        Assert.Contains("rynda password", blocked.Err);

        foreach (var s in new[] { "временный-пароль-1", Perm, "не-тот-повтор" }) rig.Secrets.Enqueue(s);
        Assert.Equal(CliApp.Failed, (await rig.Run("password")).Code);   // повтор не совпал — пароль не меняется
        foreach (var s in new[] { "временный-пароль-1", Perm, Perm }) rig.Secrets.Enqueue(s);
        Assert.Equal(0, (await rig.Run("password")).Code);
        Assert.Equal(0, (await rig.Run("servers")).Code);
    }

    /* Выход: токен и сохранённые данные удаляются; токен лежит с правами только владельца */
    [Fact]
    public async Task Logout_forgets_token_and_saved_data()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        await rig.Run("login");
        var token = Path.Combine(rig.Dir, "cli-token-" + ApiFiles.Suffix(new Uri(Api)));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(token));
        await rig.Run("servers");

        Assert.Equal(0, (await rig.Run("logout")).Code);
        Assert.False(File.Exists(token));
        Assert.Null(new ResponseCache(ResponseCache.PathFor(rig.Dir, new Uri(Api), "cli-cache")).Get<ServersResponse>("servers"));
        if (!OperatingSystem.IsWindows())   // папка данных — только владельцу
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(rig.Dir));
        Assert.Equal(CliApp.SignIn, (await rig.Run("servers")).Code);
    }

    /* Токен одного API не уходит на другой адрес (--api чужого сервера) */
    [Fact]
    public async Task Token_is_not_sent_to_another_api()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        await rig.Run("login");
        Assert.Equal(0, (await rig.Run("servers")).Code);
        var (o, e) = (new StringWriter(), new StringWriter());
        var other = await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", "servers"], o, e, rig.Env);
        Assert.Equal(CliApp.SignIn, other);   // тот же сервер, но другой адрес — токен не приложен, кеш свой (пустой)
        /* Вход во второй адрес не затирает файл входа основного — у каждого свой файл. (Здесь «второй адрес» — тот же
           тестовый сервер, и вход той же установки законно заменяет устройство на сервере; поэтому проверяется файл) */
        var main = Path.Combine(rig.Dir, "cli-token-" + ApiFiles.Suffix(new Uri(Api)));
        var before = File.ReadAllText(main);
        rig.Secrets.Enqueue(Perm);
        Assert.Equal(0, await CliApp.RunAsync(["--api", "http://127.0.0.1/rynda/api/", "login"], o, e, rig.Env));
        Assert.Equal(before, File.ReadAllText(main));
        Assert.True(File.Exists(Path.Combine(rig.Dir, "cli-token-" + ApiFiles.Suffix(new Uri("http://127.0.0.1/rynda/api/")))));
    }

    /* Выход без связи — честно: вход забыт на устройстве, но на сервере устройство ещё действует (код 3) */
    [Fact]
    public async Task Logout_without_connection_is_honest()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        await rig.Run("login");
        var env = new CliEnvironment { DataDirectory = rig.Dir, Handler = new Unreachable(), Zone = TimeZoneInfo.Utc };
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(CliApp.Offline, await CliApp.RunAsync(["--api", Api, "logout"], o, e, env));
        Assert.Contains("на сервере устройство ещё", e.ToString());
        Assert.False(File.Exists(Path.Combine(rig.Dir, "cli-token-" + ApiFiles.Suffix(new Uri(Api)))));
    }

    /* Испорченный файл кеша не мешает живым данным */
    [Fact]
    public async Task Broken_cache_does_not_break_live_data()
    {
        await using var rig = await Start(Perm, temporary: false);
        rig.Secrets.Enqueue(Perm);
        await rig.Run("login");
        File.WriteAllText(ResponseCache.PathFor(rig.Dir, new Uri(Api), "cli-cache"), "это не база SQLite");
        var r = await rig.Run("servers");
        Assert.Equal(0, r.Code);
        Assert.Contains("Санкт-Петербург", r.Out);
    }

    /* Неверные пароли подряд — объяснение API («вход закрыт за неверные пароли»), а не «нет связи, неизвестно, успело ли» */
    [Fact]
    public async Task Too_many_wrong_passwords_are_explained()
    {
        await using var rig = await Start(Perm, temporary: false);
        for (var i = 0; i < 10; i++) { rig.Secrets.Enqueue($"не-тот-пароль-{i}"); await rig.Run("login"); }
        rig.Secrets.Enqueue(Perm);
        var r = await rig.Run("login");
        Assert.Equal(CliApp.Failed, r.Code);
        Assert.Contains("неверно слишком часто", r.Err);
        Assert.DoesNotContain("Нет связи", r.Err);
    }

    /* Своего адреса в программе нет: без него - подсказка, а первый вход с --api его запоминает */
    [Fact]
    public async Task Server_is_remembered_after_the_first_sign_in()
    {
        await using var rig = await Start(Perm, temporary: false);
        async Task<(int Code, string Err)> Plain(params string[] args)
        {
            var e = new StringWriter();
            return (await CliApp.RunAsync(args, new StringWriter(), e, rig.Env), e.ToString());
        }
        var before = await Plain("servers");
        Assert.Equal(CliApp.SignIn, before.Code);
        Assert.Contains("rynda login rynda.example.org", before.Err);

        rig.Secrets.Enqueue(Perm);
        Assert.Equal(CliApp.Ok, (await rig.Run("login")).Code);
        Assert.Equal(CliApp.Ok, (await Plain("servers")).Code);
        Assert.Equal(Api, new SettingsStore(rig.Dir).Load().Settings.ApiBase);
    }

    /* rynda add, added, edit, remove и config - на настоящем API */
    [Fact]
    public async Task Things_are_added_and_removed_from_the_command_line()
    {
        await using var rig = await SignedIn();
        using var site = new LocalSite(_ => LocalSite.Page(200, "<title>Лавка</title>"));
        var add = await rig.Run("add", "site", $"127.0.0.1:{site.Port}");
        Assert.Equal((CliApp.Ok, true), (add.Code, add.Out.Contains("Добавлено: Лавка", StringComparison.Ordinal)));
        var again = await rig.Run("add", "site", $"http://127.0.0.1:{site.Port}");
        Assert.Equal(CliApp.Failed, again.Code);
        Assert.Contains("уже есть", again.Err);

        var closed = await rig.Run("add", "port", "127.0.0.1:1");
        Assert.Equal(CliApp.Failed, closed.Code);
        Assert.Contains("закрыт", closed.Out);
        Assert.Contains("--force", closed.Err);
        Assert.Equal(CliApp.Ok, (await rig.Run("add", "port", "127.0.0.1:1", "--force", "--name", "Закрытый порт")).Code);
        Assert.Equal(CliApp.Ok, (await rig.Run("add", "link", "hosting.example.com", "--name", "Хостинг 2", "--group", "Провайдеры")).Code);

        /* Ссылка записалась, а ответ потерялся: повтор с тем же номером сохраняет, а не спорит */
        using (var plain = rig.Factory.CreateClient())
        {
            plain.BaseAddress = new Uri(Api);
            var client = new ApiClient(plain, new FileTokenStore(rig.Dir, new Uri(Api), "cli-token"));
            var links = new LinkEditor(client);
            var id = (await client.CatalogAsync(Ct)).Items.Single(i => i.Title == "Хостинг 2").Id;
            var repeated = await links.AddAsync(id, "https://hosting.example.com", "Хостинг 2", "Провайдеры", await client.CatalogAsync(Ct), Ct);
            Assert.Equal(id, repeated.Id);
            await client.AddLinkAsync(Guid.NewGuid(), repeated.GroupId!.Value, "Занято", "https://busy.example.com", 9, Ct);
            await Assert.ThrowsAsync<ApiException>(async () => await links.AddAsync(id, "https://busy.example.com", "x", null, await client.CatalogAsync(Ct), Ct));
        }

        var list = await rig.Run("added");
        Assert.Contains("Лавка", list.Out);
        Assert.Contains("Закрытый порт", list.Out);
        Assert.Equal(CliApp.Ok, (await rig.Run("edit", "лавка", "--name", "Магазин", "--word", "Лавка")).Code);
        Assert.Equal(CliApp.Failed, (await rig.Run("remove", "Лавка")).Code);   // такой записи больше нет
        Assert.Equal(CliApp.Ok, (await rig.Run("edit", "Хостинг 2", "--group", "Ссылки")).Code);

        var file = Path.Combine(rig.Dir, "out.yml");
        Assert.Equal(CliApp.Ok, (await rig.Run("config", "export", file)).Code);
        var check = await rig.Run("config", "check", file);
        Assert.Contains("Сайтов: 1, портов: 1", check.Out);
        Assert.Equal(CliApp.Failed, (await rig.Run("config", "export", file)).Code);   // чужой файл не затираем

        foreach (var name in new[] { "Магазин", "127.0.0.1:1", "hosting.example.com" }) Assert.Equal(CliApp.Ok, (await rig.Run("remove", name)).Code);
        Assert.Contains("Пока пусто", (await rig.Run("added")).Out);
    }

    [Theory]
    [InlineData("мой сервер")]   // слова вместо адреса — объяснение, а не стек
    [InlineData("http://example.com/rynda/api/")]
    public async Task Bad_api_address_is_explained_in_words(string address)
    {
        var dir = Directory.CreateTempSubdirectory("rynda-cli-").FullName;
        var (o, e) = (new StringWriter(), new StringWriter());
        Assert.Equal(CliApp.Failed, await CliApp.RunAsync(["--api", address, "servers"], o, e, new CliEnvironment { DataDirectory = dir }));
        Assert.Contains("Неверный адрес API", e.ToString());
    }

    sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            throw new HttpRequestException("Connection refused");
    }

    [Fact]
    public async Task Bad_api_address_is_explained()
    {
        var dir = Directory.CreateTempSubdirectory("rynda-cli-").FullName;
        var (o, e) = (new StringWriter(), new StringWriter());
        var code = await CliApp.RunAsync(["--api", "http://example.com/rynda/api/", "servers"], o, e, new CliEnvironment { DataDirectory = dir });
        Assert.Equal(CliApp.Failed, code);
        Assert.Contains("https://", e.ToString());
    }
}

/* Клиентская библиотека отдельно: повторы, подстраховка кешем, события */
public class ClientLibraryTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    sealed class Flaky(int failFirst, Func<HttpResponseMessage> ok) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            ++Calls <= failFirst ? throw new HttpRequestException("обрыв") : Task.FromResult(ok());
    }

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    static ApiClient Client(HttpMessageHandler h) =>
        new(new HttpClient(h) { BaseAddress = new Uri("https://example.test/rynda/api/") }, new MemoryTokenStore());

    /* Чтение при коротком обрыве повторяется — и получается */
    [Fact]
    public async Task Reads_are_retried_after_a_short_glitch()
    {
        var h = new Flaky(2, () => Json("""{"at":"2026-11-11T10:00:00Z","servers":[]}"""));
        var r = await Client(h).ServersAsync(Ct);
        Assert.Empty(r.Servers);
        Assert.Equal(3, h.Calls);
    }

    /* Вход не повторяется — второй вход завёл бы второе устройство */
    [Fact]
    public async Task Login_is_not_retried()
    {
        var h = new Flaky(1, () => Json("{}"));
        await Assert.ThrowsAsync<ApiUnavailableException>(() => Client(h).LoginAsync("p", "d", "cli", null, Ct));
        Assert.Equal(1, h.Calls);
    }

    sealed class Switchable : IMetricsSource
    {
        public bool Down;
        static readonly ServersResponse Data = new(DateTimeOffset.Parse("2026-11-11T10:00:00Z"), []);
        public Task<Fetched<ServersResponse>> ServersAsync(CancellationToken ct = default) =>
            Down ? throw new ApiUnavailableException("dorm лежит") : Task.FromResult(new Fetched<ServersResponse>(Data, Data.At, DataOrigin.Live));
        public Task<Fetched<ServicesResponse>> ServicesAsync(CancellationToken ct = default) => throw new ApiUnavailableException("нет");
        public Task<Fetched<IReadOnlyList<CertInfo>>> CertsAsync(CancellationToken ct = default) => throw new ApiUnavailableException("нет");
        public Task<Fetched<SeriesResponse>> SeriesAsync(string s, ChartMetric m, ChartRange r, CancellationToken ct = default) => throw new ApiUnavailableException("нет");
    }

    /* Связь пропала — сохранённое с пометкой и событие; вернулась — живые данные и событие; без перемены — без событий */
    [Fact]
    public async Task Caching_source_falls_back_and_reports_connection()
    {
        var dir = Directory.CreateTempSubdirectory("rynda-cache-").FullName;
        var live = new Switchable();
        var source = new CachingMetricsSource(live, new ResponseCache(Path.Combine(dir, "c.db")));
        var events = new List<bool>();
        source.ConnectionChanged += (_, a) => events.Add(a.Online);

        Assert.Equal(DataOrigin.Live, (await source.ServersAsync(Ct)).Origin);
        await source.ServersAsync(Ct);
        live.Down = true;
        var saved = await source.ServersAsync(Ct);
        Assert.Equal(DataOrigin.Cache, saved.Origin);
        Assert.Equal(DateTimeOffset.Parse("2026-11-11T10:00:00Z"), saved.At);
        Assert.Equal("dorm лежит", source.OfflineReason);
        await Assert.ThrowsAsync<ApiUnavailableException>(() => source.CertsAsync(Ct));   // сохранённого нет — честно
        live.Down = false;
        await source.ServersAsync(Ct);
        Assert.Equal([true, false, true], events);
    }

    /* Ответ 200, но HTML (страница-заглушка), и 429 от ограничения частоты — «нет связи»: показать сохранённое */
    [Theory]
    [InlineData(HttpStatusCode.OK, "<html>Обслуживание</html>", "text/html")]
    [InlineData(HttpStatusCode.TooManyRequests, "", "text/plain")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"status\":500,\"code\":\"internal\"}", "application/problem+json")]
    public async Task Odd_answers_mean_no_connection(HttpStatusCode status, string body, string type)
    {
        var h = new Flaky(0, () => new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, type) });
        await Assert.ThrowsAsync<ApiUnavailableException>(() => Client(h).ServersAsync(Ct));
    }

    /* «Пароль не задан» (503) — не перебой: не повторяется и не «нет связи» */
    [Fact]
    public async Task Password_not_set_is_not_an_outage()
    {
        var h = new Flaky(0, () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent("{\"status\":503,\"code\":\"password_not_set\",\"detail\":\"задайте\"}", System.Text.Encoding.UTF8, "application/problem+json") });
        var x = await Assert.ThrowsAsync<ApiException>(() => Client(h).LoginAsync("p", "d", "cli", null, Ct));
        Assert.Equal("password_not_set", x.Code);
        Assert.Equal(1, h.Calls);
    }

    /* Испорченная база кеша — «сохранённого нет», а не падение */
    [Fact]
    public void Broken_cache_file_is_not_fatal()
    {
        var file = Path.Combine(Directory.CreateTempSubdirectory("rynda-cache-").FullName, "c.db");
        File.WriteAllText(file, "это не база SQLite");
        Assert.Null(new ResponseCache(file).Get<ServersResponse>("servers"));
    }
}

/* Текст из ответа API в терминале — без управляющих символов и смены направления */
public class FormatSafetyTests
{
    [Theory]
    [InlineData("сервер\u001b[2J\u001b[31m", "сервер?[2J?[31m")]
    [InlineData("✓ ok\nподделка", "✓ ok?подделка")]
    [InlineData("abc\u202Edcba", "abc?dcba")]
    public void Safe_removes_terminal_tricks(string input, string expected) =>
        Assert.Equal(expected, typeof(CliApp).Assembly.GetType("Rynda.Cli.Format")!.GetMethod("Safe")!.Invoke(null, [input]));
}
