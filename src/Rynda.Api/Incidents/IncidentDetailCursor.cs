using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rynda.Api.Incidents;

internal sealed record IncidentDetailCursor(DateTimeOffset At, int Offset, DateTimeOffset? LastPoll, string Revision)
{
    internal const int PageSize = 256;

    public static IncidentDetailCursor? Parse(string value)
    {
        if (value.Length > 120) return null;
        var parts = value.Split('.');
        if (parts is not [var ticks, var offset, var lastPoll, var revision] || revision.Length != 64 || !revision.All(Uri.IsHexDigit)
            || !IsTime(ticks, out var utcTicks) || !IsTime(lastPoll, out var pollTicks)
            || !int.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out var skip)
            || skip < PageSize || skip > int.MaxValue - PageSize || skip % PageSize != 0)
            return null;
        return new IncidentDetailCursor(new DateTimeOffset(utcTicks, TimeSpan.Zero), skip,
            pollTicks == 0 ? null : new DateTimeOffset(pollTicks, TimeSpan.Zero), revision);
    }

    static bool IsTime(string value, out long ticks) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ticks)
        && ticks >= DateTimeOffset.MinValue.Ticks && ticks <= DateTimeOffset.MaxValue.Ticks;

    public static string Format(DateTimeOffset at, int offset, DateTimeOffset? lastPoll, string revision) =>
        FormattableString.Invariant($"{at.UtcTicks}.{offset}.{lastPoll?.UtcTicks ?? 0}.{revision}");

    public static string Stamp<T>(T snapshot) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
}
