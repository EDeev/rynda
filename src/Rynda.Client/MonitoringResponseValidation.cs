using Rynda.Core;

namespace Rynda.Client;

internal static class MonitoringResponseValidation
{
    internal static string Incomplete => Tr("API ответил неполными данными — возможно, его обновляют");

    internal static bool IsComplete(ServersResponse response) => Present(response.Servers);

    internal static bool IsComplete(ServicesResponse response) => Present(response.Services) && Present(response.Sites);

    internal static bool IsComplete(IReadOnlyList<CertInfo> response) => Present(response);

    internal static bool IsComplete(AlertsResponse response) => Present(response.Firing) && Present(response.Pending)
        && Present(response.Silenced) && Present(response.Silences) && Present(response.TargetsDown) && Present(response.Certs)
        && Present(response.Nodes) && Present(response.Instances);

    // System.Text.Json проверяет null у свойств, но допускает null среди элементов коллекции.
    internal static bool Present<T>(IReadOnlyList<T>? values) => values is not null && values.All(value => value is not null);
}
