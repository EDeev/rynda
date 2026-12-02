using Microsoft.Extensions.DependencyInjection;
using Rynda.App;
using Rynda.App.ViewModels;
using Rynda.Client;

namespace Rynda.Tests;

/* Каждый тест — в своей временной папке: настоящие настройки владельца (~/.local/share/Rynda) не трогаем */
public sealed class SettingsTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "rynda-tests-" + Guid.NewGuid().ToString("N"));
    SettingsStore Store => new(dir);

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void Missing_file_gives_defaults_without_problem()
    {
        var (settings, problem) = Store.Load();
        Assert.Null(problem);
        Assert.Equal(ClientOptions.DefaultApiBase, settings.ToClientOptions().ApiBase);
    }

    [Fact]
    public void Saved_settings_load_back()
    {
        Store.Save(new AppSettings { ApiBase = "http://127.0.0.1:5089/rynda/api" });
        var (settings, problem) = Store.Load();
        Assert.Null(problem);
        Assert.Equal("http://127.0.0.1:5089/rynda/api/", settings.ToClientOptions().ApiBase.ToString());
    }

    [Fact]
    public void Interface_settings_load_back()
    {
        Store.Save(new AppSettings { RefreshSeconds = 60, Theme = "dark" });
        var (settings, problem) = Store.Load();
        Assert.Null(problem);
        Assert.Equal(60, settings.RefreshSeconds);
        Assert.Equal("dark", settings.Theme);
    }

    /* Испорченный файл — сброс к умолчанию со словами «почему», а прежний файл не стирается */
    [Theory]
    [InlineData("{ это не json")]
    [InlineData("{\"ApiBase\": \"http://evil.example/rynda/api/\"}")]
    public void Broken_file_is_kept_aside_and_reported(string content)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Store.FilePath, content);

        var (settings, problem) = Store.Load();

        Assert.NotNull(problem);
        Assert.Contains("сброшены", problem);
        Assert.Null(settings.ApiBase);
        Assert.False(File.Exists(Store.FilePath));
        var kept = Assert.Single(Directory.GetFiles(dir, "settings.json.broken-*"));
        Assert.Equal(content, File.ReadAllText(kept));
    }

    /* Пустой файл и пустой адрес — тоже «испорчен», а не падение */
    [Theory]
    [InlineData("")]
    [InlineData("{\"ApiBase\": \"\"}")]
    public void Empty_or_blank_settings_are_reported(string content)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Store.FilePath, content);
        var (_, problem) = Store.Load();
        Assert.NotNull(problem);
    }

    /* Нет прав на чтение — приложение всё равно стартует (с умолчаниями и словами «почему»), а файл не трогается */
    [Fact]
    public void Unreadable_file_does_not_crash_and_is_left_alone()
    {
        SkipUnlessLinuxNonRoot();
        Store.Save(new AppSettings { ApiBase = "http://127.0.0.1:5089/rynda/api/" });
        File.SetUnixFileMode(Store.FilePath, UnixFileMode.None);
        try
        {
            var store = Store;
            var (settings, problem) = store.Load();
            Assert.Contains("не прочитались", problem);
            Assert.Null(settings.ApiBase);
            Assert.True(File.Exists(Store.FilePath));
            /* Сохранить поверх недочитанного нельзя: в файле настоящие настройки, а у нас — умолчания */
            var e = Assert.Throws<InvalidOperationException>(() => store.Save(new AppSettings()));
            Assert.Contains("затёрло", e.Message);
        }
        finally
        {
            File.SetUnixFileMode(Store.FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /* Испорченный файл, а отложить его некуда (папка только для чтения) — не падение, а честное «остался на месте» */
    [Fact]
    public void Broken_file_that_cannot_be_moved_is_reported()
    {
        SkipUnlessLinuxNonRoot();
        Directory.CreateDirectory(dir);
        File.WriteAllText(Store.FilePath, "{ испорчено");
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var (_, problem) = Store.Load();
            Assert.Contains("отложить не удалось", problem);
            Assert.True(File.Exists(Store.FilePath));
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /* Права на файлы проверяются только на Linux не под root (root читает и без прав) — иначе тест не «зелёный»,
       а явно пропущенный, чтобы в отчёте было видно, что проверки не было */
    static void SkipUnlessLinuxNonRoot()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Права файлов проверяются только на Linux");
        Assert.SkipWhen(Environment.UserName == "root", "Под root права на чтение не действуют");
    }

    /* Все зависимости приложения собираются, а сообщение «настройки сброшены» доходит до главного экрана */
    [Fact]
    public void App_services_resolve_and_show_startup_problem()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Store.FilePath, "{ испорчено");
        using var services = App.App.BuildServices(Store);

        var main = services.GetRequiredService<MainViewModel>();

        Assert.Contains("сброшены", main.Status);
        Assert.Contains(ClientOptions.DefaultApiBase.ToString(), main.Subtitle);
    }
}
