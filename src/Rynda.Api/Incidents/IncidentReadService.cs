using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Rynda.Api.Data;
using Rynda.Api.Notifications;
using Rynda.Core;

namespace Rynda.Api.Incidents;

internal sealed class IncidentReadService(RyndaDb db, TimeProvider time, IOptions<NotificationOptions> notifications)
{
    const int MaxIncidents = 500;
    const int MaxListGaps = 2_000;
    const int PageSize = IncidentDetailCursor.PageSize;

    public async Task<IResult> ListAsync(DateTimeOffset? from, DateTimeOffset? to, string? server, string? service, bool? open,
        CancellationToken ct)
    {
        await IncidentProjector.EnsureAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var (now, pollState) = await ReadSnapshotAsync(ct);
        var until = to ?? now;
        if (until < DateTimeOffset.MinValue.AddDays(7) || until > now)
            return Problems.BadRequest(Tr("until должно быть допустимым временем в прошлом или настоящем."));
        var since = from ?? until.AddDays(-7);
        if (since >= until || until - since > TimeSpan.FromDays(90))
            return Problems.BadRequest(Tr("Период должен быть больше нуля и не длиннее 90 дней."));
        var poll = DescribePoll(pollState, now);
        var query = db.Incidents.AsNoTracking().Where(i => i.MergedIntoId == null && i.StartedAt < until
            && ((i.ResolvedAt ?? i.ConfirmedAt) == null || (i.ResolvedAt ?? i.ConfirmedAt) > since));
        if (server is not null) query = query.Where(i => i.Server == server);
        if (service is not null)
        {
            // ServiceDown имеет отдельную карточку с нормализованным именем. Для связанных целей берём сервис события.
            var members = from link in db.IncidentEvents
                          join e in db.AlertEvents on link.AlertEventId equals e.Id
                          where e.AlertName != "ServiceDown" && e.Service == service
                          select link.IncidentId;
            query = query.Where(i => i.Service == service || members.Contains(i.Id)
                || db.Incidents.Any(old => old.MergedIntoId == i.Id && old.Service == service));
        }
        if (open is true) query = query.Where(i => i.ConfirmedAt == null && i.ResolvedAt == null);
        if (open is false) query = query.Where(i => i.ConfirmedAt != null || i.ResolvedAt != null);
        var incidents = await WithCoverage(query.OrderByDescending(i => i.StartedAt).ThenByDescending(i => i.Id), now)
            .Take(MaxIncidents + 1).ToArrayAsync(ct);
        if (incidents.Length > MaxIncidents) return TooMany(Tr("Найдено более 500 инцидентов. Сузьте период или фильтры."));

        var summary = await SummarizeAsync(incidents, poll, now, ct);
        var gaps = await StoredGaps(since, until).Take(MaxListGaps + 1).Select(GapProjection).ToListAsync(ct);
        if (gaps.Count > MaxListGaps) return TooMany(Tr("В выбранном периоде более 2000 пропусков наблюдения. Сузьте период."));
        gaps.AddRange(SyntheticGaps(since, until, now, poll, summary));
        var coverage = ClipGaps(gaps, since, until, poll);
        if (coverage.Gaps.Count > MaxListGaps) return TooMany(Tr("В выбранном периоде более 2000 пропусков наблюдения. Сузьте период."));
        await tx.CommitAsync(ct);
        return Results.Ok(new IncidentsResponse(now, since, until, summary.Select(s => s.Summary).ToArray(), coverage));
    }

    public async Task<IResult> DetailAsync(long key, bool byEvent, string? cursorText, CancellationToken ct)
    {
        var cursor = cursorText is null ? null : IncidentDetailCursor.Parse(cursorText);
        if (cursorText is not null && cursor is null) return Problems.BadRequest(Tr("Неверный курсор карточки."));
        var offset = cursor?.Offset ?? 0;
        await IncidentProjector.EnsureAsync(db, ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var (now, pollState) = await ReadSnapshotAsync(ct);
        if (cursor is not null && cursor.At > now) return Changed();
        var at = cursor?.At ?? now;
        long? id = byEvent
            ? await db.IncidentEvents.Where(e => e.AlertEventId == key).Select(e => (long?)e.IncidentId).SingleOrDefaultAsync(ct)
            : key;
        var row = id is { } incidentId ? await CanonicalAsync(incidentId, at, ct) : null;
        if (row is null) return cursor is null ? Missing() : Changed();

        var incident = row.Incident;
        var poll = DescribePoll(pollState, at);
        // Новые опросы сами по себе не меняют закрытую карточку. На её страницах повторяем отметку первого ответа.
        if (cursor is not null && (incident.ConfirmedAt is not null || incident.ResolvedAt is not null))
            poll = poll with { Last = cursor.LastPoll, Fresh = IsFresh(at, cursor.LastPoll) };
        var summary = (await SummarizeAsync([row], poll, at, ct))[0];
        var end = incident.ConfirmedAt ?? incident.ResolvedAt ?? at;
        var events = db.IncidentEvents.Where(e => e.IncidentId == incident.Id);
        var gaps = StoredGaps(incident.StartedAt, end);
        var synthetic = SyntheticGaps(incident.StartedAt, end, at, poll, [summary]).ToArray();
        var (timeline, storedGaps) = await ReadPageAsync(events, gaps, offset, ct);
        var hasMore = timeline.Length > PageSize || storedGaps.Length > PageSize;
        string? nextCursor = null;
        if (hasMore || cursor is not null)
        {
            // Связи пополняются при проекции и переводятся на канонический ID при объединении. Строки событий и пропусков неизменяемы.
            var eventStamp = await ReadStampAsync(events.Select(e => e.AlertEventId), ct);
            var gapStamp = await ReadStampAsync(gaps.Select(g => g.Id), ct);
            var revision = IncidentDetailCursor.Stamp(new { key, byEvent, at, summary.Summary, poll, synthetic, eventStamp, gapStamp });
            if (cursor is not null && cursor.Revision != revision) return Changed();
            if (hasMore) nextCursor = IncidentDetailCursor.Format(at, offset + PageSize, poll.Last, revision);
        }
        var pageGaps = storedGaps.Take(PageSize).Concat(offset == 0 ? synthetic : []);
        var coverage = ClipGaps(pageGaps, incident.StartedAt, end, poll);
        await tx.CommitAsync(ct);
        return Results.Ok(new IncidentDetailResponse(at, summary.Summary, timeline.Take(PageSize).ToArray(), coverage,
            !byEvent && key != incident.Id ? key : null, nextCursor));
    }

    static readonly System.Linq.Expressions.Expression<Func<DataGap, IncidentGap>> GapProjection =
        g => new IncidentGap(g.StartedAt, g.EndedAt, g.Reason);

    async Task<(IncidentTimelineEvent[] Timeline, IncidentGap[] Gaps)> ReadPageAsync(IQueryable<IncidentEvent> links,
        IQueryable<DataGap> gaps, int offset, CancellationToken ct)
    {
        var history = from link in links
                      join e in db.AlertEvents.AsNoTracking() on link.AlertEventId equals e.Id
                      let exact = e.Status == "resolved" && e.EndsAt >= e.StartsAt && e.EndsAt <= e.ReceivedAt
                      let eventTime = e.Status != "resolved" ? e.StartsAt : exact ? e.EndsAt!.Value : e.ReceivedAt
                      orderby eventTime, e.Id
                      select new IncidentTimelineEvent(e.Id, e.Status, e.AlertName, e.Severity, e.Summary,
                          eventTime, e.ReceivedAt, e.Status != "resolved" || exact,
                          e.Status == "firing" && db.IncidentOccurrences.Any(o => o.SourceEventId == e.Id && o.IsRepeat));
        var timeline = await history.Skip(offset).Take(PageSize + 1).ToArrayAsync(ct);
        var gapPage = await gaps.Skip(offset).Take(PageSize + 1).Select(GapProjection).ToArrayAsync(ct);
        return (timeline, gapPage);
    }

    static Task<RowStamp?> ReadStampAsync(IQueryable<long> ids, CancellationToken ct) => ids.GroupBy(_ => 1)
        .Select(rows => new RowStamp(rows.LongCount(), rows.Max())).SingleOrDefaultAsync(ct);

    async Task<IncidentRow?> CanonicalAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        var visited = new HashSet<long>();
        while (visited.Add(id))
        {
            var row = await WithCoverage(db.Incidents.AsNoTracking().Where(i => i.Id == id), now).SingleOrDefaultAsync(ct);
            if (row?.Incident.MergedIntoId is not { } target) return row;
            id = target;
        }
        throw new InvalidOperationException(Tr("Обнаружена циклическая связь инцидентов."));
    }

    IQueryable<IncidentRow> WithCoverage(IQueryable<Incident> incidents, DateTimeOffset now) => incidents.Select(i =>
        new IncidentRow(i, db.DataGaps.Any(g => g.StartedAt < g.EndedAt
            && g.StartedAt < (i.ResolvedAt ?? i.ConfirmedAt ?? now) && g.EndedAt > i.StartedAt)));

    // Первый SELECT в RepeatableRead фиксирует снимок PostgreSQL. Часы читаем после него.
    async Task<(DateTimeOffset At, AlertPollState? PollState)> ReadSnapshotAsync(CancellationToken ct)
    {
        var row = await db.AlertPollStates.AsNoTracking().Where(p => p.Id == 1).SingleOrDefaultAsync(ct);
        return (time.GetUtcNow(), row);
    }

    Poll DescribePoll(AlertPollState? row, DateTimeOffset at) => row is null ? new Poll(null, null, false)
        : new Poll(row.FirstSuccessfulAt, row.LastSuccessfulAt, IsFresh(at, row.LastSuccessfulAt));

    bool IsFresh(DateTimeOffset at, DateTimeOffset? last) => last is { } sample && sample <= at
        && at - sample <= notifications.Value.PollInterval * 2;

    IQueryable<DataGap> StoredGaps(DateTimeOffset since, DateTimeOffset until) => db.DataGaps.AsNoTracking()
        .Where(g => since < until && g.StartedAt < until && g.EndedAt > since && g.StartedAt < g.EndedAt)
        .OrderBy(g => g.StartedAt).ThenBy(g => g.Id);

    static IEnumerable<IncidentGap> SyntheticGaps(DateTimeOffset since, DateTimeOffset until, DateTimeOffset now, Poll poll,
        IReadOnlyList<DescribedIncident> incidents)
    {
        if (poll.First is null || poll.First > since)
            yield return new IncidentGap(since, poll.First ?? until, "before_monitoring");
        if (poll.Last is { } last && !poll.Fresh)
            yield return new IncidentGap(last, now, "alert_poll_interrupted");
        foreach (var incident in incidents)
            if (incident.UnknownFrom is { } from) yield return new IncidentGap(from, now, "alert_state_unknown");
    }

    static IncidentCoverage ClipGaps(IEnumerable<IncidentGap> gaps, DateTimeOffset since, DateTimeOffset until, Poll poll) =>
        new(poll.First, poll.Last, gaps.Select(g => new IncidentGap(g.From < since ? since : g.From, g.To > until ? until : g.To, g.Reason))
            .Where(g => g.From < g.To).Distinct().OrderBy(g => g.From).ThenBy(g => g.To).ThenBy(g => g.Reason, StringComparer.Ordinal)
            .ToArray());

    async Task<DescribedIncident[]> SummarizeAsync(IncidentRow[] incidents, Poll poll, DateTimeOffset now, CancellationToken ct)
    {
        if (incidents.Length == 0) return [];
        var summaries = incidents.ToDictionary(i => i.Incident.Id, i => new ReadSummary(i, poll, now));
        var ids = summaries.Keys.ToArray();
        var related = from link in db.IncidentEvents
                      join e in db.AlertEvents.AsNoTracking() on link.AlertEventId equals e.Id
                      where ids.Contains(link.IncidentId)
                      select new { link.IncidentId, Event = e };
        var recoveries = related.Where(x => x.Event.Status == "resolved");
        var samples = from row in related
                      let e = row.Event
                      join recovery in recoveries on new { row.IncidentId, e.Fingerprint, e.StartsAt }
                          equals new { recovery.IncidentId, recovery.Event.Fingerprint, recovery.Event.StartsAt } into recovered
                      from recovery in recovered.DefaultIfEmpty()
                      join alert in db.ObservedAlerts.AsNoTracking() on e.Id equals alert.AlertEventId into observed
                      from alert in observed.DefaultIfEmpty()
                      let end = recovery.Event.EndsAt >= e.StartsAt && recovery.Event.EndsAt <= recovery.Event.ReceivedAt
                          ? recovery.Event.EndsAt : null
                      orderby row.IncidentId, e.StartsAt, e.Id
                      select new Sample(row.IncidentId, e.Status == "firing", e.StartsAt,
                          e.Status == "firing" ? e.ReceivedAt : e.LastSeenAt, end,
                          (DateTimeOffset?)recovery.Event.ReceivedAt, alert.LastObservedAt, alert.UnknownSince ?? alert.FirstMissingAt);
        // Объединяем уже отсортированные интервалы по мере чтения, не загружая большую хронологию в список или карточку.
        await foreach (var sample in samples.AsAsyncEnumerable().WithCancellation(ct)) summaries[sample.IncidentId].Add(sample);
        return incidents.Select(i => summaries[i.Incident.Id].Finish()).ToArray();
    }

    sealed class ReadSummary(IncidentRow row, Poll poll, DateTimeOffset now)
    {
        DateTimeOffset? last, unknownSince, countedTo;
        long ticks;
        bool active, known = true;
        bool Closed => row.Incident.ConfirmedAt is not null || row.Incident.ResolvedAt is not null;

        public void Add(Sample sample)
        {
            Seen(sample.SeenAt);
            Seen(sample.ObservedAt);
            if (!sample.Firing) return;
            var current = !Closed && poll.Fresh && sample.ConfirmedAt is null && sample.UncertainSince is null
                && sample.ObservedAt is not null && sample.ObservedAt == poll.Last;
            active |= current;
            if (sample.UncertainSince is { } uncertain && (unknownSince is not { } oldest || uncertain < oldest))
                unknownSince = uncertain;
            var end = sample.ExactEnd ?? (current ? sample.ObservedAt : null);
            if (end is null || end < sample.Start || end > now)
            {
                known = false;
                return;
            }
            if (end <= countedTo) return;
            var start = countedTo > sample.Start ? countedTo.Value : sample.Start;
            ticks += (end.Value - start).Ticks;
            countedTo = end;
        }

        void Seen(DateTimeOffset? at)
        {
            if (at is { } observed && observed >= row.Incident.StartedAt && observed <= now && (last is null || observed > last))
                last = observed;
        }

        public DescribedIncident Finish()
        {
            var incident = row.Incident;
            var state = Closed ? "resolved" : active ? "open" : "unknown";
            var unknown = Closed || active ? null : unknownSince;
            if (!Closed && !active && poll.Fresh) unknown ??= last ?? incident.StartedAt;
            var complete = known && countedTo is not null && poll.First is { } first && incident.StartedAt >= first && !row.HadGap
                && (incident.ResolvedAt is not null || (active && unknownSince is null));
            return new DescribedIncident(new IncidentSummary(incident.Id, IncidentTitle.Here(incident.Title), incident.Server, incident.Service, incident.StartedAt,
                incident.ResolvedAt, state, complete ? ticks / TimeSpan.TicksPerSecond : null, incident.Flaps, incident.ConfirmedAt, last), unknown);
        }
    }

    static IResult Missing() => Problems.Of(404, "incident_not_found", Tr("Инцидент не найден"), Tr("Обновите историю инцидентов."));
    static IResult TooMany(string detail) => Problems.Of(422, "incident_range_too_large", Tr("Слишком большой объём истории"), detail);
    static IResult Changed() => Problems.Of(409, "incident_changed", Tr("Карточка изменилась"), Tr("Загрузите карточку с первой страницы."));

    sealed record IncidentRow(Incident Incident, bool HadGap);
    sealed record DescribedIncident(IncidentSummary Summary, DateTimeOffset? UnknownFrom);
    sealed record Poll(DateTimeOffset? First, DateTimeOffset? Last, bool Fresh);
    sealed record RowStamp(long Count, long LastId);
    sealed record Sample(long IncidentId, bool Firing, DateTimeOffset Start, DateTimeOffset? SeenAt, DateTimeOffset? ExactEnd,
        DateTimeOffset? ConfirmedAt, DateTimeOffset? ObservedAt, DateTimeOffset? UncertainSince);
}
