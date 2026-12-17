using Rynda.Core;

namespace Rynda.Api.Metrics;

/* Серверы, графики, сервисы, сайты, сертификаты — docs/api-design.md §3 (#11). Только чтение, нужен вход и постоянный
   пароль (политика по умолчанию) */
public static class MetricsEndpoints
{
    /* Форматы ответов — Rynda.Core (Contracts.cs): общие с клиентами */

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/servers", async (MetricsService m) =>
        {
            var (snap, hidden) = await m.ServersWithHiddenAsync();
            return Results.Ok(new ServersResponse(snap.At, snap.Items, hidden));
        });

        api.MapGet("/servers/{name}", async (string name, MetricsService m) =>
            (await m.ServersAsync()).Items.FirstOrDefault(s => s.Id == name) is { } s ? Results.Ok(s) : NotFound(name));

        api.MapGet("/servers/{name}/series", async (string name, string? metric, string? range, MetricsService m) =>
        {
            if (!Charts.TryParse(metric ?? "cpu", out ChartMetric mm))
                return Problems.BadRequest(Tr("metric — cpu, ram, disk или load."));
            if (!Charts.TryParse(range ?? "24h", out ChartRange rr))
                return Problems.BadRequest(Tr("range — 1h, 24h, 7d или 30d."));
            var series = await m.SeriesAsync(name, mm, rr);
            return series is null ? NotFound(name)
                : Results.Ok(new SeriesResponse(name, metric ?? "cpu", range ?? "24h", (int)Charts.Step(rr).TotalSeconds, series.Points,
                    series.From, series.To));
        });

        /* Сервисы и сайты; время — более раннее из двух снимков (данные «не новее чем») */
        api.MapGet("/services", async (MetricsService m) =>
        {
            var (services, sites) = (await m.ServicesAsync(), await m.SitesAsync());
            return Results.Ok(new ServicesResponse(services.At < sites.At ? services.At : sites.At, services.Items, sites.Items));
        });

        api.MapGet("/certs", async (MetricsService m, TimeProvider t) =>
        {
            var now = t.GetUtcNow();
            return Results.Ok((await m.CertsAsync()).Items.Select(c =>
                new CertInfo(c.Url, c.ExpiresAt, Math.Round((c.ExpiresAt - now).TotalDays, 1), SiteStatus.CertWarning(c.ExpiresAt, now))));
        });
    }

    static IResult NotFound(string name) =>
        Problems.Of(404, "server_not_found", Tr("Сервер не найден"), Tr($"Сервера «{(name.Length > 40 ? name[..40] : name)}» нет в мониторинге."));
}
