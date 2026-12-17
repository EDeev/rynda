using Microsoft.Extensions.DependencyInjection;
using Rynda.App.Services;
using Rynda.App.ViewModels;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Tests;

/* Демо-режим: приложение без пароля на снимке данных, встроенном в сборку */
public sealed class DemoTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), $"rynda-demo-{Guid.NewGuid():N}");

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /* Настоящая сборка служб, вход не выполнен: экраны читают через переключатель API/демо */
    ServiceProvider Services() =>
        App.App.BuildServices(new SettingsStore(directory), s => s.AddSingleton<IAccount>(new FixtureAccount(signedIn: false)));

    [Fact]
    public async Task Demo_data_is_built_into_the_app_and_covers_every_screen()
    {
        var demo = FixtureRyndaData.Demo();

        Assert.Equal(6, (await demo.ServersAsync(Ct)).Value.Servers.Count);
        Assert.NotEmpty((await demo.ServicesAsync(Ct)).Value.Services);
        Assert.NotEmpty((await demo.CertsAsync(Ct)).Value);
        Assert.NotEmpty((await demo.CatalogAsync(Ct)).Value.Groups);
        Assert.NotNull((await demo.AlertsAsync(Ct)).Value);
        Assert.NotNull((await demo.AlertRulesAsync(Ct)).Value);
        Assert.NotNull((await demo.IncidentsAsync(ct: Ct)).Value);
        foreach (var code in new[] { "web", "mail", "files", "apps", "home", "backup" })
            Assert.NotNull((await demo.SeriesAsync(code, Rynda.Core.ChartMetric.Cpu, Rynda.Core.ChartRange.Day, Ct)).Value);
    }

    [Fact]
    public async Task Demo_opens_without_sign_in_and_exit_returns_to_sign_in()
    {
        using var services = Services();
        var session = services.GetRequiredService<AppSession>();
        var login = services.GetRequiredService<LoginViewModel>();
        var data = services.GetRequiredService<SwitchableRyndaData>();

        await session.RefreshAsync();
        Assert.True(session.NeedsSignIn);

        var exited = 0;
        session.DemoExited += (_, _) => exited++;
        login.DemoCommand.Execute(null);
        await session.RefreshAsync();

        Assert.True(session.IsDemo);
        Assert.True(data.IsDemo);
        Assert.False(session.NeedsSignIn);
        Assert.NotEqual(ConnectionState.Offline, session.State);
        Assert.NotNull(session.UpdatedAt);

        session.ExitDemo();
        await session.RefreshAsync();

        Assert.False(session.IsDemo);
        Assert.False(data.IsDemo);
        Assert.True(session.NeedsSignIn);
        Assert.Equal(1, exited);
    }

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }
}
