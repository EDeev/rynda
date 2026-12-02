using System.Globalization;
using System.Text.Json;

namespace Rynda.Api.Notifications;

internal sealed record PushPreferences(bool Firing = true, bool Resolved = true);
internal sealed class QuietHours
{
    public string? Start { get; set; }
    public string? End { get; set; }
    public string? TimeZone { get; set; }
}

internal static class NotificationPreferences
{
    public const string QuietHoursKey = "quietHours";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(PushPreferences preferences) => JsonSerializer.Serialize(preferences, Json);

    public static PushPreferences ReadPush(string? json)
    {
        if (json is null) return new();
        try
        {
            return JsonSerializer.Deserialize<PushPreferences>(json, Json) ?? new(false, false);
        }
        catch (JsonException)
        {
            return new(false, false);
        }
    }

    public static bool Allows(string? json, string status)
    {
        var preferences = ReadPush(json);
        return status == "firing" ? preferences.Firing : preferences.Resolved;
    }

    public static bool IsQuiet(string? json, QuietHours? defaultHours, DateTimeOffset at)
    {
        QuietHours? hours;
        try
        {
            hours = json is null ? defaultHours : JsonSerializer.Deserialize<QuietHours>(json, Json);
        }
        catch (JsonException)
        {
            hours = defaultHours;
        }

        if (hours is null || string.IsNullOrWhiteSpace(hours.TimeZone) ||
            !TimeOnly.TryParseExact(hours.Start, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(hours.End, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start == end || !TimeZoneInfo.TryFindSystemTimeZoneById(hours.TimeZone, out var zone))
            return false;

        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        return local.IsBetween(start, end);
    }
}
