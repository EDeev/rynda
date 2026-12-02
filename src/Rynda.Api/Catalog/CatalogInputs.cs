using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Rynda.Core;

namespace Rynda.Api.Catalog;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record NewCatalogGroup(Guid? Id, string? Code, string? Title, int Sort = 0);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EditCatalogGroup(long Version, string? Title, int? Sort);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record NewCatalogItem(Guid? Id, Guid? GroupId, string? Title, string? Url,
    string? Note, string?[]? Tags, int Sort = 0, CatalogCheck? Check = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EditCatalogItem(long Version, string? Title, string? Url, string?[]? Tags, int? Sort,
    JsonElement GroupId, JsonElement Note, JsonElement Check);

internal static partial class CatalogInputs
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Slug();

    internal static bool IsCode(string? value) => value is { Length: > 0 and <= 48 }
        && Slug().IsMatch(value);

    internal static bool IsLabel(string? value, int limit) => value is { Length: > 0 }
        && value.Length <= limit && !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    internal static bool IsUrl(string? value) => value is { Length: > 0 and <= 2000 }
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
        && !value.Contains('\\')
        && (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0
        && uri.IsWellFormedOriginalString();

    internal static bool IsNote(string? note) => note is null ||
        (note.Length <= 4000 && !note.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')));

    internal static string[]? NormalizeTags(string?[] tags)
    {
        if (tags.Length > 20) return null;
        var values = tags.Select(tag => tag?.Trim()).ToArray();
        return values.All(tag => IsLabel(tag, 50))
            ? values.Select(tag => tag!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : null;
    }

    internal static CatalogCheck? NormalizeCheck(string url, CatalogCheck? check) =>
        check is { Kind: "bb", Target: null } ? check with { Target = url } : check;

    internal static bool IsCheckAllowed(string url, CatalogCheck? check) => check switch
    {
        null => true,
        { Kind: "bb" } => IsUrl(check.Target),
        { Kind: "prom" or "http", Target: { Length: > 0 and <= 2000 } target } =>
            CatalogStatusService.IsAllowed(url, check.Kind, target),
        _ => false,
    };
}
