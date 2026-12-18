using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rolithax.Plugin.DaemonExtensions.Resources;

/// <summary>
/// 跨来源资源身份匹配，与共享解析器 ResourceResolver.identityTokens 对齐：
/// slug 去首尾空白并转小写；name 去首尾空白、转小写并把连续空白折叠为单空格。
/// </summary>
internal static partial class ResourceIdentity
{
    public static HashSet<string> FromProject(JsonElement project)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (project.ValueKind != JsonValueKind.Object) return tokens;
        var slug = ReadString(project, "slug");
        if (!string.IsNullOrWhiteSpace(slug)) tokens.Add("slug:" + slug.Trim().ToLowerInvariant());
        var name = ReadString(project, "name");
        if (string.IsNullOrWhiteSpace(name)) name = ReadString(project, "title");
        var normalized = NormalizeName(name);
        if (normalized.Length > 0) tokens.Add("name:" + normalized);
        return tokens;
    }

    public static string NormalizeName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? string.Empty : Whitespace().Replace(name.Trim().ToLowerInvariant(), " ");

    public static HashSet<string> Union(IEnumerable<IEnumerable<string>> tokenSets)
    {
        var union = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in tokenSets) union.UnionWith(set);
        return union;
    }

    public static bool Overlaps(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return false;
        return left.Count <= right.Count ? left.Any(right.Contains) : right.Any(left.Contains);
    }

    public static bool IsLookupFailure(Exception error) =>
        error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException;

    private static string? ReadString(JsonElement project, string property) =>
        project.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
