using Rynda.Api.Watches;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Metrics;

namespace Rynda.Api.Notifications;

internal sealed class AlertMonitor(IServiceScopeFactory scopeFactory, IOptions<NotificationOptions> options,
    IOptions<AlertmanagerOptions> sourceOptions, TimeProvider time, ILogger<AlertMonitor> logger) : BackgroundService
{
    static readonly TimeSpan Warmup = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!NotificationServices.WorkerEnabled(options, sourceOptions)) return;

        using var timer = new PeriodicTimer(options.Value.PollInterval, time);
        var interrupted = false;
        var prometheusUnavailable = false;
        do
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var alertmanager = scope.ServiceProvider.GetRequiredService<Alertmanager>();
                var startedAt = await ReadUptimeAsync(alertmanager, stoppingToken);
                if (time.GetUtcNow() - startedAt < Warmup)
                    throw new InvalidDataException("Alertmanager is starting");

                var snapshot = (await AlertReadSource.GetAlertmanagerAlertsAsync(alertmanager, stoppingToken))
                    .Named(await scope.ServiceProvider.GetRequiredService<WatchList>().GetAsync(stoppingToken));
                if (await ReadUptimeAsync(alertmanager, stoppingToken) != startedAt)
                    throw new InvalidDataException("Alertmanager restarted during the poll");

                PrometheusAlertEvidence? evidence = null;
                PromLayout? layout = null;   // как здесь называется сервер; Prometheus молчит - по метке server
                try
                {
                    layout = await scope.ServiceProvider.GetRequiredService<PromLayouts>().GetAsync();
                    var prom = scope.ServiceProvider.GetRequiredService<AlertReadService>().Prometheus();
                    evidence = await PrometheusAlertEvidence.ReadAsync(prom, stoppingToken);
                    if (prometheusUnavailable) logger.LogInformation("Правила Prometheus снова доступны для подтверждения алертов");
                    prometheusUnavailable = false;
                }
                catch (PrometheusUnavailableException)
                {
                    if (!prometheusUnavailable)
                        logger.LogWarning("Правила Prometheus недоступны для подтверждения восстановления алертов");
                    prometheusUnavailable = true;
                }
                await scope.ServiceProvider.GetRequiredService<AlertStateChanges>()
                    .ApplyAsync(snapshot, startedAt, time.GetUtcNow(), stoppingToken, interrupted, evidence, layout);
                if (interrupted) logger.LogInformation("Опрос Alertmanager возобновился");
                interrupted = false;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (!interrupted)
                    logger.LogWarning("Прерван опрос Alertmanager ({ErrorType}); новых событий из этого снимка нет", e.GetType().Name);
                interrupted = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    static async Task<DateTimeOffset> ReadUptimeAsync(Alertmanager alertmanager, CancellationToken ct)
    {
        using var status = await alertmanager.GetAsync("api/v2/status", ct);
        var root = status.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("uptime", out var uptime) ||
            uptime.ValueKind != JsonValueKind.String || !uptime.TryGetDateTimeOffset(out var startedAt))
            throw new InvalidDataException("Alertmanager status has no valid uptime");
        return startedAt.ToUniversalTime();
    }
}
