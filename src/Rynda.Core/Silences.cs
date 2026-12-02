using System.Text.Json.Serialization;

namespace Rynda.Core;

public sealed record AlertSilence(string Id, IReadOnlyList<SilenceMatcher> Matchers, string Comment, string CreatedBy,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, string State);

public sealed record SilenceMatcher(string Name, string Value, bool IsRegex, bool IsEqual);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateSilenceRequest(string Target, double Hours, string Reason,
    IReadOnlyDictionary<string, string>? Labels = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtendSilenceRequest(double Hours, string Reason);

public sealed record CreatedSilences(IReadOnlyList<string> Ids);

public sealed record ExtendedSilence(string Id);
