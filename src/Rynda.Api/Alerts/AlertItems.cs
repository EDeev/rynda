using Rynda.Api.Metrics;

namespace Rynda.Api.Alerts;

/* Какой службе или сайту принадлежит событие. Сначала спрашиваем само правило: его пояснение rynda_service называет задание
   или адрес сайта (нужно правилам, которые следят за службой со стороны). Такой службы нет в списке - это название для строки
   в "Прочем", с приставкой other:. Нет пояснения - по меткам цели. null - ни к чему из нынешнего списка */
internal sealed class AlertItems
{
    readonly Dictionary<(string Job, string Instance), List<(string Server, string Id)>> byTarget = [];
    readonly Dictionary<(string Job, string Server), List<string>> byJob = [];
    readonly IReadOnlySet<(string Job, string Server)> alwaysOne;
    readonly PromLayout layout;
    readonly Dictionary<string, List<string>> byName = new(StringComparer.OrdinalIgnoreCase);
    readonly IReadOnlyDictionary<string, string> ruleServices;

    /* alwaysOne - задания, у которых на сервере за всё время истории была одна цель */
    public AlertItems(IReadOnlyList<PromSample> targets, PromLayout layout, AlertTargets names, IReadOnlyDictionary<string, string> ruleServices,
        IReadOnlySet<(string Job, string Server)>? alwaysOne = null)
    {
        this.layout = layout;
        this.alwaysOne = alwaysOne ?? new HashSet<(string, string)>();
        this.ruleServices = ruleServices;
        foreach (var t in targets)
        {
            var (job, instance) = (t.Labels.GetValueOrDefault("job", ""), t.Labels.GetValueOrDefault("instance", ""));
            var server = t.Labels.GetValueOrDefault("server");
            var id = layout.IsWeb(job) ? TargetIds.Site(instance)
                : layout.IsProbe(job) ? TargetIds.Port(job, server ?? names.NodeOf(instance), instance) : TargetIds.Service(job, server, instance);
            if (!byTarget.TryGetValue((job, instance), out var same)) byTarget[(job, instance)] = same = [];
            same.Add((server ?? "", id));
            if (!layout.IsProbe(job)) Add(byJob, (job, server ?? ""), id);
            Name(job, id);
            if (layout.IsWeb(job) && Uri.TryCreate(instance, UriKind.Absolute, out var url)) Name((url.Authority + url.AbsolutePath).TrimEnd('/'), id);
        }
    }

    void Name(string name, string id) => Add(byName, name, id);

    static void Add<T>(Dictionary<T, List<string>> to, T key, string id) where T : notnull
    {
        if (!to.TryGetValue(key, out var ids)) to[key] = ids = [];
        if (!ids.Contains(id)) ids.Add(id);
    }

    public string? Find(IReadOnlyDictionary<string, string> labels)
    {
        if (labels.GetValueOrDefault("alertname") is { } rule && ruleServices.TryGetValue(rule, out var service))
            return byName.TryGetValue(service, out var ids) && ids.Count == 1 ? ids[0] : "other:" + service;
        /* С меткой name событие говорит об отдельной программе (юнит systemd), а не о цели, с которой снят показатель */
        if (labels.GetValueOrDefault("name") is { Length: > 0 }) return null;
        var job = labels.GetValueOrDefault("job", "");
        var server = layout.ServerOf(labels) ?? "";
        /* Адреса вроде localhost:9187 повторяются на разных серверах - тогда решает сервер */
        if (byTarget.TryGetValue((job, labels.GetValueOrDefault("instance", "")), out var exact))
        {
            /* В метках события или цели сервера может не быть вовсе: тогда верим адресу, если цель одна */
            if (exact.FirstOrDefault(x => x.Server == server) is { Id: { } own }) return own;
            return exact is [var only] && (server.Length == 0 || only.Server.Length == 0) ? only.Id : null;
        }
        /* За месяц у цели мог смениться адрес. Это та же служба, только если цель у задания на этом сервере всегда была одна:
           иначе сбой удалённого экземпляра достался бы оставшемуся */
        return alwaysOne.Contains((job, server)) && byJob.TryGetValue((job, server), out var same) && same.Count == 1 ? same[0] : null;
    }
}
