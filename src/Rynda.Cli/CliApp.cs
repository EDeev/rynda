using System.CommandLine;
using System.Text.Json;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

/* Окружение командной строки — снаружи, чтобы тесты гоняли её без настоящей сети, терминала и папки владельца */
public sealed class CliEnvironment
{
    public required string DataDirectory { get; init; }
    public HttpMessageHandler? Handler { get; init; }
    public Func<string, string?> ReadSecret { get; init; } = Terminal.ReadSecret;
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;
    public CancellationToken Cancellation { get; init; }

    public static CliEnvironment ForCurrentUser() =>
        new() { DataDirectory = Path.GetDirectoryName(SettingsStore.ForCurrentUser().FilePath)! };
}

/* Командная строка rynda (#32): те же Rynda.Core и Rynda.Client, что у окна. Коды возврата — для скриптов:
   0 — успех, свежие данные; 5 — нет связи, показаны сохранённые данные; 3 — нет связи и сохранённых нет (или выход
   выполнен только на этом устройстве); 4 — нужно войти (или сменить временный пароль); 1 — прочие ошибки;
   130 — прервано (Ctrl+C).
   --version и --help System.CommandLine даёт сама. Отдельным классом, а не в Program.cs — чтобы тесты проверяли коды
   возврата и вывод без запуска процесса */
public static partial class CliApp
{
    public const int Ok = 0, Failed = 1, Offline = 3, SignIn = 4, Stale = 5, Interrupted = 130;

    public static int Run(string[] args, TextWriter? output = null, TextWriter? error = null, CliEnvironment? env = null) =>
        RunAsync(args, output, error, env).GetAwaiter().GetResult();

    public static async Task<int> RunAsync(string[] args, TextWriter? output = null, TextWriter? error = null, CliEnvironment? env = null)
    {
        var o = output ?? Console.Out;
        var e = error ?? Console.Error;
        var environment = env ?? CliEnvironment.ForCurrentUser();

        var api = new Option<string?>("--api") { Description = "Адрес API (по умолчанию — из настроек или https://panel.deev.su/rynda/api/)", Recursive = true };
        var json = new Option<bool>("--json") { Description = "Вывод в JSON — для скриптов", Recursive = true };
        var name = new Option<string?>("--name") { Description = "Название устройства в списке устройств" };

        var root = new RootCommand($"{AppInfo.Name} — состояние серверов, сервисов и сайтов в терминале. Версия {AppInfo.Version}.");
        root.Options.Add(api);
        root.Options.Add(json);

        var login = new Command("login", "Войти: пароль запрашивается и не показывается при вводе") { name };
        var logout = new Command("logout", "Выйти на этом устройстве (сохранённые данные удаляются)");
        var password = new Command("password", "Сменить пароль (временный — на постоянный)");
        var servers = new Command("servers", "Серверы: доступность, CPU, память, диск, swap, температура, проблемы. Правка списка — rynda servers list");
        var services = new Command("services", "Сервисы и сайты: что не отвечает");
        var certs = new Command("certs", "Сертификаты сайтов по сроку окончания");

        /* Один сервер подробно, с графиками */
        var serverName = new Argument<string>("код") { Description = "Код сервера: spb, ams, prg, msk, dorm… (список — rynda servers list)" };
        var range = new Option<string>("--range") { Description = "Период графиков: 1h, 24h, 7d или 30d", DefaultValueFactory = _ => "24h" };
        range.AcceptOnlyFromAmong("1h", "24h", "7d", "30d");
        var server = new Command("server", "Один сервер подробно: все показатели и графики CPU, памяти, диска и нагрузки") { serverName, range };

        /* Список серверов — одно место для правки: названия, порядок, скрытые */
        var editName = new Argument<string>("код") { Description = "Код сервера (метка server в мониторинге)" };
        var newTitle = new Argument<string>("название") { Description = $"Новое название, до {60} знаков" };
        var position = new Argument<int>("место") { Description = "Место в списке, с 1" };
        var list = new Command("list", "Список серверов для правки: порядок, код, название, новые и скрытые");
        var rename = new Command("rename", "Задать название сервера") { editName, newTitle };
        var move = new Command("move", "Переставить сервер на другое место в списке") { editName, position };
        var remove = new Command("remove", "Убрать сервер из Rynda (скрыть; мониторинг не меняется, вернуть — restore)") { editName };
        var restore = new Command("restore", "Вернуть скрытый сервер в списки") { editName };
        foreach (var c in new[] { list, rename, move, remove, restore }) servers.Subcommands.Add(c);

        var deviceCode = new Argument<string>("код") { Description = "Код устройства — первые знаки из rynda devices" };
        var devices = new Command("devices", "Устройства, вошедшие в аккаунт");
        var revoke = new Command("revoke", "Отозвать устройство: на нём придётся войти заново") { deviceCode };
        devices.Subcommands.Add(revoke);

        foreach (var c in new[] { login, logout, password, servers, server, services, certs, devices }) root.Subcommands.Add(c);

        Session Open(ParseResult p) => Session.Open(environment, p.GetValue(api), e);
        AddSummaryCommands(root, json, o, e, environment, Open, output is null && !Console.IsOutputRedirected);
        AddAlertCommands(root, json, o, e, environment, Open);
        AddCatalogCommand(root, json, o, e, environment, Open);
        AddIncidentCommands(root, json, o, e, environment, Open);
        AddSnapshotCommands(root, json, o, e, environment, Open);

        login.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = Open(p);
            var secret = environment.ReadSecret("Пароль: ");
            if (string.IsNullOrEmpty(secret)) { e.WriteLine("Пароль не введён."); return Failed; }
            var device = p.GetValue(name) ?? $"{Environment.MachineName} · командная строка";
            LoginResponse r;
            try { r = await s.Api.LoginAsync(secret, device, "cli", s.CliInstallationId(), ct); }
            catch (TokenStoreException x)
            {
                /* Сервер вход принял, а сохранить токен не вышло — устройство на сервере уже есть */
                e.WriteLine($"Вход на сервере выполнен, но сохранить его на этом устройстве не вышло: {x.Message}");
                e.WriteLine($"Устройство «{device}» можно отозвать с другого устройства; после исправления — снова rynda login.");
                return Failed;
            }
            o.WriteLine($"Вход выполнен: {device}.");
            if (r.MustChangePassword) o.WriteLine("Пароль временный — смените его на постоянный: rynda password");
            return Ok;
        }));

        logout.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = Open(p);
            LogoutResult result;
            bool cleared;
            try { result = await s.Api.LogoutAsync(ct); }
            catch (OperationCanceledException)
            {
                s.Cache.Clear();
                e.WriteLine("Прервано: вход забыт на этом устройстве, но отозван ли он на сервере — неизвестно. Проверьте список устройств.");
                return Interrupted;
            }
            finally { cleared = s.Cache.Clear(); }   // сохранённые сведения — удалить при любом исходе
            /* Обещать «данные удалены» — только если удалились */
            var data = cleared ? "сохранённые данные удалены" : $"сохранённые данные удалить НЕ удалось ({s.Cache.LastError})";
            switch (result)
            {
                case LogoutResult.LocalOnly:
                    e.WriteLine($"Нет связи с API: вход забыт на этом устройстве, {data}, но на сервере устройство ещё");
                    e.WriteLine("действует. Отзовите его с другого устройства (список устройств), когда будет связь.");
                    return Offline;
                case LogoutResult.NotSignedIn:
                    o.WriteLine($"Вход и так не выполнен; {data}.");
                    return cleared ? Ok : Failed;
                default:
                    o.WriteLine($"Выход выполнен: устройство отозвано на сервере, {data}.");
                    return cleared ? Ok : Failed;
            }
        }));

        password.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = Open(p);
            var current = environment.ReadSecret("Текущий пароль: ");
            var next = environment.ReadSecret("Новый пароль (от 12 знаков): ");
            if (environment.ReadSecret("Новый пароль ещё раз: ") != next) { e.WriteLine("Пароли не совпали — пароль не изменён."); return Failed; }
            await s.Api.ChangePasswordAsync(current ?? "", next ?? "", ct);
            o.WriteLine("Пароль изменён. Остальные устройства вышли — на них нужно войти заново.");
            return Ok;
        }));

        servers.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = Open(p);
            var f = await s.Source.ServersAsync(ct);
            if (p.GetValue(json)) Json(o, f, s.Source.OfflineReason);
            else Format.Servers(o, f, s.Source.OfflineReason, environment);
            Warn(e, s);
            /* 5 — данным нельзя доверять как свежим: сохранённые или пустые */
            return f.Origin == DataOrigin.Live && f.Value.Servers.Count > 0 ? Ok : Stale;
        }));

        server.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = Open(p);
            var id = p.GetValue(serverName)!.Trim();
            Charts.TryParse(p.GetValue(range), out ChartRange rr);
            var all = await s.Source.ServersAsync(ct);
            var reason = s.Source.OfflineReason;   // причина — именно этого запроса, графики её не перепишут
            /* Код — как в мониторинге; строчными его пишут почти всегда, поэтому без учёта регистра — если точного нет */
            var one = all.Value.Servers.FirstOrDefault(x => x.Id == id)
                ?? all.Value.Servers.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (one is null)
            {
                /* Скрытый — сказать, что скрыт и как вернуть, а не «нет такого» */
                /* Вход не действует — это не «сервера нет»: пусть Guard скажет войти */
                ServerEntry? hidden = null;
                string? notChecked = null;
                try { hidden = (await s.Api.ServerListAsync(ct)).Servers.FirstOrDefault(x => x.Hidden && string.Equals(x.Name, id, StringComparison.OrdinalIgnoreCase)); }
                catch (ApiUnavailableException x) { notChecked = x.Message; }
                catch (ApiException x) when (x is not SignInRequiredException and not PasswordChangeRequiredException) { notChecked = x.Message; }
                e.WriteLine(hidden is not null
                    ? $"Сервер «{Format.Safe(hidden.Name)}» скрыт — вернуть: rynda servers restore {Format.Safe(hidden.Name)}"
                    : $"Сервера «{Format.Safe(id)}» нет среди показываемых. Есть: {Format.Safe(string.Join(", ", all.Value.Servers.Select(x => x.Id)))}."
                        + (notChecked is null ? "" : $" Скрыт ли он, проверить не удалось: {Format.Safe(notChecked)}"));
                return Failed;
            }
            /* Графики — по одному запросу на показатель; не загрузился — причина словами в его строке */
            (string, ChartMetric)[] wanted = [("CPU", ChartMetric.Cpu), ("память", ChartMetric.Ram), ("диск", ChartMetric.Disk), ("нагрузка", ChartMetric.Load)];
            var charts = new List<Format.Chart>();
            foreach (var (label, metric) in wanted)
            {
                /* Код не по формату — графики API для него не строит: так и сказать, без запросов. Сервер, который просто
                   ещё не в списке («добавится при следующем опросе»), графики получает */
                if (!ServerCodes.IsValid(one.Id)) { charts.Add(new(label, metric, null, "графики строятся только для серверов с кодом по формату (метка server: a-z, 0-9, _ и -)")); continue; }
                try
                {
                    var f = await s.Source.SeriesAsync(one.Id, metric, rr, ct);
                    charts.Add(new(label, metric, f, null, f.Origin == DataOrigin.Live ? null : s.Source.OfflineReason));
                }
                catch (ApiUnavailableException x) { charts.Add(new(label, metric, null, $"нет связи и сохранённого графика нет ({x.Message})")); }
                catch (ApiException x) when (x.Status == 404) { charts.Add(new(label, metric, null, "API этот сервер не нашёл — его скрыли или убрали из списка, пока шёл запрос")); }
            }
            if (p.GetValue(json))
                Json(o, new Fetched<object>(new
                {
                    server = one, range = ApiClient.Name(rr),
                    series = charts.ToDictionary(c => ApiClient.Name(c.Metric), c => new
                    {
                        origin = c.Series?.Origin.ToString().ToLowerInvariant(), at = c.Series?.At, from = c.Series?.Value.From, to = c.Series?.Value.To,
                        points = c.Series?.Value.Points, error = c.Error, offlineReason = c.Reason,
                    }),
                }, all.At, all.Origin), reason);
            else Format.Server(o, new Fetched<ServerStatus>(one, all.At, all.Origin), reason, rr, charts, environment);
            Warn(e, s);
            /* 0 — только если всё свежее и у каждого графика есть точки; иначе 5 — данным нельзя доверять как полным */
            return all.Origin == DataOrigin.Live && charts.All(c => c.Series is { Origin: DataOrigin.Live } f && Format.PointsInWindow(f, rr) > 0) ? Ok : Stale;
        }));

        list.SetAction((p, ct) => Guard(e, changes: false, cached: false, async () =>
        {
            using var s = Open(p);
            var r = await s.Api.ServerListAsync(ct);
            if (p.GetValue(json)) Json(o, new Fetched<ServerListResponse>(r, environment.Time.GetUtcNow(), DataOrigin.Live), null);
            else Format.ServerList(o, r);
            return Ok;
        }));

        /* Правка списка: что сделано — одной строкой, затем новый список */
        Func<ParseResult, CancellationToken, Task<int>> Edit(Func<ParseResult, ServerEditRequest> make, Func<ParseResult, ServerListResponse, string> done) =>
            (p, ct) => Guard(e, changes: true, async () =>
            {
                using var s = Open(p);
                var name = p.GetValue(editName)!.Trim().ToLowerInvariant();
                var r = await s.Api.EditServerAsync(name, make(p), ct);
                if (p.GetValue(json)) { Json(o, new Fetched<ServerListResponse>(r, environment.Time.GetUtcNow(), DataOrigin.Live), null); return Ok; }
                o.WriteLine(done(p, r));
                Format.ServerList(o, r);
                return Ok;
            });
        ServerEntry? Entry(ServerListResponse r, ParseResult p) => r.Servers.FirstOrDefault(x => x.Name == p.GetValue(editName)!.Trim().ToLowerInvariant());

        rename.SetAction(Edit(p => new ServerEditRequest(Title: p.GetValue(newTitle)),
            (p, r) => $"Название задано: {Format.Safe(Entry(r, p)?.Name)} — «{Format.Safe(Entry(r, p)?.Title)}»."));
        move.SetAction(Edit(p => new ServerEditRequest(Position: p.GetValue(position)),
            (p, r) => $"Сервер {Format.Safe(Entry(r, p)?.Name)} теперь на месте {Entry(r, p)?.Position}."));
        /* Убрать: API удаляет запись, если мониторинг сервер уже не видит, иначе скрывает — что сделано, видно по ответу */
        remove.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = Open(p);
            var name = p.GetValue(editName)!.Trim().ToLowerInvariant();
            var r = await s.Api.RemoveServerAsync(name, ct);
            if (p.GetValue(json)) { Json(o, new Fetched<ServerListResponse>(r, environment.Time.GetUtcNow(), DataOrigin.Live), null); return Ok; }
            var left = r.Servers.FirstOrDefault(x => x.Name == name);
            var n = Format.Safe(name);
            o.WriteLine(left switch
            {
                null => $"Сервер {n} удалён из списка: мониторинг не видел его больше часа. Появится снова — добавится сам.",
                { InMonitoring: true } => $"Сервер {n} скрыт: мониторинг его ещё видит, поэтому запись осталась (иначе он добавился бы заново), "
                    + $"но в Rynda он не показывается. Вернуть: rynda servers restore {n}",
                /* Скрыт, а не удалён: либо мониторинг видел сервер за последний час, либо историю проверить не удалось —
                   API причину не различает, поэтому названы обе и что делать в каждом случае */
                _ => $"Сервер {n} скрыт, а не удалён: мониторинг видел его за последний час, либо проверить это не удалось "
                    + "(Prometheus не ответил, прислал пусто или работает меньше часа). Повторите remove позже — запись удалится, "
                    + $"если сервера нет в мониторинге больше часа. Вернуть: rynda servers restore {n}",
            });
            Format.ServerList(o, r);
            return Ok;
        }));
        restore.SetAction(Edit(_ => new ServerEditRequest(Hidden: false),
            (p, r) => $"Сервер {Format.Safe(Entry(r, p)?.Name)} снова в списках."));

        devices.SetAction((p, ct) => Guard(e, changes: false, cached: false, async () =>
        {
            using var s = Open(p);
            var list = await s.Api.DevicesAsync(ct);
            if (p.GetValue(json)) Json(o, new Fetched<IReadOnlyList<DeviceInfo>>(list, environment.Time.GetUtcNow(), DataOrigin.Live), null);
            else Format.Devices(o, list, environment);
            return Ok;
        }));

        revoke.SetAction((p, ct) => Guard(e, changes: true, async () =>
        {
            using var s = Open(p);
            var code = p.GetValue(deviceCode)!.Trim().ToLowerInvariant().Replace("-", "");
            if (code.Length < 4) { e.WriteLine("Код устройства — хотя бы 4 первых знака из rynda devices."); return Failed; }
            IReadOnlyList<DeviceInfo> all;
            /* Обрыв на чтении списка — до отзыва дело не дошло: так и сказать */
            try { all = await s.Api.DevicesAsync(ct); }
            catch (ApiUnavailableException x) { e.WriteLine($"Нет связи с API ({Format.Safe(x.Message)}) — ничего не отозвано."); return Offline; }
            var found = all.Where(d => d.Id.ToString("N").StartsWith(code, StringComparison.Ordinal)).ToList();
            switch (found.Count)
            {
                case 0: e.WriteLine($"Устройства с кодом «{Format.Safe(code)}» нет — список: rynda devices"); return Failed;
                case > 1: e.WriteLine($"Код «{Format.Safe(code)}» подходит к {found.Count} устройствам — укажите больше знаков."); return Failed;
            }
            var d = found[0];
            /* Отзыв себя — это выход: пусть его делает logout (он же удалит токен и сохранённые данные) */
            if (d.Current) { e.WriteLine("Это устройство, с которого вы работаете. Чтобы выйти на нём: rynda logout"); return Failed; }
            await s.Api.RevokeDeviceAsync(d.Id, ct);
            o.WriteLine($"Устройство «{Format.Safe(d.Name)}» отозвано: на нём придётся войти заново.");
            return Ok;
        }));

        services.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = Open(p);
            var f = await s.Source.ServicesAsync(ct);
            if (p.GetValue(json)) Json(o, f, s.Source.OfflineReason);
            else Format.Services(o, f, s.Source.OfflineReason, environment);
            Warn(e, s);
            /* 5 — данным нельзя доверять как свежим: сохранённые или пустые */
            return f.Origin == DataOrigin.Live && f.Value.Services.Count + f.Value.Sites.Count > 0 ? Ok : Stale;
        }));

        certs.SetAction((p, ct) => Guard(e, changes: false, async () =>
        {
            using var s = Open(p);
            var f = await s.Source.CertsAsync(ct);
            if (p.GetValue(json)) Json(o, f, s.Source.OfflineReason);
            else Format.Certs(o, f, s.Source.OfflineReason, environment);
            Warn(e, s);
            /* 5 — данным нельзя доверять как свежим: сохранённые или пустые */
            return f.Origin == DataOrigin.Live && f.Value.Count > 0 ? Ok : Stale;
        }));

        var config = new InvocationConfiguration { Output = o, Error = e };
        return await root.Parse(args).InvokeAsync(config, environment.Cancellation);
    }

    /* Ошибки — словами и кодом возврата, а не стеком вызовов. changes — команда меняет данные на сервере (вход, смена
       пароля): при обрыве связи её исход неизвестен — так и сказать, а не «сохранённых данных нет» */
    static Task<int> Guard(TextWriter e, bool changes, Func<Task<int>> run) => Guard(e, changes, cached: true, run);

    /* cached = false — у команды нет сохранённых данных (список для правки, устройства): про них и не говорить */
    static async Task<int> Guard(TextWriter e, bool changes, bool cached, Func<Task<int>> run, string? verifyAfter = null)
    {
        try { return await run(); }
        catch (ApiUnavailableException x) when (changes)
        {
            if (x is PartialSilenceCreationException partial)
            {
                e.WriteLine($"Подтверждено создание заглушек {string.Join(", ", partial.ConfirmedIds)}. Исход остальных неизвестен.");
                e.WriteLine(Format.Safe(partial.Message));
            }
            else e.WriteLine($"Нет связи с API ({Format.Safe(x.Message)}) — неизвестно, успело ли действие выполниться на сервере.");
            e.WriteLine(verifyAfter is null
                ? "Проверьте, когда связь вернётся: rynda servers list — для списка серверов, rynda devices — для устройств, rynda login — для входа."
                : $"Проверить при восстановлении связи можно командой {verifyAfter}.");
            return Offline;
        }
        catch (ApiUnavailableException x) when (!cached)
        {
            e.WriteLine($"Нет связи с API: {Format.Safe(x.Message)}. Эта команда работает только при связи — повторите позже.");
            return Offline;
        }
        catch (ApiUnavailableException x)
        {
            e.WriteLine($"Нет связи с API, а сохранённых данных нет: {Format.Safe(x.Message)}");
            e.WriteLine("(Сохранённые данные появляются после первого удачного запроса; после обновления rynda — собираются заново.)");
            return Offline;
        }
        catch (PasswordChangeRequiredException) { e.WriteLine("Вход с временным паролем — сначала смените его: rynda password"); return SignIn; }
        catch (SignInRequiredException) { e.WriteLine("Нужно войти: rynda login"); return SignIn; }
        catch (ApiException x) { e.WriteLine(Format.Safe(x.Message)); return Failed; }
        catch (TokenStoreException x) { e.WriteLine(Format.Safe(x.Message)); return Failed; }
        catch (Exception x) when (x is ArgumentException or UriFormatException)
        {
            e.WriteLine($"Неверный адрес API — нужен полный адрес, например {ClientOptions.DefaultApiBase} ({x.Message})");
            return Failed;
        }
        catch (OperationCanceledException)
        {
            e.WriteLine(verifyAfter is null ? "Прервано." : $"Прервано. Результат на сервере неизвестен. Проверить можно командой {verifyAfter}.");
            return Interrupted;
        }
        catch (SnapshotException x) { e.WriteLine(Format.Safe(x.Message)); return Failed; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            e.WriteLine(x.Message);
            return Failed;
        }
    }

    /* Кеш на устройстве не работает — предупредить: иначе это выяснится, только когда связь пропадёт */
    static void Warn(TextWriter e, Session s)
    {
        if (s.Source.CacheProblem is { } problem) e.WriteLine($"Внимание: {Format.Safe(problem)} — без связи сохранённые данные могут не показаться.");
    }

    /* JSON для скриптов: кириллица — буквами (а не \uXXXX), откуда данные и почему нет связи — рядом с данными */
    static readonly JsonSerializerOptions Pretty = new(ApiClient.Json)
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    static readonly JsonSerializerOptions Compact = new(Pretty) { WriteIndented = false };

    static void Json<T>(TextWriter o, Fetched<T> f, string? reason) =>
        o.WriteLine(JsonSerializer.Serialize(new
        {
            origin = f.Origin.ToString().ToLowerInvariant(), at = f.At, offlineReason = f.Origin == DataOrigin.Live ? null : reason, data = f.Value,
        }, Pretty));
}

/* Всё, что нужно одной команде: настройки устройства, клиент API, кеш, источник данных с подстраховкой */
sealed class Session : IDisposable
{
    public required SettingsStore Store { get; init; }
    public required AppSettings Settings { get; set; }
    public required ApiClient Api { get; init; }
    public required ResponseCache Cache { get; init; }
    public required CachingMetricsSource Source { get; init; }
    public required HttpClient Http { get; init; }

    public static Session Open(CliEnvironment env, string? apiOverride, TextWriter error)
    {
        DataDirectory.Ensure(env.DataDirectory);   // папка — только владельцу: там токен и сведения о серверах
        var store = new SettingsStore(env.DataDirectory);
        var (settings, problem) = store.Load();
        if (problem is not null) error.WriteLine(problem);
        var options = apiOverride is { Length: > 0 } a ? new ClientOptions { ApiBase = new Uri(a) } : settings.ToClientOptions();
        var http = ApiClient.CreateHttp(options, env.Handler, "cli");
        /* Токен и кеш — свои у каждого адреса API (файлы cli-token-<код>, cli-cache-<код>.db): токен не уходит на чужой
           --api, вход в тестовый API не затирает основной, сохранённое одного API не покажется как данные другого */
        var api = new ApiClient(http, new FileTokenStore(env.DataDirectory, options.ApiBase, "cli-token"));
        var cache = new ResponseCache(ResponseCache.PathFor(env.DataDirectory, options.ApiBase, "cli-cache"));
        return new Session
        {
            Store = store, Settings = settings, Api = api, Cache = cache, Http = http,
            Source = new CachingMetricsSource(new ApiMetricsSource(api, env.Time), cache),
        };
    }

    /* Свой идентификатор установки у командной строки — создаётся при первом входе и сохраняется */
    public Guid CliInstallationId()
    {
        if (Settings.CliInstallationId is { } id) return id;
        var fresh = Guid.NewGuid();
        Settings = Settings with { CliInstallationId = fresh };
        Store.Save(Settings);
        return fresh;
    }

    public void Dispose() => Http.Dispose();
}

/* Чтение пароля без показа на экране; из перенаправленного ввода (скрипт) — просто строка */
public static class Terminal
{
    public static string? ReadSecret(string prompt)
    {
        if (Console.IsInputRedirected) return Console.ReadLine();
        Console.Error.Write(prompt);
        var buf = new System.Text.StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (buf.Length > 0) buf.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) buf.Append(k.KeyChar);
        }
        Console.Error.WriteLine();
        return buf.ToString();
    }
}
