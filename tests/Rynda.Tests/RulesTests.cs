using DotNet.Testcontainers.Builders;

namespace Rynda.Tests;

/* Готовые правила алертов прогоняет сам Prometheus: случаи - в packaging/server/rynda-rules.test.yml */
public sealed class RulesTests
{
    [Fact]
    public async Task Rules_fire_when_they_should()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rynda.slnx"))) dir = dir.Parent;
        var ct = TestContext.Current.CancellationToken;
        await using var c = new ContainerBuilder("prom/prometheus:v3.5.0").WithEntrypoint("sleep", "300").WithCreateParameterModifier(p => p.User = "0").Build();
        await c.StartAsync(ct);
        foreach (var file in new[] { "rynda-rules.yml", "rynda-rules.test.yml" })
            await c.CopyAsync(await File.ReadAllBytesAsync(Path.Combine(dir!.FullName, "packaging", "server", file), ct), "/tmp/" + file, ct: ct);
        var r = await c.ExecAsync(["promtool", "test", "rules", "/tmp/rynda-rules.test.yml"], ct);
        Assert.True(r.ExitCode == 0, r.Stdout + r.Stderr);
    }
}
