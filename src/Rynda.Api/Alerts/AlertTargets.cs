using System.Net;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Alerts;

internal sealed class AlertTargets
{
    readonly IReadOnlyList<PromSample> samples;
    readonly Dictionary<string, string> nodesByHost;

    readonly PromLayout layout;
    readonly string? home;      // сервер, на котором работает сам Prometheus

    public AlertTargets(IReadOnlyList<PromSample> samples, PromLayout? layout = null, string? home = null)
    {
        this.samples = samples;
        this.layout = layout ?? PromLayout.Default;
        this.home = home;
        var nodeTargets = samples.Where(s => this.layout.IsNode(s.Labels.GetValueOrDefault("job", "")))
            .Select(s => (Node: s.Labels.GetValueOrDefault("server", ""),
                Host: Address(s.Labels.GetValueOrDefault("instance", "")).Host))
            .Where(t => ServerCodes.IsValid(t.Node)).ToArray();
        Nodes = nodeTargets.Select(t => t.Node).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        nodesByHost = nodeTargets.Where(t => t.Host.Length != 0).GroupBy(t => t.Host, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(t => t.Node).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Node, StringComparer.OrdinalIgnoreCase);
        Instances = samples.Select(s => s.Labels.GetValueOrDefault("instance", "")).Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<string> Nodes { get; }
    public IReadOnlyList<string> Instances { get; }

    /* Чем отличить алерты этого сервера: по его метке как она есть в Prometheus, а у целей без неё - по адресу */
    public IReadOnlyList<IReadOnlyDictionary<string, string>> LabelsOf(string node)
    {
        var label = layout.ServerLabel;
        string Own(PromSample s) => s.Labels.GetValueOrDefault(label, "");
        IEnumerable<string> Sorted(IEnumerable<string> values) => values.Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var here = samples.Where(s => NodeOf(s.Labels.GetValueOrDefault("instance", "")) == node);
        /* Серверы различаются самим адресом: это все цели на нём */
        if (label == "instance") return Sorted(here.Concat(samples.Where(s => layout.ServerOf(s.Labels) == node)).Select(Own)).Select(v => Labels(("instance", v))).ToArray();
        var named = label == "server" ? [node] : Sorted(samples.Where(s => layout.ServerOf(s.Labels) == node).Select(Own));
        return [.. named.Select(v => Labels((label, v))),
            .. Sorted(here.Where(s => Own(s).Length == 0).Select(s => s.Labels.GetValueOrDefault("instance", ""))).Select(v => Labels(("instance", v), (label, "")))];

        static IReadOnlyDictionary<string, string> Labels(params (string Name, string Value)[] pairs) => pairs.ToDictionary(p => p.Name, p => p.Value);
    }

    /* О каком сервере этот набор меток; null - не о сервере или не узнать */
    public string? ServerOf(IReadOnlyDictionary<string, string> labels)
    {
        var instance = labels.GetValueOrDefault("instance", "");
        if (layout.ServerLabel != "instance" && layout.ServerOf(labels) is { } named) return named;
        return IsWebAddress(instance) ? null : NodeOf(instance);
    }

    public string Display(IReadOnlyDictionary<string, string> labels)
    {
        var server = layout.ServerOf(labels) ?? "";
        if (labels.GetValueOrDefault("name") is { Length: > 0 } name)
            return server.Length > 0 ? $"{server} · {name}" : name;
        if (labels.GetValueOrDefault("instance") is not { Length: > 0 } instance)
            return server.Length > 0 ? server : labels.GetValueOrDefault("job", "");
        if (IsWebAddress(instance) && Uri.TryCreate(instance, UriKind.Absolute, out var url))
            return (url.Authority + url.PathAndQuery).TrimEnd('/');
        var (host, port) = Address(instance);
        var node = nodesByHost.GetValueOrDefault(host);
        if (node is null && home is not null && (host == "localhost" || host == "127.0.0.1") && (server.Length == 0 || server == home)) node = home;
        if (node is null) return instance;
        if (port.Length == 0) return node;
        return TargetIds.IsSsh(labels.GetValueOrDefault("job", ""), instance) ? $"{node}:{port} (SSH)" : $"{node}:{port}";
    }

    public string? NodeOf(string instance) => nodesByHost.GetValueOrDefault(Address(instance).Host);

    static bool IsWebAddress(string value) => value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    static (string Host, string Port) Address(string instance)
    {
        if (IPAddress.TryParse(instance.Trim('[', ']'), out var address)) return (address.ToString(), "");
        var asUri = IsWebAddress(instance) ? instance : "tcp://" + instance;
        if (!Uri.TryCreate(asUri, UriKind.Absolute, out var uri)) return ("", "");
        return (uri.IdnHost.Trim('[', ']'), uri.Port < 0 ? "" : uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
