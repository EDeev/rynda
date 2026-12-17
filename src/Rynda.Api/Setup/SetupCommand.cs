using System.Runtime.Versioning;
using Rynda.Core;

namespace Rynda.Api.Setup;

/* rynda-setup: без слов - мастер, со словом - одно действие. Работает от root: ставит пакеты, создаёт базу, пишет настройки */
public static class SetupCommand
{
    static string Help => Tr("""
        rynda-setup              настроить Rynda на этом сервере; можно запускать повторно
        rynda-setup code         код подключения ещё одного устройства (15 минут)
        rynda-setup check        проверить, что всё работает
        rynda-setup password     забыли пароль: задать временный, все устройства выйдут
        rynda-setup prometheus   показать блок для prometheus.yml с новым токеном
        rynda-setup rollback     вернуть версию, которая была до обновления, вместе с базой
        rynda-setup upgrade      снова перейти на установленную новую версию; --no-copy - без копии базы

        Ключ --yes соглашается с ответами по умолчанию, --lang en|ru задаёт язык.
        """);

    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine(Tr("Мастер работает на сервере с Debian или Ubuntu.")); return 2; }
        var yes = args.Contains("--yes");
        var lang = args.SkipWhile(a => a != "--lang").Skip(1).FirstOrDefault();
        if (lang is not null) args = [.. args.Where((a, i) => a != "--lang" && (i == 0 || args[i - 1] != "--lang"))];
        try { Use(lang ?? ServerConfig.LoadDraft().Language); }
        catch (Exception e) when (e is SetupStopped or UnauthorizedAccessException or IOException) { }   // не root или файл испорчен: об этом скажут дальше
        var copy = !args.Contains("--no-copy");
        var words = args.Where(a => a is not ("--yes" or "--no-copy")).ToArray();
        if (words is ["--help" or "-h" or "help"]) { Console.WriteLine(Help); return 0; }
        if (words.Length > 1 || words.FirstOrDefault() is { } unknown && unknown is not ("code" or "check" or "password" or "prometheus" or "rollback" or "upgrade"))
        {
            Console.Error.WriteLine(Help);
            return 2;
        }
        if (Environment.UserName != "root")
        {
            /* Выбранный язык записан в файле, который читает только root, поэтому без --lang говорим на обоих */
            var command = words.Length > 0 ? " " + words[0] : "";
            Console.Error.WriteLine(Tr("Запустите через sudo: sudo rynda-setup") + command);
            if (lang is null) Console.Error.WriteLine("Run it with sudo: sudo rynda-setup" + command);
            return 2;
        }
        var ui = new Ui(Console.In, Console.Out, color: !Console.IsOutputRedirected, yes);
        try { return await RunAsync(words, ui, copy, lang); }
        catch (SetupStopped e)
        {
            ui.Bad(e.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ui.Bad(Tr($"Не вышло: {e.Message}\nПодробности в журнале {Machine.Log}. Мастер можно запустить снова, сделанное не пропадёт."));
            return 1;
        }
    }

    [SupportedOSPlatform("linux")]
    static Task<int> RunAsync(string[] words, Ui ui, bool copy, string? lang)
    {
        var machine = new Machine();
        var service = new Service(machine);
        return words.FirstOrDefault() switch
        {
            "code" => service.PrintCodeAsync(ui),
            "check" => service.PrintCheckAsync(ui),
            "password" => service.PasswordAsync(ui),
            "prometheus" => new Wizard(machine, service, ui).PrintPrometheusAsync(),
            "rollback" => new Upgrade(machine, service, ui).RollbackAsync(),
            "upgrade" => new Upgrade(machine, service, ui).RunAsync(copy),
            _ => new Wizard(machine, service, ui).RunAsync(lang),
        };
    }
}
