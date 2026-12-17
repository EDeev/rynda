using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Watches;

/* В тексте алерта - название, которое дал человек, а не адрес: "Не отвечает база Магазин". Правило в Prometheus его не знает,
   а адрес при этом остаётся в цели алерта */
internal static class WatchNames
{
    public static IReadOnlyList<AlertmanagerAlert> Named(this IReadOnlyList<AlertmanagerAlert> alerts, IReadOnlyList<Watch> watches) =>
        watches.Count == 0 ? alerts : alerts.Select(a => a with { Annotations = Named(a.Annotations, a.Labels, watches) }).ToList();

    public static IReadOnlyDictionary<string, string>? Named(IReadOnlyDictionary<string, string>? notes, IReadOnlyDictionary<string, string> labels, IReadOnlyList<Watch> watches)
    {
        if (notes is null || !notes.TryGetValue("summary", out var summary) || !labels.TryGetValue("instance", out var instance) || instance.Length == 0) return notes;
        var job = labels.GetValueOrDefault("job");
        if (watches.FirstOrDefault(w => w.Target == instance && OwnJobs.Of(w.Kind) == job) is not { } watch) return notes;
        return new Dictionary<string, string>(notes) { ["summary"] = summary.Replace(instance, watch.Title, StringComparison.Ordinal) };
    }
}
