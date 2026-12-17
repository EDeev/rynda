namespace Rynda.Core;

public sealed record AlertsResponse(DateTimeOffset At, IReadOnlyList<AlertStatus> Firing, IReadOnlyList<AlertStatus> Pending,
    IReadOnlyList<AlertStatus> Silenced, IReadOnlyList<AlertSilence> Silences, int RuleCount, int TargetsUp, int TargetsTotal,
    IReadOnlyList<AlertTargetStatus> TargetsDown, IReadOnlyList<AlertCertificateStatus> Certs, IReadOnlyList<string> Nodes,
    IReadOnlyList<string> Instances);

/* Server - код сервера, о котором алерт: метки в Prometheus у всех свои, и клиенту их не разобрать. null - прежний API или сервера нет */
public sealed record AlertStatus(string Rule, string Severity, string Target, IReadOnlyDictionary<string, string> Labels,
    string Summary, DateTimeOffset Since, double? ForSeconds, string? Server = null);

public sealed record AlertTargetStatus(string Job, string Instance, string Server);

public sealed record AlertCertificateStatus(string Host, string Url, DateTimeOffset ExpiresAt, int Days);

/* ItemsKnown - сервер сам сказал, чьё каждое событие (Item). false - сервер старше 2.0 или старый снимок */
public sealed record AlertHistoryResponse(int Days, int StepSeconds, DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<AlertHistoryEvent> Events, int? MissingMinutes = null, bool ItemsKnown = false);

/* Item - номер службы или сайта (ServiceStatus.Id, SiteStatus.Id), которому принадлежит событие; null - ни к чему из списка */
public sealed record AlertHistoryEvent(string Rule, string Target, string Severity, DateTimeOffset Start, DateTimeOffset End,
    bool Open, bool HasGaps = false, string? Item = null);

public sealed record AlertRulesResponse(DateTimeOffset At, IReadOnlyList<AlertRuleStatus> Rules, int? HistoryMissingMinutes = null);

public sealed record AlertRuleStatus(string Name, string State, string? Health, string Severity, string Description,
    string Threshold, double ForSeconds, int Hits30Days);
