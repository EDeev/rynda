using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Api.Incidents;
using Rynda.Api.Metrics;

namespace Rynda.Api.Notifications;

internal sealed class AlertStateChanges(RyndaDb db, IOptions<NotificationOptions> options)
{
    const int StateId = 1;

    public async Task ApplyAsync(IReadOnlyList<AlertmanagerAlert> snapshot, DateTimeOffset sourceStartedAt,
        DateTimeOffset at, CancellationToken ct, bool interrupted = false, PrometheusAlertEvidence? evidence = null, PromLayout? layout = null)
    {
        at = DatabaseTime(at);
        sourceStartedAt = DatabaseTime(sourceStartedAt);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await IncidentProjector.LockAsync(db, ct);

        var state = await db.AlertPollStates.FindAsync([StateId], ct);
        if (state is not null && at <= state.LastSuccessfulAt) return;

        var baseline = state is null;
        var lastSuccessful = state?.LastSuccessfulAt ?? at;
        if (state is null)
        {
            state = new AlertPollState { Id = StateId, FirstSuccessfulAt = at };
            db.AlertPollStates.Add(state);
        }
        else
        {
            var sourceRestarted = state.AlertmanagerStartedAt != sourceStartedAt;
            var pollMissed = at - state.LastSuccessfulAt > options.Value.PollInterval * 2;
            interrupted |= sourceRestarted || pollMissed;
            if (interrupted)
                db.DataGaps.Add(new DataGap
                {
                    StartedAt = state.LastSuccessfulAt,
                    EndedAt = at,
                    Reason = sourceRestarted ? "alertmanager_restarted" : "alert_poll_interrupted",
                });
        }

        var tracked = await db.ObservedAlerts.Include(x => x.AlertEvent).ToDictionaryAsync(x => x.Fingerprint, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var notifications = new List<AlertEvent>();
        DateTimeOffset? unknownFrom = null;
        var prometheusStarted = evidence is null ? (DateTimeOffset?)null : DatabaseTime(evidence.StartedAt);

        foreach (var alert in snapshot)
        {
            // Без имени правила алерт нельзя ни описать, ни сверить с Prometheus — пропускаем, а не роняем весь опрос.
            if (!alert.Labels.TryGetValue("alertname", out var alertName) || string.IsNullOrWhiteSpace(alertName)) continue;
            seen.Add(alert.Fingerprint);
            tracked.TryGetValue(alert.Fingerprint, out var observation);
            var startsAt = DatabaseTime(alert.StartsAt);
            var labelKey = AlertReadService.LabelKey(alert.Labels);
            var rule = evidence?.FreshRule(alertName, at);
            var matching = rule?.Alerts.Where(a => a.LabelKey == labelKey).Take(2).ToArray();
            var activeAt = matching is [{ State: "firing" } firing] && firing.ActiveAt > DateTimeOffset.MinValue &&
                firing.ActiveAt <= startsAt ? DatabaseTime(firing.ActiveAt) : (DateTimeOffset?)null;
            var changedStart = observation is not null && startsAt > observation.SourceStartsAt;
            var sameRule = observation is not null && rule is not null && observation.PrometheusRuleKey == rule.Key &&
                observation.PrometheusLabelKey == labelKey;
            // Без прежней привязки новое срабатывание доказывают порядок событий и непрерывность обоих источников.
            var newerUnboundOccurrence = observation is { PrometheusRuleKey: null, LastObservedAt: { } lastObserved } &&
                observation.AlertmanagerStartedAt == sourceStartedAt && prometheusStarted < observation.SourceStartsAt &&
                prometheusStarted < lastObserved && activeAt > lastObserved;
            var newerOccurrence = changedStart && (newerUnboundOccurrence || sameRule &&
                observation!.PrometheusStartedAt == prometheusStarted && activeAt > observation.PrometheusActiveAt);
            if (observation is null || newerOccurrence)
            {
                // Закрытое событие нельзя открыть повтором. Незакрытая старая запись остаётся частью истории.
                var previous = await db.AlertEvents.Where(x => x.Fingerprint == alert.Fingerprint && x.StartsAt == startsAt)
                    .ToListAsync(ct);
                if (previous.Any(x => x.Status == "resolved")) continue;

                var storedFiring = previous.SingleOrDefault();
                var alertEvent = storedFiring ?? MakeFiring(alert, startsAt, at, layout ?? PromLayout.Default);
                if (observation is null)
                {
                    observation = new ObservedAlert { Fingerprint = alert.Fingerprint, AlertEvent = alertEvent, SourceStartsAt = startsAt };
                    db.ObservedAlerts.Add(observation);
                }
                else
                {
                    // Новое срабатывание доказано, но между опросами момент завершения старого неизвестен.
                    observation.UnknownSince ??= lastSuccessful;
                    FinishUnknown(observation);
                    RecordResolution(observation, at, null, notifications, notify: false);
                    observation.AlertEvent = alertEvent;
                    observation.FiringConsidered = false;
                    observation.NotifyResolution = false;
                }
                if (storedFiring is null) db.AlertEvents.Add(alertEvent);
            }

            var bindContinuousOrNew = observation.PrometheusRuleKey is null &&
                (!changedStart || activeAt <= observation.SourceStartsAt || newerOccurrence);
            var attachEvidence = activeAt is not null && (bindContinuousOrNew ||
                sameRule && (observation.PrometheusStartedAt != prometheusStarted ||
                    newerOccurrence || observation.PrometheusActiveAt == activeAt));
            if (attachEvidence)
            {
                observation.PrometheusRuleKey = rule!.Key;
                observation.PrometheusLabelKey = labelKey;
                observation.PrometheusStartedAt = prometheusStarted;
                observation.PrometheusActiveAt = activeAt;
                if (startsAt > observation.SourceStartsAt) observation.SourceStartsAt = startsAt;
            }

            if (!changedStart || attachEvidence)
            {
                observation.LastObservedAt = at;
                observation.AlertmanagerStartedAt = sourceStartedAt;
                FinishUnknown(observation);
            }
            else
            {
                observation.UnknownSince ??= lastSuccessful;
            }
            observation.FirstMissingAt = null;
            if (alert.Status.State == "active" && !observation.FiringConsidered)
            {
                observation.FiringConsidered = true;
                observation.NotifyResolution = !baseline;
                if (!baseline) notifications.Add(observation.AlertEvent);
            }
        }

        foreach (var observation in tracked.Values)
        {
            if (seen.Contains(observation.Fingerprint)) continue;
            var rule = evidence?.FreshRule(observation.AlertEvent.AlertName, at);
            var confirmed = rule is not null && observation.PrometheusRuleKey == rule.Key && observation.PrometheusLabelKey is { } labels &&
                rule.EvaluatedAt >= observation.SourceStartsAt &&
                !rule.Alerts.Any(a => a.LabelKey == labels && a.State is ("firing" or "pending"));
            if (!confirmed)
            {
                observation.UnknownSince ??= lastSuccessful;
                observation.FirstMissingAt = null;
                continue;
            }

            var evaluatedAt = DatabaseTime(rule!.EvaluatedAt);
            var prometheusRestarted = observation.PrometheusStartedAt != prometheusStarted;
            if (interrupted || prometheusRestarted) observation.UnknownSince ??= lastSuccessful;
            if (interrupted || observation.FirstMissingAt is null || observation.FirstMissingAt <= prometheusStarted)
            {
                observation.FirstMissingAt = evaluatedAt;
                continue;
            }
            if (evaluatedAt <= observation.FirstMissingAt) continue;

            var endedAt = observation.UnknownSince is null ? observation.FirstMissingAt : null;
            FinishUnknown(observation);
            RecordResolution(observation, at, endedAt, notifications);
            db.ObservedAlerts.Remove(observation);
        }

        if (unknownFrom is { } unknown && unknown < at)
            db.DataGaps.Add(new DataGap { StartedAt = unknown, EndedAt = at, Reason = "alert_state_unknown" });

        if (notifications.Count != 0)
        {
            var recipients = await db.Devices.AsNoTracking().Where(x => x.RevokedAt == null && x.FcmToken != null)
                .Select(x => new { x.Id, x.Push }).ToListAsync(ct);
            foreach (var notification in notifications)
            {
                QueueDelivery(notification, null, at);
                foreach (var device in recipients)
                    if (NotificationPreferences.Allows(device.Push, notification.Status))
                        QueueDelivery(notification, device.Id, at);
            }
        }

        state.LastSuccessfulAt = at;
        state.AlertmanagerStartedAt = sourceStartedAt;
        await db.SaveChangesAsync(ct);
        await IncidentProjector.ProjectPendingAsync(db, ct, pollAt: at);
        await tx.CommitAsync(ct);

        void FinishUnknown(ObservedAlert observation)
        {
            if (observation.UnknownSince is not { } since) return;
            if (unknownFrom is null || since < unknownFrom) unknownFrom = since;
            observation.UnknownSince = null;
        }
    }

    static AlertEvent MakeFiring(AlertmanagerAlert alert, DateTimeOffset startsAt, DateTimeOffset at, PromLayout layout)
    {
        var labels = alert.Labels;
        return new AlertEvent
        {
            Fingerprint = alert.Fingerprint,
            AlertName = labels["alertname"],
            Server = labels.GetValueOrDefault("server") ?? ServerOf(),
            Service = labels.GetValueOrDefault("service") ?? labels.GetValueOrDefault("job"),
            Severity = labels.GetValueOrDefault("severity"),
            Summary = alert.Annotations?.GetValueOrDefault("summary"),
            StartsAt = startsAt,
            ReceivedAt = at,
            Status = "firing",
            Labels = JsonSerializer.Serialize(labels),
        };

        /* Где серверы различаются адресом, сервер есть только у служб на нём: адрес сайта - это не сервер */
        string? ServerOf() => layout.ServerLabel == "instance" && layout.IsProbe(labels.GetValueOrDefault("job", "")) ? null : layout.ServerOf(labels);
    }

    void RecordResolution(ObservedAlert observation, DateTimeOffset at, DateTimeOffset? endedAt,
        List<AlertEvent> notifications, bool notify = true)
    {
        var firing = observation.AlertEvent;
        var resolved = new AlertEvent
        {
            Fingerprint = firing.Fingerprint,
            AlertName = firing.AlertName,
            Server = firing.Server,
            Service = firing.Service,
            Severity = firing.Severity,
            StartsAt = firing.StartsAt,
            EndsAt = endedAt < firing.StartsAt ? firing.StartsAt : endedAt,
            ReceivedAt = at,
            LastSeenAt = observation.LastObservedAt,
            Status = "resolved",
            Labels = firing.Labels,
        };
        db.AlertEvents.Add(resolved);
        if (observation.NotifyResolution && notify) notifications.Add(resolved);
    }

    void QueueDelivery(AlertEvent alertEvent, Guid? deviceId, DateTimeOffset at) =>
        db.AlertNotificationDeliveries.Add(new AlertNotificationDelivery
        {
            AlertEvent = alertEvent,
            DeviceId = deviceId,
            CreatedAt = at,
            NextAttemptAt = at,
        });

    // PostgreSQL хранит timestamptz с точностью до микросекунд. Сравниваем в той же точности.
    static DateTimeOffset DatabaseTime(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
}
