using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Incidents(TextWriter o, Fetched<IncidentsResponse> f, string? reason, CliEnvironment env)
    {
        var response = f.Value;
        Header(o, Tr("Инциденты"), f.Origin, f.At, reason, env);
        o.WriteLine(Tr($"Период с {When(response.Since, env)} по {When(response.Until, env)}"));
        if (response.Incidents.Count == 0) o.WriteLine(Tr("За этот период инциденты не зарегистрированы."));

        foreach (var incident in response.Incidents)
        {
            var span = incident.State == "open" ? Tr($"с {IncidentTime(incident.StartedAt, env)}") : IncidentSpan(incident, env);
            var repeats = incident.Repeats > 0 ? Tr($" · повторов {incident.Repeats}") : "";
            var duration = incident.DurationSeconds is >= 0 and var seconds ? IncidentDuration(seconds) : Tr("длительность неизвестна");
            o.WriteLine($"#{incident.Id} {IncidentStatus(incident.State)} · {IncidentTarget(incident, " / ")} · {span}{repeats} · {duration}");
        }

        foreach (var gap in response.Coverage.Gaps.OrderBy(gap => gap.From).ThenBy(gap => gap.To))
            o.WriteLine(Tr($"⚠ Нет данных с {IncidentTime(gap.From, env)} по {IncidentTime(gap.To, env)}"));
    }

    public static void Incident(TextWriter o, Fetched<IncidentDetailResponse> f, string? reason, CliEnvironment env)
    {
        var response = f.Value;
        var incident = response.Incident;
        Header(o, Tr($"Инцидент #{incident.Id}"), f.Origin, f.At, reason, env);
        if (response.RequestedId is { } previous) o.WriteLine(Tr($"Открыт по старому номеру #{previous}"));
        o.WriteLine($"{IncidentTarget(incident, " · ")} · {IncidentStatus(incident.State)}");

        var span = IncidentSpan(incident, env);
        var elapsed = IncidentEnd(incident) is { } end && end >= incident.StartedAt
            ? $" · {IncidentDuration((end - incident.StartedAt).Ticks / TimeSpan.TicksPerSecond)}" : "";
        o.WriteLine(Tr($"Интервал наблюдения {span}{elapsed} · повторов {incident.Repeats}"));
        o.WriteLine(response.Coverage.Gaps.Count == 0 && incident.DurationSeconds is >= 0 and var seconds
            ? Tr($"Подтверждённый простой · {IncidentDuration(seconds)}")
            : Tr("Точное время простоя неизвестно"));

        var multipleRules = response.Timeline.Select(step => step.Rule).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var steps = response.Timeline.Select(step => (At: step.At, Kind: 1, Order: step.Id,
            Text: $"{IncidentTime(step.At, env)} {IncidentStep(step, multipleRules)}"));
        var gaps = response.Coverage.Gaps.Select(gap => (At: gap.From, Kind: 0, Order: gap.To.UtcTicks,
            Text: Tr($"⚠ {IncidentRange(gap.From, gap.To, env)} Нет данных")));
        o.WriteLine();
        foreach (var row in steps.Concat(gaps).OrderBy(item => item.At).ThenBy(item => item.Kind).ThenBy(item => item.Order))
            o.WriteLine(row.Text);
    }

    static string IncidentStatus(string state) => state switch
    {
        "open" => Tr("Не работает"),
        "resolved" => Tr("Восстановлен"),
        _ => Tr("Состояние неизвестно"),
    };

    static string IncidentTarget(IncidentSummary incident, string separator)
    {
        var target = Safe(string.IsNullOrWhiteSpace(incident.Service) ? incident.Title : incident.Service);
        return string.IsNullOrWhiteSpace(incident.Server) ? target : target + separator + Safe(incident.Server);
    }

    static DateTimeOffset? IncidentEnd(IncidentSummary incident) =>
        incident.ResolvedAt ?? incident.ConfirmedAt ?? incident.LastObservedAt;

    static string IncidentSpan(IncidentSummary incident, CliEnvironment env) =>
        IncidentEnd(incident) is { } end && end >= incident.StartedAt
            ? IncidentRange(incident.StartedAt, end, env)
            : incident.State == "open" ? Tr($"с {IncidentTime(incident.StartedAt, env)}") : Tr($"начало в {IncidentTime(incident.StartedAt, env)}");

    static string IncidentRange(DateTimeOffset start, DateTimeOffset end, CliEnvironment env) =>
        $"{IncidentTime(start, env)}–{IncidentTime(end, env)}";

    static string IncidentTime(DateTimeOffset time, CliEnvironment env)
    {
        var local = TimeZoneInfo.ConvertTime(time, env.Zone);
        var today = TimeZoneInfo.ConvertTime(env.Time.GetUtcNow(), env.Zone).Date;
        return local.Date == today ? local.ToString("HH:mm", Culture) : When(time, env);
    }

    static string IncidentDuration(long seconds)
    {
        var parts = new List<string>();
        if (seconds >= 86_400) parts.Add(Tr($"{seconds / 86_400} д"));
        if (seconds % 86_400 >= 3_600) parts.Add(Tr($"{seconds % 86_400 / 3_600} ч"));
        if (seconds % 3_600 >= 60) parts.Add(Tr($"{seconds % 3_600 / 60} мин"));
        if (seconds % 60 != 0 || parts.Count == 0) parts.Add(Tr($"{seconds % 60} с"));
        return string.Join(' ', parts);
    }

    static string IncidentStep(IncidentTimelineEvent step, bool multipleRules)
    {
        var text = step.Status switch
        {
            "firing" when step.IsRepeat => Tr("Сбой повторился"),
            "firing" when !string.IsNullOrWhiteSpace(step.Summary) => Safe(step.Summary),
            "firing" => Tr($"Сработал алерт {Safe(step.Rule)}"),
            "resolved" when !step.TimeKnown => Tr("Восстановление подтверждено · точное время неизвестно"),
            "resolved" => Tr("Восстановление подтверждено"),
            _ => Tr($"Событие {Safe(step.Status)}"),
        };
        return multipleRules && (step.Status != "firing" || step.IsRepeat || !string.IsNullOrWhiteSpace(step.Summary))
            ? $"{text} · {Safe(step.Rule)}" : text;
    }
}
