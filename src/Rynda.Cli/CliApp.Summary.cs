using System.CommandLine;
using System.Text.Json;
using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

public static partial class CliApp
{
    static void AddSummaryCommands(RootCommand root, Option<bool> json, TextWriter o, TextWriter e,
        CliEnvironment env, Func<ParseResult, Session> open, bool interactiveOutput)
    {
        const int maxSeconds = (int)((uint.MaxValue - 1) / 1000); // предел таймера .NET в целых секундах
        var interval = new Option<int>("--interval") { Description = Tr("Интервал обновления в секундах"), DefaultValueFactory = _ => 15 };
        interval.Validators.Add(p =>
        {
            if (p.GetValue(interval) is < 1 or > maxSeconds) p.AddError(Tr($"Интервал должен быть от 1 до {maxSeconds} секунд."));
        });
        var watch = new Command("watch", Tr("Обновлять сводку Rynda до выхода по Ctrl+C")) { interval };
        root.Subcommands.Add(watch);

        root.SetAction((p, ct) => Show(p, null, ct));
        watch.SetAction((p, ct) => Show(p, TimeSpan.FromSeconds(p.GetValue(interval)), ct));

        Task<int> Show(ParseResult p, TimeSpan? delay, CancellationToken ct) => Guard(e, changes: false, async () =>
        {
            using var s = open(p);
            var source = new SummarySource(s.Api, s.Cache, env.Time);
            var machine = p.GetValue(json);
            var repaint = delay.HasValue && interactiveOutput && !machine;
            var firstFrame = true;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var summary = await source.ReadAsync(ct);
                ct.ThrowIfCancellationRequested();
                var at = env.Time.GetUtcNow();
                var (status, code) = SummaryStatus(summary);
                if (machine) WriteSummaryJson(o, summary, at, status);
                else
                {
                    if (repaint && !firstFrame) ClearSummaryScreen();
                    Format.Summary(o, summary, at, env);
                    if (repaint) o.WriteLine(Tr($"\nИнтервал {delay!.Value.TotalSeconds:0} с · Ctrl+C — выход"));
                    else if (delay.HasValue) o.WriteLine();
                }
                o.Flush();
                Warn(e, s);
                if (delay is not { } refresh) return code;
                firstFrame = false;
                await Task.Delay(refresh, env.Time, ct);
            }
        });
    }

    static (string Status, int ExitCode) SummaryStatus(SummaryResponse summary)
    {
        DataOrigin?[] origins = [summary.Servers.Data?.Origin, summary.Services.Data?.Origin,
            summary.Certificates.Data?.Origin, summary.Alerts.Data?.Origin];
        if (origins.All(x => x == DataOrigin.Live))
        {
            var servers = summary.Servers.Data!.Value;
            var services = summary.Services.Data!.Value;
            var complete = (servers.Servers.Count > 0 || servers.Hidden > 0)
                && servers.Servers.All(s => !s.NoData && (!s.Online || Thresholds.MissingServerMetrics(s).Count == 0))
                && services.Services.Count + services.Sites.Count > 0
                && services.Services.All(s => s.Up.HasValue) && services.Sites.All(s => s.Up.HasValue)
                && summary.Certificates.Data!.Value.Count > 0;
            return complete ? ("live", Ok) : ("partial", Stale);
        }
        if (origins.All(x => x is null)) return ("unavailable", Offline);
        return (origins.All(x => x == DataOrigin.Cache) ? "cache" : "partial", Stale);
    }

    static void WriteSummaryJson(TextWriter o, SummaryResponse summary, DateTimeOffset at, string status)
    {
        o.WriteLine(JsonSerializer.Serialize(new
        {
            status, at,
            servers = Section(summary.Servers), services = Section(summary.Services),
            certificates = Section(summary.Certificates), alerts = Section(summary.Alerts),
        }, Compact));

        static object Section<T>(SummarySection<T> section) => new
        {
            origin = section.Data?.Origin.ToString().ToLowerInvariant(),
            at = section.Data?.At,
            offlineReason = section.Reason,
            data = section.Data is { } d ? d.Value : default,
        };
    }

    static void ClearSummaryScreen()
    {
        try { Console.Clear(); }
        catch (IOException) { } // вывод остаётся читаемым в терминалах без очистки экрана
    }
}
