using Rynda.Client;
using Rynda.Core;

namespace Rynda.Cli;

static partial class Format
{
    public static void Alerts(TextWriter o, Fetched<AlertsResponse> f, string? reason, CliEnvironment env)
    {
        Header(o, "Алерты", f.Origin, f.At, reason, env);
        var response = f.Value;
        o.WriteLine($"Срабатывают {response.Firing.Count} · ожидают {response.Pending.Count} · заглушены {response.Silenced.Count} · правил {response.RuleCount}");
        WriteAlerts("Сработали", response.Firing);
        WriteAlerts("Ожидают срабатывания", response.Pending);
        WriteAlerts("Заглушены", response.Silenced);

        o.WriteLine($"Цели мониторинга отвечают: {response.TargetsUp} из {response.TargetsTotal}");
        foreach (var target in response.TargetsDown)
            o.WriteLine($"  ✗ {Safe(target.Job)} · {Safe(target.Instance)} {Safe(target.Server)}".TrimEnd());
        if (response.Certs.Count > 0)
        {
            o.WriteLine("Сертификаты");
            foreach (var cert in response.Certs)
                o.WriteLine($"  {Safe(cert.Host)} · до {When(cert.ExpiresAt, env)} ({cert.Days} дн.)");
        }
        if (response.Silences.Count > 0)
        {
            o.WriteLine("Заглушки Alertmanager");
            WriteSilences(o, response.Silences, env);
        }
        if (response.Nodes.Count > 0) o.WriteLine($"Узлы: {string.Join(", ", response.Nodes.Select(Safe))}");
        if (response.Instances.Count > 0) o.WriteLine($"Цели для заглушек: {string.Join(", ", response.Instances.Select(Safe))}");

        void WriteAlerts(string label, IReadOnlyList<AlertStatus> alerts)
        {
            if (alerts.Count == 0) return;
            o.WriteLine(label);
            foreach (var alert in alerts)
            {
                var detail = string.IsNullOrWhiteSpace(alert.Summary) ? "" : $" — {Safe(alert.Summary)}";
                o.WriteLine($"  {Safe(alert.Rule)} · {Safe(alert.Severity)} · {Safe(alert.Target)} · с {When(alert.Since, env)}{detail}");
            }
        }
    }

    public static void AlertHistory(TextWriter o, Fetched<AlertHistoryResponse> f, string? reason, CliEnvironment env)
    {
        Header(o, $"История алертов за {f.Value.Days} дн.", f.Origin, f.At, reason, env);
        o.WriteLine($"{When(f.Value.From, env)} — {When(f.Value.To, env)} · шаг {f.Value.StepSeconds} с");
        WriteHistoryCoverage(o, f.Value.MissingMinutes);
        if (f.Value.Events.Count == 0) o.WriteLine("Срабатывания за этот период не наблюдались.");
        foreach (var alarm in f.Value.Events)
        {
            var end = alarm.Open ? "наблюдался на последней минуте" : $"наблюдения до {When(alarm.End, env)}";
            var gap = alarm.HasGaps ? " · есть пропуски" : "";
            o.WriteLine($"  {Safe(alarm.Rule)} · {Safe(alarm.Severity)} · {Safe(alarm.Target)} · с {When(alarm.Start, env)} · {end}{gap}");
        }
    }

    public static void AlertRules(TextWriter o, Fetched<AlertRulesResponse> f, string? reason, CliEnvironment env)
    {
        Header(o, "Правила мониторинга", f.Origin, f.At, reason, env);
        WriteHistoryCoverage(o, f.Value.HistoryMissingMinutes);
        if (f.Value.Rules.Count == 0) o.WriteLine("Правил нет.");
        foreach (var rule in f.Value.Rules)
        {
            var health = rule.Health is { Length: > 0 } ? $" · проверка {Safe(rule.Health)}" : "";
            var threshold = rule.Threshold.Length > 0 ? $" · порог {Safe(rule.Threshold)}" : "";
            o.WriteLine($"  {Safe(rule.Name)} · {Safe(rule.State)} · {Safe(rule.Severity)}{health}{threshold} · задержка {rule.ForSeconds:0.#} с · наблюдавшихся периодов за 30 дн. {rule.Hits30Days}");
            if (rule.Description.Length > 0) o.WriteLine($"    {Safe(rule.Description)}");
        }
    }

    static void WriteHistoryCoverage(TextWriter o, int? missingMinutes)
    {
        if (missingMinutes is null) o.WriteLine("Полнота данных истории неизвестна.");
        else if (missingMinutes > 0) o.WriteLine($"Минут без подтверждения работы Prometheus — {missingMinutes}.");
    }

    public static void Silences(TextWriter o, Fetched<IReadOnlyList<AlertSilence>> f, string? reason, CliEnvironment env)
    {
        Header(o, "Заглушки Alertmanager", f.Origin, f.At, reason, env);
        if (f.Value.Count == 0) o.WriteLine("Действующих и запланированных заглушек нет.");
        WriteSilences(o, f.Value, env);
    }

    static void WriteSilences(TextWriter o, IReadOnlyList<AlertSilence> silences, CliEnvironment env)
    {
        foreach (var silence in silences)
        {
            var state = silence.State switch { "active" => "действует", "pending" => "запланирована", _ => Safe(silence.State) };
            o.WriteLine($"  {Safe(silence.Id)} · {state} · {When(silence.StartsAt, env)} — {When(silence.EndsAt, env)}");
            var matchers = silence.Matchers.Select(Matcher);
            o.WriteLine($"    {string.Join(", ", matchers)} · {Safe(silence.Comment)} ({Safe(silence.CreatedBy)})");
        }
    }

    static string Matcher(SilenceMatcher matcher)
    {
        var comparison = (matcher.IsEqual, matcher.IsRegex) switch
        {
            (true, false) => "=",
            (true, true) => "=~",
            (false, false) => "!=",
            _ => "!~",
        };
        return $"{Safe(matcher.Name)}{comparison}{Safe(matcher.Value)}";
    }
}
