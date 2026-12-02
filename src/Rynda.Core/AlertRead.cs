namespace Rynda.Core;

public sealed record AlertsResponse(DateTimeOffset At, IReadOnlyList<AlertStatus> Firing, IReadOnlyList<AlertStatus> Pending,
    IReadOnlyList<AlertStatus> Silenced, IReadOnlyList<AlertSilence> Silences, int RuleCount, int TargetsUp, int TargetsTotal,
    IReadOnlyList<AlertTargetStatus> TargetsDown, IReadOnlyList<AlertCertificateStatus> Certs, IReadOnlyList<string> Nodes,
    IReadOnlyList<string> Instances);

public sealed record AlertStatus(string Rule, string Severity, string Target, IReadOnlyDictionary<string, string> Labels,
    string Summary, DateTimeOffset Since, double? ForSeconds);

public sealed record AlertTargetStatus(string Job, string Instance, string Server);

public sealed record AlertCertificateStatus(string Host, string Url, DateTimeOffset ExpiresAt, int Days);

public sealed record AlertHistoryResponse(int Days, int StepSeconds, DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<AlertHistoryEvent> Events, int? MissingMinutes = null);

public sealed record AlertHistoryEvent(string Rule, string Target, string Severity, DateTimeOffset Start, DateTimeOffset End,
    bool Open, bool HasGaps = false);

public sealed record AlertRulesResponse(DateTimeOffset At, IReadOnlyList<AlertRuleStatus> Rules, int? HistoryMissingMinutes = null);

public sealed record AlertRuleStatus(string Name, string State, string? Health, string Severity, string Description,
    string Threshold, double ForSeconds, int Hits30Days);
