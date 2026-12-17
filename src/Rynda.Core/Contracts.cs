using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rynda.Core;

/* Контракт API — форматы запросов и ответов (docs/api-design.md §2–§3). Одни и те же типы у сервера (Rynda.Api) и
   у клиентов (Rynda.Client → окно, телефон, CLI): поменять формат и забыть одну из сторон нельзя — не соберётся.
   JSON — camelCase (JsonSerializerDefaults.Web), время — UTC */

public sealed record LoginRequest(string? Password, string? DeviceName, string? Platform, Guid? InstallationId = null);
public sealed record LoginResponse(string Token, Guid DeviceId, bool MustChangePassword);
public sealed record PasswordRequest(string? Current, string? New);
/* Подключение по коду из мастера: подошёл ли он, нужно ли придумать пароль (первое устройство), и сам вход */
public sealed record PairCheckRequest(string? Code);
public sealed record PairInfo(string Version, bool NeedsPassword);
public sealed record PairRequest(string? Code, string? Password, string? DeviceName, string? Platform, Guid? InstallationId = null);
public sealed record MeResponse(Guid DeviceId, string Name, string Platform, bool MustChangePassword);
public sealed record DeviceInfo(Guid Id, string Name, string Platform, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, bool Current);

/* At — когда данные получены от Prometheus (ответ мог прийти из кеша API): «данные от …» в приложении — по нему.
   Hidden — сколько серверов скрыто владельцем (их нет в списке): «скрыто N» вместо молчания */
public sealed record ServersResponse(DateTimeOffset At, IReadOnlyList<ServerStatus> Servers, int Hidden = 0);
/* From/To — окно, которое запросил у Prometheus сам API (по его часам): график строится по нему, а не по часам
   устройства — иначе убежавшие часы ноутбука сдвигают точки к краю */
public sealed record SeriesResponse(string Server, string Metric, string Range, int StepSeconds, IReadOnlyList<ChartPoint> Points,
    DateTimeOffset? From = null, DateTimeOffset? To = null);
public sealed record ServicesResponse(DateTimeOffset At, IReadOnlyList<ServiceStatus> Services, IReadOnlyList<SiteStatus> Sites);
public sealed record CertInfo(string Url, DateTimeOffset ExpiresAt, double DaysLeft, bool Warning);

/* Список серверов для правки (GET/PATCH /settings/servers): одно место, где задаются названия, порядок и что
   скрыть. Position — место в списке с 1 (скрытые тоже на своих местах). InMonitoring — видит ли сервер Prometheus
   сейчас (null — Prometheus не ответил). Скрытый сервер не показывается нигде и не добавляется заново сам */
public sealed record ServerEntry(string Name, string Title, int Position, bool Hidden, bool NeedsTitle, bool? InMonitoring);
public sealed record ServerListResponse(IReadOnlyList<ServerEntry> Servers);
/* Что поменять: название, место (с 1) и/или скрыть-вернуть; не заданное — не меняется */
public sealed record ServerEditRequest(string? Title = null, int? Position = null, bool? Hidden = null);

/* Ошибка API (RFC 9457): code — машинный код, по нему клиент решает, что делать */
public sealed record ProblemResponse(int Status, string? Code, string? Title, string? Detail)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extensions { get; init; }
}
