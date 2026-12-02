using System.Globalization;
using Rynda.Client;

namespace Rynda.App;

public static class IncidentNotificationRoute
{
    public static string Create(Uri api, long eventId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);
        return Prefix(api) + eventId.ToString(CultureInfo.InvariantCulture);
    }

    public static long? ReadEventId(Uri api, string? data)
    {
        var prefix = Prefix(api);
        return data is not null && data.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(data.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var eventId)
            && eventId > 0 ? eventId : null;
    }

    static string Prefix(Uri api) => $"rynda://incident/{ApiFiles.Suffix(api)}/";
}
