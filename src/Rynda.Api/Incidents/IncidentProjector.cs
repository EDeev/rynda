using System.Data;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Data;

namespace Rynda.Api.Incidents;

internal static class IncidentProjector
{
    const long PollLock = 583960704304940168;
    const int StateId = 1;
    const int BatchSize = 256;
    static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(15);

    internal static Task LockAsync(RyndaDb db, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({PollLock})", ct);

    /* Догоняет историю и при выключенном воркере. В обычном GET — одна проверка хвоста
       без блокировки; новые события и их проекция пишутся в одной транзакции опроса. */
    internal static async Task EnsureAsync(RyndaDb db, CancellationToken ct)
    {
        var lastId = await db.IncidentProjectionStates.Where(state => state.Id == StateId)
            .Select(state => state.LastEventId).FirstOrDefaultAsync(ct);
        if (!await db.AlertEvents.AnyAsync(row => row.Id > lastId, ct)) return;

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await LockAsync(db, ct);
        await ProjectPendingAsync(db, ct);
        await transaction.CommitAsync(ct);
    }

    /* Вызывается под замком опроса. Курсор, связи и новые состояния фиксируются вместе. */
    internal static async Task ProjectPendingAsync(RyndaDb db, CancellationToken ct, DateTimeOffset? pollAt = null)
    {
        var state = await db.IncidentProjectionStates.FindAsync([StateId], ct);
        var initialId = state?.LastEventId ?? 0;
        var lastId = initialId;
        while (true)
        {
            var events = await db.AlertEvents.AsNoTracking().Where(row => row.Id > lastId)
                .OrderBy(row => row.Id).Take(BatchSize).ToListAsync(ct);
            if (events.Count == 0) break;

            if (state is null)
            {
                state = new IncidentProjectionState { Id = StateId };
                db.IncidentProjectionStates.Add(state);
            }

            foreach (var alert in events)
            {
                var occurrence = await ApplyEventAsync(db, alert, ct);
                await db.SaveChangesAsync(ct);
                var canonical = alert.Status == "resolved" && occurrence.SourceEventId != alert.Id
                    ? await ReconcileResolutionAsync(db, occurrence, alert, ct)
                    : occurrence.IncidentId;
                canonical = await CorrelateAsync(db, occurrence, canonical, alert.ReceivedAt, ct);
                await UpdateIncidentAsync(db, canonical, ct);
                state.LastEventId = alert.Id;
                await db.SaveChangesAsync(ct);
                lastId = alert.Id;

                // После SQL-переноса связей следующий шаг перечитает актуальные ключи.
                foreach (var entry in db.ChangeTracker.Entries()
                    .Where(entry => entry.Entity is Incident or IncidentOccurrence or IncidentEvent).ToArray())
                    entry.State = EntityState.Detached;
            }
        }

        if (lastId == 0 || (pollAt is null && lastId == initialId)) return;
        var horizon = pollAt ?? await db.AlertPollStates.Where(row => row.Id == StateId)
            .Select(row => (DateTimeOffset?)row.LastSuccessfulAt).SingleOrDefaultAsync(ct);
        if (horizon is { } asOf)
            await ReconcileObservedAsync(db, asOf, catchUp: pollAt is null || initialId == 0, ct);
    }

    static async Task<IncidentOccurrence> ApplyEventAsync(RyndaDb db, AlertEvent alert, CancellationToken ct)
    {
        if (alert.Status == "resolved")
        {
            var firingId = await db.AlertEvents.Where(row => row.Fingerprint == alert.Fingerprint &&
                    row.StartsAt == alert.StartsAt && row.Status == "firing" && row.Id < alert.Id)
                .Select(row => row.Id).SingleOrDefaultAsync(ct);
            if (firingId != 0 && await db.IncidentOccurrences.FindAsync([firingId], ct) is { } previous)
            {
                SetResolution(previous, alert);
                db.IncidentEvents.Add(new IncidentEvent { IncidentId = previous.IncidentId, AlertEventId = alert.Id });
                return previous;
            }
        }

        var cause = IncidentCause.From(alert);
        Incident? incident = null;
        var isRepeat = false;
        if (alert.Status == "firing")
        {
            incident = await FindOverlappingAsync(db, cause, alert, ct);
            if (incident is null && await FindRepeatAsync(db, cause, alert.StartsAt, ct) is { } repeat)
            {
                incident = repeat;
                incident.Flaps++;
                isRepeat = true;
            }
        }
        else
        {
            // Старый полусохранённый resolved сам остаётся в истории. Он не служит доказательством для склейки.
            cause = cause with { Key = $"event:{alert.Id}", Host = null, Signal = IncidentSignal.Independent };
        }

        if (incident is null)
        {
            incident = new Incident { Key = cause.Key, Title = cause.Title, Server = cause.Server,
                Service = cause.Service, StartedAt = alert.StartsAt };
            db.Incidents.Add(incident);
        }

        var occurrence = new IncidentOccurrence
        {
            Incident = incident, SourceEventId = alert.Id, Signal = cause.Signal, TargetHost = cause.Host,
            StartedAt = alert.StartsAt, SeenThrough = alert.ReceivedAt, IsRepeat = isRepeat,
        };
        if (alert.Status == "resolved")
        {
            occurrence.SeenThrough = alert.StartsAt;
            SetResolution(occurrence, alert);
        }

        db.IncidentOccurrences.Add(occurrence);
        db.IncidentEvents.Add(new IncidentEvent { Incident = incident, AlertEventId = alert.Id });
        return occurrence;
    }

    static void SetResolution(IncidentOccurrence occurrence, AlertEvent resolved)
    {
        occurrence.ConfirmedAt = resolved.ReceivedAt;
        occurrence.ResolvedAt = resolved.EndsAt >= occurrence.StartedAt && resolved.EndsAt <= resolved.ReceivedAt
            ? resolved.EndsAt : null;
        if (occurrence.ResolvedAt is { } exact)
            occurrence.SeenThrough = exact;
        else if (resolved.LastSeenAt > occurrence.SeenThrough && resolved.LastSeenAt <= resolved.ReceivedAt)
            occurrence.SeenThrough = resolved.LastSeenAt.Value;
    }

    static async Task<Incident?> FindOverlappingAsync(RyndaDb db, IncidentCause cause, AlertEvent alert, CancellationToken ct)
    {
        if (alert.StartsAt >= alert.ReceivedAt) return null;

        var open = db.IncidentOccurrences.AsNoTracking().Where(row => row.Incident.Key == cause.Key &&
            row.Incident.MergedIntoId == null && row.ConfirmedAt == null && row.StartedAt < alert.ReceivedAt);
        var candidates = await Witnesses(db, open, alert.ReceivedAt, alert.StartsAt).ToListAsync(ct);
        if (candidates.Count == 0) return null;

        var gaps = await GapsAsync(db, alert.StartsAt, alert.ReceivedAt, ct);
        var matching = candidates.Where(row =>
                HasCoveredOverlap(Later(row.From, alert.StartsAt), Earlier(row.Through, alert.ReceivedAt), gaps))
            .Select(row => row.IncidentId).Distinct().Take(2).ToArray();
        return matching is [var id] ? await db.Incidents.FindAsync([id], ct) : null;
    }

    static async Task<Incident?> FindRepeatAsync(RyndaDb db, IncidentCause cause, DateTimeOffset startedAt, CancellationToken ct)
    {
        var history = db.Incidents.Where(row => row.Key == cause.Key && row.MergedIntoId == null && row.StartedAt <= startedAt);
        // Пока хотя бы одна часть сбоя открыта, подтверждения общего восстановления нет.
        if (await history.AnyAsync(row => row.ConfirmedAt == null, ct)) return null;

        var latest = await history.OrderByDescending(row => row.StartedAt).ThenByDescending(row => row.Id).FirstOrDefaultAsync(ct);
        return latest is { ConfirmedAt: not null, ResolvedAt: { } end } &&
            end < startedAt && startedAt - end <= RepeatWindow ? latest : null;
    }

    static async Task<long> ReconcileResolutionAsync(RyndaDb db, IncidentOccurrence change, AlertEvent resolution, CancellationToken ct)
    {
        if (change.SeenThrough <= change.StartedAt) return change.IncidentId;
        var incident = await db.Incidents.FindAsync([change.IncidentId], ct) ?? throw new InvalidOperationException("Incident missing");
        var key = IncidentCause.From(resolution).Key;
        if (incident.Key != key) return incident.Id; // Дочерняя проверка, связанная с инцидентом узла.

        /* После подтверждения EndsAt или LastSeenAt становится известна граница старого срабатывания.
           Ранее выданные карточки той же причины объединяем только при доказанном пересечении. */
        var others = db.IncidentOccurrences.AsNoTracking().Where(row => row.Incident.Key == key && row.Incident.MergedIntoId == null);
        return await MergeIntersectingAsync(db, incident.Id, others, change.StartedAt, change.SeenThrough, resolution.ReceivedAt, ct)
            ?? incident.Id;
    }

    static async Task ReconcileObservedAsync(RyndaDb db, DateTimeOffset asOf, bool catchUp, CancellationToken ct)
    {
        /* В конце импорта известен текущий горизонт наблюдения. В обычном опросе
           достаточно проверить пересечения, которых коснулось свежее наблюдение. */
        var open =
            from sighting in db.ObservedAlerts.AsNoTracking()
            join episode in db.IncidentOccurrences.AsNoTracking() on sighting.AlertEventId equals episode.SourceEventId
            where episode.ConfirmedAt == null && episode.Incident.MergedIntoId == null && sighting.UnknownSince == null
                && sighting.LastObservedAt <= asOf && sighting.LastObservedAt > episode.StartedAt
            select new { episode.Incident.Key, episode.IncidentId, episode.StartedAt, sighting.LastObservedAt, sighting.AlertEvent };
        var ambiguous = await open.Where(row => open.Any(other => other.Key == row.Key && other.IncidentId != row.IncidentId)
            && (catchUp || open.Any(other => other.Key == row.Key && other.LastObservedAt == asOf))).ToListAsync(ct);

        foreach (var group in ambiguous.GroupBy(row => row.Key))
        {
            // Сигналы уже присоединённых дочерних служб не заменяют свидетельство самой причины.
            var witnesses = group.Where(row => IncidentCause.From(row.AlertEvent).Key == group.Key).ToArray();
            if (witnesses.Select(row => row.IncidentId).Distinct().Count() < 2) continue;
            var sourceIds = witnesses.Select(row => row.AlertEvent.Id).ToArray();
            var episodes = db.IncidentOccurrences.AsNoTracking().Where(row => sourceIds.Contains(row.SourceEventId));
            foreach (var sighting in witnesses.Where(row => catchUp || row.LastObservedAt == asOf).OrderBy(row => row.AlertEvent.Id))
            {
                var incidentId = await episodes.Where(row => row.SourceEventId == sighting.AlertEvent.Id)
                    .Select(row => row.IncidentId).SingleAsync(ct);
                var merged = await MergeIntersectingAsync(db, incidentId, episodes, sighting.StartedAt, sighting.LastObservedAt!.Value, asOf, ct);
                if (merged is not { } canonical) continue;
                await UpdateIncidentAsync(db, canonical, ct);
                await db.SaveChangesAsync(ct);
            }
        }
    }

    static async Task<long?> MergeIntersectingAsync(RyndaDb db, long incidentId, IQueryable<IncidentOccurrence> others,
        DateTimeOffset from, DateTimeOffset through, DateTimeOffset asOf, CancellationToken ct)
    {
        var neighbors = others.Where(row => row.IncidentId != incidentId && row.StartedAt < through);
        var candidates = await Witnesses(db, neighbors, asOf, from).ToListAsync(ct);
        if (candidates.Count == 0) return null;

        var gaps = await GapsAsync(db, from, through, ct);
        var related = candidates.Where(row => HasCoveredOverlap(Later(from, row.From), Earlier(through, row.Through), gaps))
            .Select(row => row.IncidentId).Distinct().ToArray();
        if (related.Length == 0) return null;

        var ids = related.Append(incidentId).Order().ToArray();
        var canonical = await db.Incidents.FindAsync([ids[0]], ct) ?? throw new InvalidOperationException("Incident missing");
        foreach (var id in ids.Skip(1))
        {
            var source = await db.Incidents.FindAsync([id], ct) ?? throw new InvalidOperationException("Incident missing");
            await RedirectAsync(db, source, canonical, ct);
        }
        await db.SaveChangesAsync(ct);
        return canonical.Id;
    }

    sealed record Witness(long SourceEventId, long IncidentId, string? Server, IncidentSignal Signal,
        DateTimeOffset From, DateTimeOffset Through);

    sealed record Gap(DateTimeOffset From, DateTimeOffset Through);

    static IQueryable<Witness> Witnesses(RyndaDb db, IQueryable<IncidentOccurrence> episodes,
        DateTimeOffset asOf, DateTimeOffset? after = null) =>
        from episode in episodes
        join observed in db.ObservedAlerts.AsNoTracking() on episode.SourceEventId equals observed.AlertEventId into sightings
        from sighting in sightings.DefaultIfEmpty()
        // Во время опроса видны только уже сохранённые наблюдения. В архиве граница меняется при обработке resolved.
        let open = episode.ConfirmedAt == null
        let seen = open && sighting.LastObservedAt > episode.SeenThrough && sighting.LastObservedAt <= asOf
            ? sighting.LastObservedAt!.Value : episode.SeenThrough
        let through = open && sighting.UnknownSince < seen ? sighting.UnknownSince!.Value : seen
        where after == null || through > after
        select new Witness(episode.SourceEventId, episode.IncidentId, episode.Incident.Server, episode.Signal, episode.StartedAt, through);

    static Task<Gap[]> GapsAsync(RyndaDb db, DateTimeOffset from, DateTimeOffset through, CancellationToken ct) =>
        db.DataGaps.AsNoTracking().Where(row => row.StartedAt < through && row.EndedAt > from)
            .OrderBy(row => row.StartedAt).Select(row => new Gap(row.StartedAt, row.EndedAt)).ToArrayAsync(ct);

    static async Task<long> CorrelateAsync(RyndaDb db, IncidentOccurrence change, long canonical,
        DateTimeOffset asOf, CancellationToken ct)
    {
        if (change.TargetHost is not { } target) return canonical;

        var episodes = db.IncidentOccurrences.AsNoTracking();
        var current = await Witnesses(db, episodes.Where(row => row.SourceEventId == change.SourceEventId), asOf).SingleAsync(ct);
        var through = current.Through;
        if (through <= change.StartedAt) return canonical;

        var nearby = await Witnesses(db, episodes.Where(row => row.TargetHost == target && row.StartedAt < through),
            asOf, change.StartedAt).ToListAsync(ct);

        /* Доступность экспортёра и отдельная прямая SSH-проверка одного адреса.
           Сервис присоединяется, только если его прямая цель не отвечала в доказанный интервал обоих сигналов. */
        var nodeOutages = (
            from node in nearby where node.Signal == IncidentSignal.NodeExporter
            from ssh in nearby where ssh.Signal == IncidentSignal.SshProbe
            let start = Later(change.StartedAt, Later(node.From, ssh.From))
            let end = Earlier(through, Earlier(node.Through, ssh.Through))
            where start < end
            select (node.IncidentId, node.Server, Start: start, End: end)).ToArray();

        if (nodeOutages.Length == 0) return canonical;

        var gaps = await GapsAsync(db, change.StartedAt, through, ct);
        var supported = nodeOutages.Where(row => HasCoveredOverlap(row.Start, row.End, gaps)).ToArray();

        foreach (var outage in supported.DistinctBy(row => row.IncidentId))
        {
            if (await db.Incidents.FindAsync([outage.IncidentId], ct) is not { } node) continue;
            node.Title = $"Узел {outage.Server} недоступен";
            node.Service = null;
        }

        foreach (var symptom in nearby.Where(row => row.Signal is IncidentSignal.DirectTarget or IncidentSignal.SshProbe)
            .OrderBy(row => row.SourceEventId))
        {
            var parents = supported.Where(node => (symptom.Server is null || symptom.Server == node.Server) &&
                    HasCoveredOverlap(Later(symptom.From, node.Start), Earlier(symptom.Through, node.End), gaps))
                .Select(node => node.IncidentId).Distinct().Take(2).ToArray();
            if (parents is not [var parent] || parent == symptom.IncidentId) continue;
            var previous = await db.Incidents.FindAsync([symptom.IncidentId], ct);
            if (previous is null || previous.MergedIntoId is not null) continue;

            // Не переносим прежние независимые эпизоды этого же сервиса в чужой сбой.
            if (await db.IncidentOccurrences.CountAsync(row => row.IncidentId == previous.Id, ct) != 1) continue;
            var node = await db.Incidents.FindAsync([parent], ct) ?? throw new InvalidOperationException("Incident missing");
            await RedirectAsync(db, previous, node, ct);
            if (canonical == previous.Id) canonical = parent;
            await UpdateIncidentAsync(db, parent, ct);
        }
        return canonical;
    }

    static async Task RedirectAsync(RyndaDb db, Incident source, Incident target, CancellationToken ct)
    {
        await db.IncidentEvents.Where(row => row.IncidentId == source.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(link => link.IncidentId, target.Id), ct);
        await db.IncidentOccurrences.Where(row => row.IncidentId == source.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(episode => episode.IncidentId, target.Id), ct);
        await db.Incidents.Where(row => row.MergedIntoId == source.Id)
            .ExecuteUpdateAsync(row => row.SetProperty(alias => alias.MergedIntoId, target.Id), ct);
        source.MergedIntoId = target.Id;
        target.Flaps += source.Flaps;
    }

    /* Интервал, целиком попавший в один или несколько пробелов, не доказывает общее падение. */
    static bool HasCoveredOverlap(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<Gap> gaps)
    {
        if (start >= end) return false;
        foreach (var gap in gaps)
        {
            if (gap.Through <= start) continue;
            if (gap.From > start) return true;
            start = gap.Through;
            if (start >= end) return false;
        }
        return true;
    }

    static async Task UpdateIncidentAsync(RyndaDb db, long id, CancellationToken ct)
    {
        var incident = await db.Incidents.FindAsync([id], ct) ?? throw new InvalidOperationException("Incident missing");
        var bounds = await db.IncidentOccurrences.Where(row => row.IncidentId == id).GroupBy(row => row.IncidentId)
            .Select(rows => new
            {
                Start = rows.Min(row => row.StartedAt),
                Open = rows.Any(row => row.ConfirmedAt == null),
                Inexact = rows.Any(row => row.ResolvedAt == null),
                Confirmed = rows.Max(row => row.ConfirmedAt),
                End = rows.Max(row => row.ResolvedAt)
            }).SingleAsync(ct);

        incident.StartedAt = bounds.Start;
        incident.ConfirmedAt = bounds.Open ? null : bounds.Confirmed;
        incident.ResolvedAt = bounds.Open || bounds.Inexact ? null : bounds.End;
    }

    static DateTimeOffset Earlier(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
    static DateTimeOffset Later(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
}
