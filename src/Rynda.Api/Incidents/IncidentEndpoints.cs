using System.Globalization;
using Rynda.Core;

namespace Rynda.Api.Incidents;

public static class IncidentEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var incidents = api.MapGroup("/incidents");
        incidents.MapGet("", ListAsync);
        incidents.MapGet("/{id}", (long id, string? cursor, IncidentReadService read, CancellationToken ct) => id > 0
            ? read.DetailAsync(id, byEvent: false, cursor, ct)
            : Task.FromResult(Problems.BadRequest(Tr("Нужен положительный идентификатор инцидента."))));
        incidents.MapGet("/by-event/{eventId}", (long eventId, string? cursor, IncidentReadService read, CancellationToken ct) => eventId > 0
            ? read.DetailAsync(eventId, byEvent: true, cursor, ct)
            : Task.FromResult(Problems.BadRequest(Tr("Нужен положительный идентификатор события."))));
    }

    static Task<IResult> ListAsync(string? since, string? until, string? server, string? service, bool? open,
        IncidentReadService read, CancellationToken ct)
    {
        if (!OptionalDate(since, out var from) || !OptionalDate(until, out var to))
            return Task.FromResult(Problems.BadRequest(Tr("since и until задаются временем RFC 3339 с часовым поясом.")));
        if (server is not null && !ServerCodes.IsValid(server))
            return Task.FromResult(Problems.BadRequest(Tr("Укажите код сервера в server.")));
        if (service is not null && (service.Length is < 1 or > 2048 || service != service.Trim() || service.Any(char.IsControl)))
            return Task.FromResult(Problems.BadRequest(Tr("service должно содержать от 1 до 2048 знаков без пробелов по краям.")));
        return read.ListAsync(from, to, server, service, open, ct);
    }

    static readonly string[] DateFormats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];

    static bool OptionalDate(string? value, out DateTimeOffset? date)
    {
        date = null;
        if (value is null) return true;
        if (value.Length is < 20 or > 33 || !(value.EndsWith('Z') || (value[^6] is '+' or '-' && value[^3] == ':'))
            || !DateTimeOffset.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        date = parsed.ToUniversalTime();
        return true;
    }
}
