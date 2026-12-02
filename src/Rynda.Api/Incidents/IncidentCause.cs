using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rynda.Api.Alerts;
using Rynda.Api.Data;
using Rynda.Core;

namespace Rynda.Api.Incidents;

internal sealed record IncidentCause(string Key, string Title, string? Server, string? Service, string? Host, IncidentSignal Signal)
{
    internal static IncidentCause From(AlertEvent alert)
    {
        using var json = JsonDocument.Parse(alert.Labels);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (json.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var property in json.RootElement.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value)
                    labels[property.Name] = value;

        var server = labels.GetValueOrDefault("server") ?? alert.Server;
        var job = labels.GetValueOrDefault("job");
        var instance = labels.GetValueOrDefault("instance");
        var service = labels.GetValueOrDefault("service") ??
            (alert.AlertName == "ServiceDown" ? labels.GetValueOrDefault("name") : null) ?? alert.Service;
        var signal = IncidentSignal.Independent;
        var (host, port) = Endpoint(instance);
        if (host is not null && ServerCodes.IsValid(server) && alert.AlertName == "TargetDown" &&
            job == $"node_{server}" && port == 9100)
            signal = IncidentSignal.NodeExporter;
        else if (host is not null && alert.AlertName == "BlackboxProbeFailed" && job == "blackbox_ssh" && port == 31415)
            signal = IncidentSignal.SshProbe;
        else if (host is not null && alert.AlertName == "TargetDown" && job == "postgresql_dorm" && port == 9187 &&
            (server is null or "dorm"))
            signal = IncidentSignal.DirectTarget;

        /* Fingerprint служит для пары firing/resolved. Причину различают правило и цель
           с её измерениями (например, mountpoint). Реплика и серьёзность цель не меняют. */
        labels.Remove("alertname");
        labels.Remove("severity");
        labels.Remove("prometheus_replica");
        if (server is not null) labels["server"] = server;
        if (service is not null) labels["service"] = service;
        var key = instance is not null || labels.ContainsKey("name") || labels.ContainsKey("unit") ||
            labels.ContainsKey("service") || labels.ContainsKey("mountpoint")
            ? "alert:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{alert.AlertName.Length}:{alert.AlertName}{AlertReadService.LabelKey(labels)}")))
            : $"event:{alert.Id}";

        var title = alert.Summary ?? (alert.AlertName == "ServiceDown" && service is not null
            ? $"Сервис {service} недоступен" : alert.AlertName);
        return new IncidentCause(key, title, server, service, signal == IncidentSignal.Independent ? null : host, signal);
    }

    static (string? Host, int Port) Endpoint(string? value)
    {
        if (value is null || !Uri.TryCreate("tcp://" + value, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery is not ("" or "/") || uri.Fragment.Length != 0 ||
            uri.Port < 1 || !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) || IPAddress.IsLoopback(address))
            return (null, 0);

        return (address.ToString(), uri.Port);
    }
}
