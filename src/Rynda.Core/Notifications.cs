using System.Text.Json.Serialization;

namespace Rynda.Core;

public sealed record PushRegistrationRequest([property: JsonRequired] string? FcmToken,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Firing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Resolved = null);

public sealed record NotificationEvent(long Id, string Fingerprint, string AlertName, string Status,
    string? Server, string? Service, string? Severity, string Title, string Body, bool Silent,
    DateTimeOffset StartsAt, DateTimeOffset? EndsAt);
