using Rynda.Cli;
using Rynda.Core;

namespace Rynda.Tests;

public class CliTests
{
    static (int Code, string Out, string Err) Run(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CliApp.Run(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public void Help_option_shows_help()
    {
        var (code, output, _) = Run("--help");
        Assert.Equal(0, code);
        Assert.Contains("Rynda", output);
        Assert.Contains(AppInfo.Version, output);
    }

    [Fact]
    public void Version_prints_app_version()
    {
        var (code, output, _) = Run("--version");
        Assert.Equal(0, code);
        Assert.Equal(AppInfo.Version, output.Trim());
    }

    /* Неверный ключ — ненулевой код: скрипты должны понять, что команда не выполнилась */
    [Fact]
    public void Unknown_option_fails()
    {
        var (code, _, _) = Run("--no-such-option");
        Assert.NotEqual(0, code);
    }
}
