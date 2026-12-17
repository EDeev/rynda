using System.Text.Json.Serialization;

namespace Rynda.Core;

public sealed record CatalogResponse(
    long Cursor, IReadOnlyList<CatalogGroupEntry> Groups, IReadOnlyList<CatalogItemEntry> Items);

public sealed record CatalogPage(
    long Cursor, int? NextOffset, IReadOnlyList<CatalogGroupEntry> Groups, IReadOnlyList<CatalogItemEntry> Items);

public sealed record CatalogGroupEntry(
    Guid Id, string Code, string Title, int Sort, long Version, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt);

public sealed record CatalogItemEntry(
    Guid Id, Guid? GroupId, string Title, string Url, string? Note, IReadOnlyList<string> Tags,
    int Sort, CatalogCheck? Check, long Version, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt,
    CatalogStatus? Status = null, bool Managed = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogCheck(string Kind, string? Target);

[JsonConverter(typeof(JsonStringEnumConverter<CatalogStatus>))]
public enum CatalogStatus
{
    [JsonStringEnumMemberName("unknown")] Unknown,
    [JsonStringEnumMemberName("ok")] Ok,
    [JsonStringEnumMemberName("down")] Down,
}
