using System.Text.Json;
using Rynda.Api.Alerts;
using Rynda.Api.Metrics;

namespace Rynda.Api.Notifications;

internal sealed record PrometheusAlertOccurrence(string LabelKey, string State, DateTimeOffset ActiveAt);
internal sealed record PrometheusRuleEvidence(string Key, string Name, TimeSpan Interval, DateTimeOffset EvaluatedAt,
    bool Healthy, IReadOnlyList<PrometheusAlertOccurrence> Alerts);

internal sealed record PrometheusAlertEvidence(DateTimeOffset StartedAt, IReadOnlyList<PrometheusRuleEvidence> Rules)
{
    public PrometheusRuleEvidence? FreshRule(string name, DateTimeOffset at)
    {
        var matches = Rules.Where(r => r.Name == name).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var rule = matches[0];
        var window = rule.Interval * 2;
        return rule.Healthy && rule.EvaluatedAt - StartedAt >= window && at - rule.EvaluatedAt <= window &&
            rule.EvaluatedAt - at <= TimeSpan.FromSeconds(5) ? rule : null;
    }

    public static async Task<PrometheusAlertEvidence> ReadAsync(PrometheusClient client, CancellationToken ct)
    {
        using var rules = await client.GetAsync("api/v1/rules?type=alert", ct);
        // Читаем время старта после правил: снимок от прежнего процесса не пройдёт проверку свежести.
        using var runtime = await client.GetAsync("api/v1/status/runtimeinfo", ct);
        return PrometheusClient.Parse(() => new PrometheusAlertEvidence(
            runtime.RootElement.GetProperty("data").GetProperty("startTime").GetDateTimeOffset(),
            rules.RootElement.GetProperty("data").GetProperty("groups").EnumerateArray()
                .SelectMany(ReadGroup).ToArray()));
    }

    static IEnumerable<PrometheusRuleEvidence> ReadGroup(JsonElement group)
    {
        var seconds = group.GetProperty("interval").GetDouble();
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > TimeSpan.MaxValue.TotalSeconds / 4)
            throw new FormatException(Tr("Некорректный интервал правил Prometheus"));
        var interval = TimeSpan.FromSeconds(seconds);
        var file = Text(group, "file");
        var groupName = Text(group, "name");
        foreach (var rule in group.GetProperty("rules").EnumerateArray())
        {
            if (Text(rule, "type") != "alerting") continue;
            var name = Text(rule, "name");
            var key = JsonSerializer.Serialize(new[] { file, groupName, name });
            yield return new PrometheusRuleEvidence(key, name, interval, rule.GetProperty("lastEvaluation").GetDateTimeOffset(),
                Text(rule, "health") == "ok", rule.GetProperty("alerts").EnumerateArray().Select(ReadAlert).ToArray());
        }
    }

    static PrometheusAlertOccurrence ReadAlert(JsonElement alert)
    {
        var state = Text(alert, "state");
        if (state is not ("firing" or "pending" or "inactive")) throw new FormatException(Tr("Некорректное состояние алерта Prometheus"));
        var labels = alert.GetProperty("labels").EnumerateObject().ToDictionary(x => x.Name,
            x => x.Value.GetString() ?? throw new FormatException(Tr("Отсутствует значение метки Prometheus")), StringComparer.Ordinal);
        return new PrometheusAlertOccurrence(AlertReadService.LabelKey(labels), state,
            alert.GetProperty("activeAt").GetDateTimeOffset());
    }

    static string Text(JsonElement item, string name) => item.GetProperty(name).GetString() is { Length: > 0 } value
        ? value : throw new FormatException(Tr("В ответе Prometheus отсутствует обязательное поле"));
}
