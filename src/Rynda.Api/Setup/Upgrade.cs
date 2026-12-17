using System.Runtime.Versioning;
using Npgsql;
using Rynda.Core;

namespace Rynda.Api.Setup;

/* Обновление пакета и возврат. Перед распаковкой новой версии пакет откладывает прежнюю в /var/backups/rynda/previous; здесь
   снимается копия базы и запускается новая. Не вышла копия - новая не запускается: она могла бы переделать базу безвозвратно.
   Не поднялась - сама возвращается прежняя вместе с базой.
   Файлы пакета при возврате не трогаются: службе указывается отложенная папка, следующее обновление это снимает */
[SupportedOSPlatform("linux")]
public sealed class Upgrade(Machine machine, Service service, Ui ui)
{
    /* Pending - пакет распаковал новую версию, и она ещё не запускалась */
    const string Pending = "/var/backups/rynda/pending", Home = "/var/backups/rynda", Previous = Home + "/previous", Dump = Home + "/before-upgrade.dump", DropIn = "/etc/systemd/system/rynda-server.service.d/rollback.conf";

    /* Перейти на установленную версию: зовёт пакет, а после возврата можно и самому. copy - без копии базы человек просит явно */
    public async Task<int> RunAsync(bool copy)
    {
        Directory.CreateDirectory(Home);
        /* Новая уже работает: копия от настоящего обновления должна остаться, иначе возвращаться будет не к чему */
        if (!File.Exists(Pending) && !File.Exists(DropIn))
        {
            ui.Ok(Tr($"Установленная версия {AppInfo.Version} уже в работе"));
            return await service.StartAsync(90) ? 0 : throw new SetupStopped(Tr($"Но служба не отвечает. Журнал: journalctl -u {Service.Unit}"));
        }
        await machine.ServiceAsync("stop", Service.Unit);
        if (!copy) File.Delete(Dump);
        var refused = copy ? await DumpAsync(Dump) : null;
        File.Delete(Pending);
        if (refused is { } problem)
        {
            ui.Bad(Tr($"Копия базы перед обновлением не получилась: {problem}"));
            if (!Directory.Exists(Previous))
            {
                await File.WriteAllTextAsync(Pending, "");
                throw new SetupStopped(Tr("Служба остановлена. Запустить без копии: sudo rynda-setup upgrade --no-copy"));
            }
            await ReturnAsync(restore: false);
            ui.Warn(Tr("Обновление отложено, работает прежняя версия. Обычно не хватает пакета postgresql-client той же версии, что сервер базы."));
            ui.Note(Tr("Повторить: sudo rynda-setup upgrade, без копии базы: sudo rynda-setup upgrade --no-copy"));
            return 0;
        }
        if (File.Exists(DropIn)) File.Delete(DropIn);
        await machine.ServiceAsync("daemon-reload");
        if (await service.StartAsync(90)) { ui.Ok(Tr($"Rynda {AppInfo.Version} работает") + (copy && Directory.Exists(Previous) ? Tr(". Вернуть прежнюю: sudo rynda-setup rollback") : "")); return 0; }
        ui.Bad(Tr($"Rynda {AppInfo.Version} не запустилась. Конец журнала:\n{await service.JournalAsync()}"));
        if (!Directory.Exists(Previous)) throw new SetupStopped(Tr("Прежней версии нет, возвращать нечего."));
        await ReturnAsync(restore: copy);
        ui.Warn(Tr("Возвращена прежняя версия, она работает. Новая останется выключенной до следующего обновления."));
        return 0;
    }

    public async Task<int> RollbackAsync()
    {
        if (File.Exists(DropIn)) throw new SetupStopped(Tr("Прежняя версия уже возвращена."));
        if (!Directory.Exists(Previous) || !File.Exists(Dump)) throw new SetupStopped(Tr("Возвращать нечего: Rynda не обновлялась или обновлялась без копии базы."));
        ui.Line(Tr($"Вернётся версия, работавшая до обновления {File.GetLastWriteTime(Dump):dd.MM.yyyy HH:mm}, и база на тот момент."));
        if (!ui.Confirm(Tr("Всё, что добавлено и записано в Rynda после этого, пропадёт. Продолжить?"), byDefault: false)) return 1;
        await machine.ServiceAsync("stop", Service.Unit);
        var now = $"{Home}/before-rollback.dump";
        if (await DumpAsync(now) is { } problem) { await machine.ServiceAsync("start", Service.Unit); throw new SetupStopped(Tr($"Копия нынешней базы не получилась, ничего не изменено: {problem}")); }
        await ReturnAsync(restore: true);
        ui.Ok(Tr($"Прежняя версия работает. Копия базы до возврата: {now}"));
        ui.Note(Tr("Снова перейти на новую: sudo rynda-setup upgrade"));
        return 0;
    }

    async Task ReturnAsync(bool restore)
    {
        await machine.ServiceAsync("stop", Service.Unit);
        if (restore && await RestoreAsync() is { } problem) throw new SetupStopped(Tr($"База не восстановилась, служба остановлена: {problem}\nКопия цела: {Dump}"));
        Directory.CreateDirectory(Path.GetDirectoryName(DropIn)!);
        await machine.WriteAsync(DropIn, Tr($"# Возвращена прежняя версия (rynda-setup rollback). Следующее обновление или rynda-setup upgrade уберёт этот файл\n[Service]\nWorkingDirectory={Previous}\nExecStart=\nExecStart={Previous}/rynda-api\n"), "root:root", "644");
        await machine.ServiceAsync("daemon-reload");
        await machine.ServiceAsync("reset-failed", Service.Unit);
        if (!await service.StartAsync(90)) throw new SetupStopped(Tr($"Прежняя версия тоже не запустилась. Журнал: journalctl -u {Service.Unit}"));
    }

    // ---------- копия базы ----------

    static NpgsqlConnectionStringBuilder Connection() => new(ServerConfig.Load()["ConnectionStrings:Rynda"] ?? throw new SetupStopped(Tr("В настройках нет базы.")));

    /* Команды PostgreSQL - от имени службы, пароль через окружение: в списке процессов его не видно */
    static (string[] Args, Dictionary<string, string> Env) Client(string tool, params string[] more)
    {
        var c = Connection();
        return (["-u", "rynda", "--", tool, "-h", c.Host!, "-p", c.Port.ToString(), "-U", c.Username!, "-d", c.Database!, .. more], Env(c));
    }

    /* Защита соединения - та же, что у службы: по умолчанию эти команды сертификат не проверяют */
    internal static Dictionary<string, string> Env(NpgsqlConnectionStringBuilder c)
    {
        var env = new Dictionary<string, string>
        {
            ["PGPASSWORD"] = c.Password ?? "",
            ["PGSSLMODE"] = c.SslMode switch { SslMode.Disable => "disable", SslMode.Allow => "allow", SslMode.Require => "require", SslMode.VerifyCA => "verify-ca", SslMode.VerifyFull => "verify-full", _ => "prefer" },
        };
        if (c.SslMode is SslMode.VerifyCA or SslMode.VerifyFull) env["PGSSLROOTCERT"] = c.RootCertificate ?? "/etc/ssl/certs/ca-certificates.crt";
        if (c.SslCertificate is { Length: > 0 } certificate) env["PGSSLCERT"] = certificate;
        if (c.SslKey is { Length: > 0 } key) env["PGSSLKEY"] = key;
        return env;
    }

    /* null - получилось */
    async Task<string?> DumpAsync(string path)
    {
        var (args, env) = Client("pg_dump", "-Fc", "--no-owner", "--no-privileges");
        Ran r;
        /* Прежняя копия цела, пока не готова новая */
        var fresh = path + ".new";
        await using (var file = new FileStream(fresh, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            r = await machine.RunAsync("runuser", args, env: env, timeout: TimeSpan.FromMinutes(30), output: file);
        if (r.Ok) { File.Move(fresh, path, overwrite: true); return null; }
        File.Delete(fresh);
        return r.Why;
    }

    /* Сначала убрать всё своё (новая версия могла завести таблицы, которых в копии нет), потом накатить копию - одной операцией */
    async Task<string?> RestoreAsync()
    {
        var sql = Path.Combine(Home, "restore.sql");
        try
        {
            await using (var file = new FileStream(sql, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.ReadWrite, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                await file.WriteAsync("DROP OWNED BY CURRENT_USER;\n"u8.ToArray());
                if (await machine.RunAsync("pg_restore", ["--no-owner", "--no-privileges", "-f", "-", Dump], timeout: TimeSpan.FromMinutes(30), output: file) is { Ok: false } bad) return bad.Why;
                file.Position = 0;
                var (args, env) = Client("psql", "-qX", "-1", "-v", "ON_ERROR_STOP=1");
                var r = await machine.RunAsync("runuser", args, env: env, timeout: TimeSpan.FromMinutes(30), source: file);
                return r.Ok ? null : r.Why;
            }
        }
        finally { File.Delete(sql); }
    }
}
