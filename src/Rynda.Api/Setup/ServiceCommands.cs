using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Rynda.Api.Alerts;
using Rynda.Api.Auth;
using Rynda.Api.Data;
using Rynda.Api.Metrics;
using Rynda.Api.Notifications;
using Rynda.Api.Watches;
using Rynda.Core;

namespace Rynda.Api.Setup;

/* Что показала проверка настроек; null в Problem - всё хорошо */
public sealed record PartCheck(string? Problem, int Servers = 0, int Sites = 0);
public sealed record SetupCheck(string? Database, PartCheck? Prometheus, PartCheck? Alertmanager, DatabaseTlsProblem Tls = DatabaseTlsProblem.None, string? Push = null, string? PushProblem = null);
/* Почему не вышло защищённое соединение с базой: сертификату нет доверия или шифрования на сервере нет вовсе */
public enum DatabaseTlsProblem { None, Untrusted, Off }

/* Команды, которые мастер запускает от имени службы: с её настройками и правами. Ответ - одной строкой или JSON */
public static class ServiceCommands
{
    public static readonly string[] Names = ["set-temporary-password", "prometheus-config", "check", "pairing-code", "prometheus-token", "add-server", "push-relay"];
    const int OldestPostgres = 130000;

    public static async Task<int> RunAsync(string command, string[] args, IServiceProvider services, TextWriter output, TextWriter error)
    {
        if (command == "check")
        {
            output.WriteLine(JsonSerializer.Serialize(await CheckAsync(services), JsonSerializerOptions.Web));
            return 0;
        }
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<RyndaDb>().Database.Migrate();
        switch (command)
        {
            case "prometheus-config": return await PrometheusAccess.PrintAsync(services, args.FirstOrDefault(), output, error);
            case "prometheus-token": output.WriteLine(await PrometheusAccess.NewTokenAsync(services)); return 0;
            case "pairing-code": output.WriteLine(await scope.ServiceProvider.GetRequiredService<PairingCodes>().NewAsync()); return 0;
            case "add-server": return await AddServerAsync(scope.ServiceProvider, args[0], args[1], output, error);
            case "push-relay": return await PushRelayAsync(scope.ServiceProvider, args.FirstOrDefault() != "off", output, error);
            default: return await AdminCommands.SetTemporaryPasswordAsync(services, Console.IsInputRedirected ? Console.In.ReadLine() : null, output, error);
        }
    }

    static async Task<SetupCheck> CheckAsync(IServiceProvider services)
    {
        if (await DatabaseProblemAsync(services) is { } bad) return new(bad.Problem, null, null, bad.Tls);
        PartCheck prometheus, alertmanager;
        try
        {
            var metrics = services.GetRequiredService<MetricsService>();
            prometheus = new(null, (await metrics.ServersAsync()).Items.Count(s => !s.NoData), (await metrics.SitesAsync()).Items.Count);
        }
        catch (PrometheusUnavailableException e) { prometheus = new(e.Message); }
        try
        {
            using var _ = await services.GetRequiredService<Alertmanager>().GetAsync("api/v2/status", CancellationToken.None);
            alertmanager = new(null);
        }
        catch (AlertmanagerUnavailableException e) { alertmanager = new(e.Message); }
        var mode = await services.GetRequiredService<PushRoute>().ModeAsync(CancellationToken.None);
        var problem = mode == "relay" ? await services.GetRequiredService<RelayClient>().HealthAsync(CancellationToken.None) : null;
        return new(null, prometheus, alertmanager, Push: mode, PushProblem: problem);
    }

    /* Уведомления на телефон через сервис Rynda: включить (сразу взяв у него ключ) или выключить */
    static async Task<int> PushRelayAsync(IServiceProvider services, bool on, TextWriter output, TextWriter error)
    {
        if (on && await services.GetRequiredService<RelayClient>().KeyAsync(null, CancellationToken.None) is { Key: null, Failure.Why: var why })
        {
            error.WriteLine(why);
            return 1;
        }
        await services.GetRequiredService<PushRoute>().SetRelayAsync(services.GetRequiredService<RyndaDb>(), on, CancellationToken.None);
        output.WriteLine("ok");
        return 0;
    }

    /* База отвечает, версия подходит, таблицы создаются; иначе - почему нет */
    static async Task<(string Problem, DatabaseTlsProblem Tls)?> DatabaseProblemAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        try
        {
            await db.Database.OpenConnectionAsync();
            var version = ((NpgsqlConnection)db.Database.GetDbConnection()).PostgreSqlVersion;
            if (version.Major * 10000 < OldestPostgres) return (Tr($"Нужна PostgreSQL 13 или новее, а здесь {version.Major}."), DatabaseTlsProblem.None);
            await db.Database.MigrateAsync();
            return null;
        }
        catch (PostgresException e)
        {
            return (e.SqlState switch
            {
                "28P01" or "28000" => Tr("База не пустила: проверьте имя и пароль."),
                "3D000" => Tr("Такой базы на сервере нет."),
                "42501" => Tr("Пользователю не хватает прав: он должен быть владельцем базы."),
                _ => Tr($"База ответила ошибкой: {e.MessageText}"),
            }, DatabaseTlsProblem.None);
        }
        catch (Exception e) when (e is System.Security.Authentication.AuthenticationException || e.InnerException is System.Security.Authentication.AuthenticationException)
        {
            return (Tr("Сертификат базы не прошёл проверку."), DatabaseTlsProblem.Untrusted);
        }
        catch (NpgsqlException e) when (e.Message.Contains("SSL", StringComparison.Ordinal)) { return (Tr("База не поддерживает шифрование."), DatabaseTlsProblem.Off); }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or ArgumentException or System.Net.Sockets.SocketException) { return (Tr($"База не отвечает: {(e.InnerException ?? e).Message}"), DatabaseTlsProblem.None); }
    }

    /* Сервер, на котором ставят Rynda, - первая запись в приложении. Повторный запуск мастера второй раз его не добавляет */
    static async Task<int> AddServerAsync(IServiceProvider services, string target, string title, TextWriter output, TextWriter error)
    {
        var watches = services.GetRequiredService<WatchService>();
        try
        {
            var check = await watches.CheckAsync(new CheckRequest(WatchKind.Server, target), CancellationToken.None);
            await watches.AddAsync(new NewWatch(null, WatchKind.Server, target, title, Server: check.Server), CancellationToken.None);
            output.WriteLine(check.Ok ? "ok" : check.Steps.Last(s => s.State == StepState.Bad).Text);
            return 0;
        }
        catch (WatchException e)
        {
            error.WriteLine(e.Message);
            return e.Code == "watch_exists" ? 0 : 1;
        }
    }
}
