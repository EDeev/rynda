using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Alerts;

public sealed class SilenceService(Alertmanager alertmanager, AlertReadService reads, TimeProvider time, ILogger<SilenceService> log)
{
    const double MaxHours = 90 * 24;
    const string Author = "Rynda";
    static readonly SemaphoreSlim EditGate = new(1);
    /* Без одной из этих меток алерт не привязан ни к чему, и заглушка накрыла бы всё правило */
    static readonly string[] ScopeLabels = ["instance", "server", "name"];

    public Task<IReadOnlyList<AlertSilence>> ListAsync(CancellationToken ct) => AlertReadSource.ActiveSilencesAsync(alertmanager, ct);

    public Task<IResult> CreateAsync(Guid device, CreateSilenceRequest request, CancellationToken ct) => AuditAsync(device, "create", null, async () =>
    {
        var reason = Reason(request.Reason, request.Hours);
        var groups = await ResolveMatchersAsync(request.Target, request.Labels, ct);
        var now = time.GetUtcNow();
        var end = now.AddHours(request.Hours);
        var ids = new List<string>();
        try
        {
            foreach (var matchers in groups)
            {
                var id = await alertmanager.SaveSilenceAsync(new SilenceWrite(matchers, now, end, Author, reason), ct);
                ids.Add(id);
                Audit(device, "create", id, "applied");
            }
        }
        catch (AlertmanagerUnavailableException) when (ids.Count > 0)
        {
            Audit(device, "create", null, "partially_confirmed");
            return Problems.AlertmanagerUnavailable(
                Tr("Alertmanager подтвердил создание части заглушек. Результат последнего запроса неизвестен. Проверьте список заглушек перед повторной попыткой."),
                ids);
        }
        return Results.Ok(new CreatedSilences(ids));
    });

    public Task<IResult> ExtendAsync(Guid device, string id, ExtendSilenceRequest request, CancellationToken ct) =>
        AuditAsync(device, "extend", ParseId(id), async () =>
        {
            var silenceId = RequireId(id);
            var reason = Reason(request.Reason, request.Hours);
            await EditGate.WaitAsync(ct);
            try
            {
                using var doc = await alertmanager.GetSilenceAsync(silenceId, ct);
                if (doc is null) throw BadSilenceRequest.NotFound();
                var silence = Alertmanager.Parse(() => AlertReadSource.ReadSilence(doc.RootElement));
                if (silence.Id != silenceId.ToString("D"))
                    throw new AlertmanagerUnavailableException(Tr("Alertmanager вернул другую заглушку."));
                var now = time.GetUtcNow();
                if (silence.State == "expired" || silence.EndsAt <= now)
                    throw new BadSilenceRequest(Tr("Срок заглушки уже истёк. Создайте новую."));
                if ((silence.EndsAt - now).TotalHours > MaxHours - request.Hours)
                    throw new BadSilenceRequest(Tr("После продления заглушка должна закончиться в пределах 90 дней."));
                var end = silence.EndsAt.AddHours(request.Hours);
                var extended = await alertmanager.SaveSilenceAsync(new SilenceWrite(silence.Matchers, silence.StartsAt, end,
                    Author, reason, silence.Id), ct);
                Audit(device, "extend", extended, "applied");
                return Results.Ok(new ExtendedSilence(extended));
            }
            finally { EditGate.Release(); }
        });

    public Task<IResult> RemoveAsync(Guid device, string id, CancellationToken ct) => AuditAsync(device, "remove", ParseId(id), async () =>
    {
        var silenceId = RequireId(id);
        await EditGate.WaitAsync(ct);
        try
        {
            if (!await alertmanager.DeleteSilenceAsync(silenceId, ct)) throw BadSilenceRequest.NotFound();
            Audit(device, "remove", silenceId.ToString("D"), "applied");
            return Results.NoContent();
        }
        finally { EditGate.Release(); }
    });

    async Task<IReadOnlyList<IReadOnlyList<SilenceMatcher>>> ResolveMatchersAsync(string? target,
        IReadOnlyDictionary<string, string>? labels, CancellationToken ct)
    {
        if (target is not { Length: > 0 and <= 2057 }) throw InvalidTarget();
        if (target == "alert") return [await ExactAlertAsync(labels, ct)];
        if (labels is not null) throw new BadSilenceRequest(Tr("Поле labels используется только для цели alert."));
        var separator = target.IndexOf(':');
        if (separator < 0) throw InvalidTarget();
        var kind = target[..separator];
        var value = target[(separator + 1)..];
        if (!ValidValue(value)) throw InvalidTarget();

        switch (kind)
        {
            case "node":
                if (!ServerCodes.IsValid(value)) throw new BadSilenceRequest(Tr("Неверный код узла."));
                var nodes = await LoadTargetsAsync(ct);
                if (!nodes.Nodes.Contains(value, StringComparer.Ordinal)) throw new BadSilenceRequest(Tr("Узла нет в мониторинге."));
                return nodes.LabelsOf(value).Select(labels => (IReadOnlyList<SilenceMatcher>)labels.Select(p => Equal(p.Key, p.Value)).ToArray()).ToArray();
            case "instance":
                var targets = await LoadTargetsAsync(ct);
                if (!targets.Instances.Contains(value, StringComparer.Ordinal)) throw new BadSilenceRequest(Tr("Цели нет в мониторинге."));
                return [[Equal("instance", value)]];
            case "rule":
                var rules = await AlertReadSource.RulesAsync(reads.Prometheus(), ct);
                if (!rules.Any(r => r.Name == value)) throw new BadSilenceRequest(Tr("Правила нет в мониторинге."));
                return [[Equal("alertname", value)]];
            default:
                throw InvalidTarget();
        }
    }

    Task<AlertTargets> LoadTargetsAsync(CancellationToken ct) => reads.TargetsAsync(ct);

    async Task<IReadOnlyList<SilenceMatcher>> ExactAlertAsync(IReadOnlyDictionary<string, string>? labels, CancellationToken ct)
    {
        bool Scoped(string key) => ValidValue(labels.GetValueOrDefault(key));
        if (labels is null || !Scoped("alertname") || !ValidLabels(labels) || !ScopeLabels.Any(Scoped) && !Scoped(await reads.ServerLabelAsync()))
            throw new BadSilenceRequest(Tr("Укажите метки текущего алерта, включая alertname и instance, server или name."));

        var am = AlertReadSource.GetAlertmanagerAlertsAsync(alertmanager, ct);
        var prom = AlertReadSource.CurrentAlertsAsync(reads.Prometheus(), ct);
        await Task.WhenAll(am, prom);
        var available = (await am).Select(a => a.Labels).Concat((await prom).Where(a => a.State == "pending").Select(a => a.Labels));
        var candidates = available.Where(candidate => labels.All(p => candidate.TryGetValue(p.Key, out var v) && v == p.Value))
            .DistinctBy(AlertReadService.LabelKey).Take(2).ToArray();
        if (candidates.Length != 1 || !ValidLabels(candidates[0]))
            throw new BadSilenceRequest(Tr("Метки должны однозначно определять текущий алерт. Обновите обзор."));
        return candidates[0].OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => Equal(p.Key, p.Value)).ToArray();
    }

    static string Reason(string? reason, double hours)
    {
        if (!double.IsFinite(hours) || hours is < 1 or > MaxHours)
            throw new BadSilenceRequest(Tr("Срок должен быть от 1 часа до 90 дней."));
        var text = reason?.Trim();
        if (text is not { Length: >= 1 and <= 500 } || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new BadSilenceRequest(Tr("Укажите причину заглушки длиной от 1 до 500 символов."));
        return text;
    }

    static bool ValidValue(string? value) => value is { Length: >= 1 and <= 2048 } && !value.Any(char.IsControl)
        && string.Equals(value, value.Trim(), StringComparison.Ordinal);

    static bool ValidLabels(IReadOnlyDictionary<string, string> labels) => labels.Count <= 64
        && labels.All(p => ValidLabel(p.Key) && p.Value is { Length: <= 2048 } && !p.Value.Any(char.IsControl));

    static bool ValidLabel(string name) => name is { Length: >= 1 and <= 128 } && !name.StartsWith("__", StringComparison.Ordinal)
        && name[0] is not (>= '0' and <= '9') && name.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_');

    static SilenceMatcher Equal(string name, string value) => new(name, value, IsRegex: false, IsEqual: true);
    static BadSilenceRequest InvalidTarget() => new(Tr("Укажите узел (node:), правило (rule:), цель (instance:) или алерт (alert)."));
    static string? ParseId(string id) => id.Length == 36 && Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty
        ? guid.ToString("D") : null;
    static Guid RequireId(string id) => ParseId(id) is { } parsed ? Guid.Parse(parsed) : throw new BadSilenceRequest(Tr("Неверный идентификатор заглушки."));

    async Task<IResult> AuditAsync(Guid device, string action, string? id, Func<Task<IResult>> write)
    {
        try { return await write(); }
        catch (BadSilenceRequest e)
        {
            Audit(device, action, id, e.Missing ? "not_found" : "invalid_request");
            return e.Missing ? Problems.Of(404, "silence_not_found", Tr("Заглушка не найдена"), e.Message) : Problems.BadRequest(e.Message);
        }
        catch (OperationCanceledException)
        {
            Audit(device, action, id, "cancelled");
            throw;
        }
        catch
        {
            Audit(device, action, id, "failed");
            throw;
        }
    }

    void Audit(Guid device, string action, string? silenceId, string outcome) =>
        log.LogInformation("Операция с заглушкой {Action} {DeviceId} {SilenceId} {Outcome}", action, device, silenceId, outcome);

    sealed class BadSilenceRequest(string message, bool missing = false) : Exception(message)
    {
        public bool Missing => missing;
        public static BadSilenceRequest NotFound() => new(Tr("Обновите список заглушек и повторите."), missing: true);
    }
}
