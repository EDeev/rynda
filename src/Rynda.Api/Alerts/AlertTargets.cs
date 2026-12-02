using System.Net;
using Rynda.Api.Metrics;
using Rynda.Core;

namespace Rynda.Api.Alerts;

internal sealed class AlertTargets
{
    readonly IReadOnlyList<PromSample> samples;
    readonly Dictionary<string, string> nodesByHost;

    public AlertTargets(IReadOnlyList<PromSample> samples)
    {
        this.samples = samples;
        var nodeTargets = samples.Where(s => s.Labels.GetValueOrDefault("job", "").StartsWith("node_", StringComparison.Ordinal))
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

    public IEnumerable<string> UnlabelledInstances(string node) => samples.Where(s => string.IsNullOrEmpty(s.Labels.GetValueOrDefault("server")))
        .Select(s => s.Labels.GetValueOrDefault("instance", ""))
        .Where(s => s.Length != 0 && nodesByHost.GetValueOrDefault(Address(s).Host) == node)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    public string Display(IReadOnlyDictionary<string, string> labels)
    {
        var server = labels.GetValueOrDefault("server", "");
        if (labels.GetValueOrDefault("name") is { Length: > 0 } name)
            return server.Length > 0 ? $"{server} · {name}" : name;
        if (labels.GetValueOrDefault("instance") is not { Length: > 0 } instance)
            return server.Length > 0 ? server : labels.GetValueOrDefault("job", "");
        if (IsWebAddress(instance) && Uri.TryCreate(instance, UriKind.Absolute, out var url))
            return (url.Authority + url.PathAndQuery).TrimEnd('/');
        var (host, port) = Address(instance);
        var node = nodesByHost.GetValueOrDefault(host);
        if (node is null && (host == "localhost" || host == "127.0.0.1") && server is "" or "spb") node = "spb";
        if (node is null) return instance;
        if (port.Length == 0) return node;
        return port == "31415" ? $"{node}:{port} (SSH)" : $"{node}:{port}";
    }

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
