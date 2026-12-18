using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Resources;

/// <summary>
/// Modrinth v3 服务端兼容规则。字段形状与 Android 客户端的 ResourceProvider 对齐：
/// project.environment 是数组，version.environment 是字符串（旧接口可能放在 project_loader_fields）；
/// modpack 使用 mrpack_loaders 判断实际加载器，datapack 不要求请求的服务器加载器。
/// </summary>
internal static class ModrinthCompatibility
{
    private static readonly HashSet<string> ClientOnlyEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        "client_only", "singleplayer_only",
    };

    public static bool ProjectTypeMatches(JsonElement project, string type)
    {
        var types = ReadStrings(project, "project_types");
        if (types.Count == 0) types = ReadStrings(project, "project_type");
        return types.Count == 0 || types.Any(value => value.Equals(type, StringComparison.OrdinalIgnoreCase));
    }

    public static bool SupportsServer(JsonElement document)
    {
        var environment = EnvironmentValues(document);
        if (environment.Count > 0 && environment.All(value => ClientOnlyEnvironments.Contains(value)))
            return false;
        var sides = ReadStrings(document, "server_side");
        return sides.Count == 0 || !sides.All(value => value.Equals("unsupported", StringComparison.OrdinalIgnoreCase));
    }

    public static void ValidateProject(JsonElement project, string projectId, string type)
    {
        if (!ProjectTypeMatches(project, type))
            throw new InvalidDataException($"{projectId} 的项目类型与请求的 {type} 不一致");
        if (!SupportsServer(project))
            throw new InvalidDataException($"{projectId} 仅支持客户端或不支持服务端");
    }

    public static void ValidateVersion(JsonElement version, string projectId, string type, string gameVersion, string loader)
    {
        if (!SupportsServer(version))
            throw new InvalidDataException($"{projectId} 的该版本不支持服务端");
        ValidateGameVersion(version, projectId, gameVersion);
        ValidateLoader(version, projectId, type, loader);
    }

    private static void ValidateGameVersion(JsonElement version, string projectId, string gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion)) return;
        var versions = ReadStrings(version, "game_versions");
        if (versions.Count > 0 && !versions.Any(value => value.Equals(gameVersion, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"{projectId} 不支持 Minecraft {gameVersion}");
    }

    private static void ValidateLoader(JsonElement version, string projectId, string type, string loader)
    {
        var selected = loader.Trim().ToLowerInvariant();
        if (selected.Length == 0) return;
        if (type == "datapack")
        {
            var datapackLoaders = ReadStrings(version, "loaders").Select(value => value.ToLowerInvariant()).ToList();
            if (datapackLoaders.Count > 0 && !datapackLoaders.Contains("datapack"))
                throw new InvalidDataException($"{projectId} 的该版本不是数据包文件");
            return;
        }

        var loaders = ReadStrings(version, "loaders").Select(value => value.ToLowerInvariant()).ToList();
        if (type == "modpack")
        {
            var mrpack = ReadStrings(version, "mrpack_loaders").Select(value => value.ToLowerInvariant()).ToList();
            loaders = mrpack.Count > 0 ? mrpack : loaders.Where(value => value != "mrpack").ToList();
        }
        if (loaders.Count == 0) return;

        var accepted = AcceptedLoaders(type, selected);
        if (!loaders.Any(accepted.Contains))
            throw new InvalidDataException($"{projectId} 不支持 {loader}");
    }

    /// <summary>与客户端 resourceSearchLoaders 一致：Paper 可安装 Bukkit/Spigot 插件等。</summary>
    private static HashSet<string> AcceptedLoaders(string type, string selected)
    {
        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selected };
        if (type != "plugin") return accepted;
        switch (selected)
        {
            case "paper":
                accepted.UnionWith(["paper", "spigot", "bukkit"]);
                break;
            case "purpur":
                accepted.UnionWith(["purpur", "paper", "spigot", "bukkit"]);
                break;
            case "spigot":
                accepted.UnionWith(["spigot", "bukkit"]);
                break;
            case "waterfall":
                accepted.UnionWith(["waterfall", "bungeecord"]);
                break;
        }
        return accepted;
    }

    private static List<string> EnvironmentValues(JsonElement document)
    {
        if (document.ValueKind == JsonValueKind.Object &&
            document.TryGetProperty("project_loader_fields", out var fields) &&
            fields.ValueKind == JsonValueKind.Object)
        {
            var values = ReadStrings(fields, "environment");
            if (values.Count > 0) return values;
        }
        return ReadStrings(document, "environment");
    }

    private static List<string> ReadStrings(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return [];
        if (value.ValueKind == JsonValueKind.String) return [value.GetString()!];
        if (value.ValueKind != JsonValueKind.Array) return [];
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                result.Add(text);
        return result;
    }
}
