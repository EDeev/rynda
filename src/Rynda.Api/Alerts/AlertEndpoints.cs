using System.Security.Claims;
using Rynda.Core;

namespace Rynda.Api.Alerts;

public static class AlertEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var alerts = api.MapGroup("/alerts");
        alerts.MapGet("", async (AlertReadService read, CancellationToken ct) => Results.Ok(await read.OverviewAsync(ct)));
        alerts.MapGet("/history", async (int? days, AlertReadService read, CancellationToken ct) => (days ?? 30) switch
        {
            1 or 7 or 30 or 60 => Results.Ok(await read.HistoryAsync(days ?? 30, ct)),
            _ => Problems.BadRequest(Tr("days — 1, 7, 30 или 60.")),
        });
        alerts.MapGet("/rules", async (AlertReadService read, CancellationToken ct) => Results.Ok(await read.RulesAsync(ct)));
        alerts.MapGet("/silences", async (SilenceService silences, CancellationToken ct) => Results.Ok(await silences.ListAsync(ct)));
        alerts.MapPost("/silences", (ClaimsPrincipal principal, CreateSilenceRequest request, SilenceService silences, CancellationToken ct) =>
            silences.CreateAsync(DeviceId(principal), request, ct));
        alerts.MapPost("/silences/{id}/extend", (ClaimsPrincipal principal, string id, ExtendSilenceRequest request, SilenceService silences,
            CancellationToken ct) => silences.ExtendAsync(DeviceId(principal), id, request, ct));
        alerts.MapDelete("/silences/{id}", (ClaimsPrincipal principal, string id, SilenceService silences, CancellationToken ct) =>
            silences.RemoveAsync(DeviceId(principal), id, ct));
    }

    static Guid DeviceId(ClaimsPrincipal principal) => Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
