using System.Text.Json.Serialization;

namespace Rynda.Core;

public sealed record IncidentsResponse(DateTimeOffset At, DateTimeOffset Since, DateTimeOffset Until,
    IReadOnlyList<IncidentSummary> Incidents, IncidentCoverage Coverage);

public sealed record IncidentDetailResponse(DateTimeOffset At, IncidentSummary Incident,
    IReadOnlyList<IncidentTimelineEvent> Timeline, IncidentCoverage Coverage, long? RequestedId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/* Восстановление подтверждено в ConfirmedAt. Точное время конца и длительность могут остаться неизвестны. */
public sealed record IncidentSummary(long Id, string Title, string? Server, string? Service, DateTimeOffset StartedAt,
    DateTimeOffset? ResolvedAt, string State, long? DurationSeconds, int Repeats, DateTimeOffset? ConfirmedAt = null,
    DateTimeOffset? LastObservedAt = null);

public sealed record IncidentTimelineEvent(long Id, string Status, string Rule, string? Severity, string? Summary,
    DateTimeOffset At, DateTimeOffset ReceivedAt, bool TimeKnown = true, bool IsRepeat = false);

public sealed record IncidentCoverage(DateTimeOffset? MonitoringSince, DateTimeOffset? LastObservedAt,
    IReadOnlyList<IncidentGap> Gaps);

public sealed record IncidentGap(DateTimeOffset From, DateTimeOffset To, string Reason);
