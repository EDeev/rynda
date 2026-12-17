using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Rynda.Api.Metrics;
using Rynda.Api.Watches;
using Rynda.Core;

namespace Rynda.Api.Alerts;

public sealed class AlertReadService(IHttpClientFactory http, IOptions<PrometheusOptions> options, Alertmanager alertmanager,
    IMemoryCache cache, TimeProvider time, PromLayouts layouts, WatchList? watches = null)
{
    const string Firing = """ALERTS{alertstate="firing"}""";
    const string SelfScrape = """up{job="prometheus"}""";
    const string Coverage = "(max((" + SelfScrape + " == 1) and (time() - timestamp(" + SelfScrape + ") < 60)))";
    /* ALERTS сохраняет состояние между вычислениями правила. Без свежей самопроверки состояние минуты неизвестно. */
    const string HistoryQuery = "(" + Firing + " and on() " + Coverage + ") or " + Coverage;
    static readonly TimeSpan Step = TimeSpan.FromMinutes(1);
    static readonly TimeSpan Chunk = Step * 10_000;
    const int DefaultLookbackSeconds = 5 * 60;
    const int MaxEvaluationIntervalSeconds = 60 * 24 * 60 * 60;

    internal PrometheusClient Prometheus() => new(http.CreateClient(MetricsService.HttpClientName), options);

    /* Цели мониторинга: сервер в них всегда в метке server */
    internal async Task<string> ServerLabelAsync() => (await layouts.GetAsync()).ServerLabel;

    internal async Task<AlertTargets> TargetsAsync(CancellationToken ct) => (await ReadTargetsAsync(Prometheus(), ct)).Names;

    async Task<(IReadOnlyList<PromSample> Samples, PromLayout Layout, AlertTargets Names)> ReadTargetsAsync(PrometheusClient prom, CancellationToken ct)
    {
        var layout = await layouts.GetAsync();
        var samples = layout.Name(await prom.QueryAsync(PromQueries.AllUp, ct));
        return (samples, layout, new AlertTargets(samples, layout, options.Value.Server));
    }

    public async Task<AlertsResponse> OverviewAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var prom = Prometheus();
        var alerts = AlertReadSource.GetAlertmanagerAlertsAsync(alertmanager, ct);
        var current = AlertReadSource.CurrentAlertsAsync(prom, ct);
        var silences = AlertReadSource.ActiveSilencesAsync(alertmanager, ct);
        var rules = AlertReadSource.RulesAsync(prom, ct);
        var certs = prom.QueryAsync(PromQueries.CertExpiry, ct);
        var targets = ReadTargetsAsync(prom, ct);
        await Task.WhenAll(alerts, current, silences, rules, certs, targets);

        var (samples, _, catalog) = await targets;
        var own = watches is null ? [] : await watches.GetAsync(ct);
        var named = (await alerts).Named(own);
        var durations = (await rules).ToLookup(r => r.Name, r => r.ForSeconds, StringComparer.Ordinal);
        var firing = named.Where(a => a.Status.State == "active").Select(a =>
            ToStatus(a.Labels, a.Annotations, a.StartsAt, null, catalog)).ToArray();
        var pending = (await current).Where(a => a.State == "pending").Select(a =>
            ToStatus(a.Labels, WatchNames.Named(a.Annotations, a.Labels, own), a.ActiveAt, durations[a.Labels["alertname"]].FirstOrDefault(), catalog)).ToArray();
        var silenced = named.Where(a => a.Status.SilencedBy.Count > 0 && a.Status.State != "active").Select(a =>
            ToStatus(a.Labels, a.Annotations, a.StartsAt, null, catalog)).ToArray();
        var down = samples.Where(s => s.Value != 1).Select(s => new AlertTargetStatus(s.Labels.GetValueOrDefault("job", ""),
            s.Labels.GetValueOrDefault("instance", ""), s.Labels.GetValueOrDefault("server", ""))).ToArray();
        return new AlertsResponse(now, firing, pending, silenced, await silences, (await rules).Count, samples.Count - down.Length,
            samples.Count, down, Certificates(await certs, now), catalog.Nodes, catalog.Instances);
    }

    public async Task<AlertRulesResponse> RulesAsync(CancellationToken ct)
    {
        var rules = AlertReadSource.RulesAsync(Prometheus(), ct);
        var history = HistoryAsync(30, ct);
        await Task.WhenAll(rules, history);
        var observations = await history;
        var hits = observations.Events.CountBy(e => e.Rule, StringComparer.Ordinal).ToDictionary();
        return new AlertRulesResponse(time.GetUtcNow(), (await rules)
            .Select(r => r with { Hits30Days = hits.GetValueOrDefault(r.Name) }).ToArray(), observations.MissingMinutes);
    }

    public async Task<AlertHistoryResponse> HistoryAsync(int days, CancellationToken ct)
    {
        if (days is not (1 or 7 or 30 or 60)) throw new ArgumentOutOfRangeException(nameof(days));
        if (cache.TryGetValue<AlertHistoryResponse>((typeof(AlertReadService), days), out var saved) && saved is not null) return saved;

        var prom = Prometheus();
        var to = DateTimeOffset.FromUnixTimeSeconds(time.GetUtcNow().ToUnixTimeSeconds());
        var from = to.AddDays(-days);
        var layout = await layouts.GetAsync();
        var targets = ReadTargetsAsync(prom, ct);
        var rules = RuleServicesAsync(prom, ct);
        var intervals = prom.QueryAsync(layout.Apply(FormattableString.Invariant(
            $$"""max(max_over_time(prometheus_rule_group_interval_seconds{job="prometheus"}[{{days}}d] @ {{to.ToUnixTimeSeconds()}}))""")), ct);
        var counts = layout.ServerLabel == "server" ? prom.QueryAsync(SeveralTargets(days), ct) : Task.FromResult<IReadOnlyList<PromSample>>([]);
        await Task.WhenAll(targets, rules, intervals, counts);
        var alwaysOne = (await counts).Where(x => x.Value <= 1)
            .Select(x => (x.Labels.GetValueOrDefault("job", ""), x.Labels.GetValueOrDefault("server", ""))).ToHashSet();
        var catalog = (await targets).Names;
        var items = new AlertItems((await targets).Samples, layout, catalog, await rules, alwaysOne);
        var intervalSeconds = (await intervals).Select(s => s.Value).Max();
        var cadenceKnown = intervalSeconds is > 0 and <= MaxEvaluationIntervalSeconds;
        var lookbackSeconds = cadenceKnown
            ? Math.Max(DefaultLookbackSeconds, (int)Math.Ceiling(intervalSeconds!.Value) + (int)Step.TotalSeconds)
            : DefaultLookbackSeconds;
        var covered = new HashSet<DateTimeOffset>();
        var merged = new Dictionary<string, (IReadOnlyDictionary<string, string> Labels, List<DateTimeOffset> Times)>(StringComparer.Ordinal);
        for (var start = from; start <= to; start += Chunk + Step)
        {
            var end = start + Chunk < to ? start + Chunk : to;
            foreach (var series in await prom.QueryRangeAsync(layout.Apply(HistoryQuery), start, end, Step, ct, lookbackSeconds))
            {
                var points = series.Points.Where(p => p.Value == 1 && p.At >= start && p.At <= end
                    && (p.At - start).Ticks % Step.Ticks == 0).Select(p => p.At);
                if (series.Labels.Count == 0)
                {
                    covered.UnionWith(points);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(series.Labels.GetValueOrDefault("alertname")))
                    throw new PrometheusUnavailableException(Tr("Prometheus вернул историю без имени правила."));
                var key = LabelKey(series.Labels);
                if (!merged.TryGetValue(key, out var alert))
                {
                    alert = (series.Labels, []);
                    merged.Add(key, alert);
                }
                alert.Times.AddRange(points);
            }
        }
        /* Без интервала правила отсутствие ALERTS может означать, что точка вышла за границу lookback. */
        DateTimeOffset[] coverage = cadenceKnown ? covered.Order().ToArray() : [];
        var events = merged.Values.SelectMany(s => ToEvents(s.Labels, s.Times, coverage, to, catalog, items)).OrderByDescending(e => e.Start)
            .ThenBy(e => e.Rule, StringComparer.Ordinal).ThenBy(e => e.Target, StringComparer.Ordinal).ToArray();
        int? missingMinutes = cadenceKnown ? (int)((to - from) / Step) + 1 - coverage.Length : null;
        return cache.Set((typeof(AlertReadService), days),
            new AlertHistoryResponse(days, (int)Step.TotalSeconds, from, to, events, missingMinutes, ItemsKnown: true), Step);
    }

    /* Сколько пятиминуток у задания на сервере было несколько целей сразу. Одна допустима: после смены адреса прежний ряд
       живёт ещё до пяти минут */
    internal static string SeveralTargets(int days) => FormattableString.Invariant($"sum_over_time((count by (job, server) (up) > bool 1)[{days}d:5m])");

    /* Пояснения правил решают, чей это сбой. Не прочитались - служат прежние; прежних нет - ошибка: без них сбой VPN
       записался бы на агент мониторинга, с которого снят показатель */
    sealed record RuleNotes(long Asked, IReadOnlyDictionary<string, string> Services);
    static readonly Lock ruleLock = new();
    static long ruleQuestions;

    async Task<IReadOnlyDictionary<string, string>> RuleServicesAsync(PrometheusClient prom, CancellationToken ct)
    {
        var asked = Interlocked.Increment(ref ruleQuestions);
        try
        {
            var fresh = await AlertReadSource.RuleServicesAsync(prom, ct);
            /* Ответ на более ранний вопрос мог прийти позже - новое он не затирает */
            lock (ruleLock)
                if (cache.Get<RuleNotes>(typeof(RuleNotes)) is not { } saved || asked > saved.Asked) cache.Set(typeof(RuleNotes), new RuleNotes(asked, fresh));
            return fresh;
        }
        catch (PrometheusUnavailableException) when (cache.Get<RuleNotes>(typeof(RuleNotes)) is not null)
        {
            return cache.Get<RuleNotes>(typeof(RuleNotes))!.Services;
        }
    }

    static IEnumerable<AlertHistoryEvent> ToEvents(IReadOnlyDictionary<string, string> labels, List<DateTimeOffset> points,
        DateTimeOffset[] coverage, DateTimeOffset to, AlertTargets targets, AlertItems items)
    {
        if (points.Count == 0) yield break;
        points.Sort();
        var rule = labels["alertname"];
        var target = targets.Display(labels);
        var item = items.Find(labels);
        var severity = labels.GetValueOrDefault("severity", "warning");
        var start = points[0];
        var previous = start;
        var hasGaps = false;
        for (var i = 1; i < points.Count; i++)
        {
            var next = points[i];
            var followingMinute = previous + Step;
            if (next > followingMinute)
            {
                var firstCovered = FirstCoveredAtOrAfter(coverage, followingMinute);
                if (firstCovered is { } observed && observed < next)
                {
                    var adjacent = observed == followingMinute;
                    yield return new AlertHistoryEvent(rule, target, severity, start, adjacent ? observed : previous,
                        Open: false, HasGaps: hasGaps || !adjacent, Item: item);
                    start = next;
                    hasGaps = false;
                }
                else hasGaps = true;
            }
            previous = next;
        }
        var open = previous == to;
        var firstQuietMinute = !open && FirstCoveredAtOrAfter(coverage, previous + Step) == previous + Step;
        yield return new AlertHistoryEvent(rule, target, severity, start, firstQuietMinute ? previous + Step : previous,
            open, HasGaps: hasGaps || (!open && !firstQuietMinute), Item: item);
    }

    static DateTimeOffset? FirstCoveredAtOrAfter(DateTimeOffset[] coverage, DateTimeOffset minute)
    {
        var index = Array.BinarySearch(coverage, minute);
        if (index < 0) index = ~index;
        return index < coverage.Length ? coverage[index] : null;
    }

    internal static string LabelKey(IReadOnlyDictionary<string, string> labels) =>
        string.Concat(labels.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key.Length}:{l.Key}{l.Value.Length}:{l.Value}"));

    static AlertStatus ToStatus(IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, string>? annotations,
        DateTimeOffset starts, double? duration, AlertTargets targets) => new(labels["alertname"],
        labels.GetValueOrDefault("severity", "warning"), targets.Display(labels), labels,
        annotations?.GetValueOrDefault("summary") ?? "", starts, duration, targets.ServerOf(labels));

    static IReadOnlyList<AlertCertificateStatus> Certificates(IReadOnlyList<PromSample> certs, DateTimeOffset now)
    {
        var results = new List<AlertCertificateStatus>();
        foreach (var cert in certs)
        {
            var url = cert.Labels.GetValueOrDefault("instance");
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0
                || cert.Value is not (> 0 and <= 253402300799)) continue;
            var expires = DateTimeOffset.UnixEpoch.AddSeconds(cert.Value.Value);
            results.Add(new AlertCertificateStatus(uri.Authority, url, expires, (int)Math.Floor((expires - now).TotalDays)));
        }
        return results.OrderBy(c => c.ExpiresAt).ThenBy(c => c.Url, StringComparer.Ordinal)
            .DistinctBy(c => c.Host, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
