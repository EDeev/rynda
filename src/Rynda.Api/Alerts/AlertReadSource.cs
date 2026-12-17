using System.Text.Json;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Alerts;

public sealed record AlertmanagerAlert(string Fingerprint, DateTimeOffset StartsAt, DateTimeOffset EndsAt,
    IReadOnlyDictionary<string, string> Labels, IReadOnlyDictionary<string, string>? Annotations, AlertmanagerAlertStatus Status);

public sealed record AlertmanagerAlertStatus(string State, IReadOnlyList<string> SilencedBy, IReadOnlyList<string> InhibitedBy);

public static class AlertReadSource
{
    public static async Task<IReadOnlyList<AlertmanagerAlert>> GetAlertmanagerAlertsAsync(Alertmanager alertmanager, CancellationToken ct)
    {
        using var doc = await alertmanager.GetAsync("api/v2/alerts", ct);
        return Alertmanager.Parse(() =>
        {
            var items = doc.RootElement.EnumerateArray().Select(ReadAlert).ToArray();
            if (items.DistinctBy(a => a.Fingerprint, StringComparer.Ordinal).Count() != items.Length)
                throw new FormatException(Tr("Повторяющийся идентификатор алерта."));
            return items;
        });
    }

    internal static async Task<IReadOnlyList<AlertSilence>> ActiveSilencesAsync(Alertmanager alertmanager, CancellationToken ct)
    {
        using var doc = await alertmanager.GetAsync("api/v2/silences", ct);
        return Alertmanager.Parse(() => doc.RootElement.EnumerateArray().Select(ReadSilence)
            .Where(s => s.State is "active" or "pending").OrderBy(s => s.EndsAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray());
    }

    internal static async Task<IReadOnlyList<PrometheusAlert>> CurrentAlertsAsync(PrometheusClient prom, CancellationToken ct)
    {
        using var doc = await prom.GetAsync("api/v1/alerts", ct);
        return PrometheusClient.Parse(() => doc.RootElement.GetProperty("data").GetProperty("alerts").EnumerateArray()
            .Select(a => new PrometheusAlert(ReadLabels(a), StringField(a, "state"), a.GetProperty("activeAt").GetDateTimeOffset(),
                OptionalStringMap(a, "annotations"))).ToArray());
    }

    internal static async Task<IReadOnlyList<AlertRuleStatus>> RulesAsync(PrometheusClient prom, CancellationToken ct)
    {
        using var doc = await prom.GetAsync("api/v1/rules?type=alert", ct);
        return PrometheusClient.Parse(() => doc.RootElement.GetProperty("data").GetProperty("groups").EnumerateArray()
            .SelectMany(g => g.GetProperty("rules").EnumerateArray())
            .Where(r => StringField(r, "type") == "alerting").Select(ReadRule).ToArray());
    }

    /* Правило - служба, за которой оно следит (пояснение rynda_service) */
    internal static async Task<IReadOnlyDictionary<string, string>> RuleServicesAsync(PrometheusClient prom, CancellationToken ct)
    {
        using var doc = await prom.GetAsync("api/v1/rules?type=alert", ct);
        return PrometheusClient.Parse(() => doc.RootElement.GetProperty("data").GetProperty("groups").EnumerateArray()
            .SelectMany(g => g.GetProperty("rules").EnumerateArray()).Where(r => StringField(r, "type") == "alerting")
            .Select(r => (Name: StringField(r, "name"), Service: OptionalStringMap(r, "annotations")?.GetValueOrDefault("rynda_service")))
            .Where(r => !string.IsNullOrWhiteSpace(r.Service)).DistinctBy(r => r.Name, StringComparer.Ordinal)
            .ToDictionary(r => r.Name, r => r.Service!, StringComparer.Ordinal));
    }

    internal static AlertSilence ReadSilence(JsonElement item)
    {
        var state = StringField(item.GetProperty("status"), "state");
        if (state is not ("active" or "pending" or "expired")) throw new FormatException(Tr("Неизвестное состояние заглушки."));
        var matchers = item.GetProperty("matchers").EnumerateArray().Select(m => new SilenceMatcher(StringField(m, "name"),
            m.GetProperty("value").GetString() ?? throw new FormatException(Tr("Нет значения метки заглушки.")),
            m.GetProperty("isRegex").GetBoolean(), !m.TryGetProperty("isEqual", out var equal) || equal.GetBoolean())).ToArray();
        if (matchers.Length == 0) throw new FormatException(Tr("Нет меток заглушки."));
        return new AlertSilence(Alertmanager.ReadId(item, "id"), matchers, OptionalString(item, "comment") ?? "",
            OptionalString(item, "createdBy") ?? "", item.GetProperty("startsAt").GetDateTimeOffset(),
            item.GetProperty("endsAt").GetDateTimeOffset(), state);
    }

    static AlertmanagerAlert ReadAlert(JsonElement item)
    {
        var status = item.GetProperty("status");
        var state = StringField(status, "state");
        if (state is not ("active" or "suppressed" or "unprocessed")) throw new FormatException(Tr("Неизвестное состояние алерта."));
        var startsAt = item.GetProperty("startsAt").GetDateTimeOffset();
        var endsAt = item.GetProperty("endsAt").GetDateTimeOffset();
        if (startsAt <= DateTimeOffset.MinValue || endsAt < startsAt) throw new FormatException(Tr("Неверный период действия алерта."));
        return new AlertmanagerAlert(StringField(item, "fingerprint"), startsAt, endsAt, ReadLabels(item), OptionalStringMap(item, "annotations"),
            new AlertmanagerAlertStatus(state, Strings(status, "silencedBy"), Strings(status, "inhibitedBy")));
    }

    static AlertRuleStatus ReadRule(JsonElement item)
    {
        var name = StringField(item, "name");
        /* Описание и порог словами - из пояснений самого правила (description, threshold). Нет их - summary и выражение PromQL */
        var notes = OptionalStringMap(item, "annotations");
        var description = notes?.GetValueOrDefault("description") ?? notes?.GetValueOrDefault("summary") ?? "";
        var threshold = notes?.GetValueOrDefault("threshold") ?? OptionalString(item, "query") ?? "";
        var duration = item.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
        if (!double.IsFinite(duration) || duration < 0) throw new FormatException(Tr("Неверная длительность правила."));
        return new AlertRuleStatus(name, OptionalString(item, "state") ?? "inactive", OptionalString(item, "health"),
            OptionalStringMap(item, "labels")?.GetValueOrDefault("severity") ?? "warning", description, threshold, duration, 0);
    }

    static IReadOnlyDictionary<string, string> ReadLabels(JsonElement item)
    {
        var labels = StringMap(item.GetProperty("labels"));
        if (string.IsNullOrWhiteSpace(labels.GetValueOrDefault("alertname"))) throw new FormatException(Tr("Алерт без имени правила."));
        return labels;
    }

    static IReadOnlyDictionary<string, string>? OptionalStringMap(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? StringMap(value) : null;

    static IReadOnlyDictionary<string, string> StringMap(JsonElement value) => value.EnumerateObject().ToDictionary(p => p.Name,
        p => p.Value.GetString() ?? throw new FormatException(Tr("Нет значения метки.")), StringComparer.Ordinal);

    static string StringField(JsonElement item, string name) => item.GetProperty(name).GetString() is { Length: > 0 } value
        ? value : throw new FormatException(Tr("Нет обязательной строки."));

    static string? OptionalString(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.GetString() : null;

    static string[] Strings(JsonElement item, string name) => item.GetProperty(name).EnumerateArray()
        .Select(value => value.GetString() ?? throw new FormatException(Tr("Нет значения идентификатора."))).ToArray();
}

internal sealed record PrometheusAlert(IReadOnlyDictionary<string, string> Labels, string State, DateTimeOffset ActiveAt,
    IReadOnlyDictionary<string, string>? Annotations);
