using System.Globalization;
using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Resources;

internal sealed record CurseForgeDependencyInfo(long ModId, int RelationType, long? FixedVersionId);

internal sealed record CurseForgeFileInfo(
    long ProjectId,
    long FileId,
    string FileName,
    string DisplayName,
    string? DownloadUrl,
    long FileLength,
    string Sha1,
    IReadOnlyList<CurseForgeDependencyInfo> Dependencies);

/// <summary>
/// CurseForge 文件元数据校验：与 Android 客户端 CurseForgeResourceProvider 的规则对齐，
/// 只放行可服务端运行、加载器与游戏版本匹配、带可信 SHA-1 的安全 .jar 模组文件。
/// </summary>
internal static class CurseForgeCompatibility
{
    private const int ModClassId = 6;
    private const int RequiredRelation = 3;
    private const int IncompatibleRelation = 5;

    private static readonly Dictionary<string, string> LoaderTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["forge"] = "Forge",
        ["cauldron"] = "Cauldron",
        ["liteloader"] = "LiteLoader",
        ["fabric"] = "Fabric",
        ["quilt"] = "Quilt",
        ["neoforge"] = "NeoForge",
    };

    private static readonly Dictionary<string, int> ModLoaderTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["forge"] = 1,
        ["cauldron"] = 2,
        ["liteloader"] = 3,
        ["fabric"] = 4,
        ["quilt"] = 5,
        ["neoforge"] = 6,
    };

    /// <summary>CurseForge ModLoaderType 数值映射（1 Forge / 2 Cauldron / 3 LiteLoader / 4 Fabric / 5 Quilt / 6 NeoForge）。</summary>
    public static int? ModLoaderType(string loader)
    {
        var normalized = NormalizeLoader(loader);
        return ModLoaderTypes.TryGetValue(normalized, out var value) ? value : null;
    }

    public static bool TryParseId(string? value, out long id)
    {
        id = 0;
        if (string.IsNullOrEmpty(value) || value.Length > 18) return false;
        foreach (var ch in value)
            if (ch is < '0' or > '9') return false;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    public static JsonElement UnwrapData(JsonElement document)
    {
        if (document.ValueKind == JsonValueKind.Object)
        {
            if (!document.TryGetProperty("data", out var data)) return document;
            if (data.ValueKind == JsonValueKind.Object) return data;
            if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() == 1 && data[0].ValueKind == JsonValueKind.Object)
                return data[0];
        }
        throw new InvalidDataException("CurseForge 响应格式无效");
    }

    public static void ValidateProject(JsonElement project, long projectId)
    {
        if (project.ValueKind != JsonValueKind.Object) throw new InvalidDataException("CurseForge 项目响应格式无效");
        if (!TryGetInt64(project, "id", out var id) || id != projectId)
            throw new InvalidDataException("CurseForge 项目与请求不匹配");
        if (project.TryGetProperty("classId", out var classId) && classId.ValueKind != JsonValueKind.Null)
        {
            if (classId.ValueKind != JsonValueKind.Number || !classId.TryGetInt32(out var value) || value != ModClassId)
                throw new InvalidDataException($"{projectId} 不是 CurseForge 模组");
        }
    }

    /// <summary>依赖元数据只用于身份比对；若最小响应省略 id/classId 则允许，出现时必须与请求一致。</summary>
    public static void ValidateDependencyProject(JsonElement project, long projectId)
    {
        if (project.ValueKind != JsonValueKind.Object) throw new InvalidDataException("CurseForge 项目响应格式无效");
        if (project.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null &&
            (!id.TryGetInt64(out var value) || value != projectId))
            throw new InvalidDataException("CurseForge 项目与请求不匹配");
        if (project.TryGetProperty("classId", out var classId) && classId.ValueKind != JsonValueKind.Null &&
            (classId.ValueKind != JsonValueKind.Number || !classId.TryGetInt32(out var cls) || cls != ModClassId))
            throw new InvalidDataException($"{projectId} 不是 CurseForge 模组");
    }

    public static CurseForgeFileInfo ParseFile(JsonElement file, long projectId, long fileId, string gameVersion, string loader)
    {
        if (file.ValueKind != JsonValueKind.Object) throw new InvalidDataException("CurseForge 文件元数据无效");
        if (!TryGetInt64(file, "id", out var id) || id != fileId)
            throw new InvalidDataException("CurseForge 文件与请求不匹配");
        if (file.TryGetProperty("modId", out var modIdValue) && modIdValue.ValueKind != JsonValueKind.Null &&
            (!TryGetInt64(file, "modId", out var modId) || modId != projectId))
            throw new InvalidDataException("CurseForge 文件不属于指定项目");

        ValidateAvailability(file, projectId);
        ValidateServerSupport(file, projectId);
        ValidateGameVersion(file, projectId, gameVersion);
        ValidateLoader(file, projectId, loader);
        var fileName = RequireSafeFileName(file, projectId);
        var fileLength = RequireFileLength(file, projectId);
        var sha1 = RequireSha1(file, projectId);
        var downloadUrl = ReadDownloadUrl(file, projectId);
        var displayName = file.TryGetProperty("displayName", out var display) && display.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(display.GetString())
            ? display.GetString()!
            : fileName;
        return new CurseForgeFileInfo(projectId, fileId, fileName, displayName, downloadUrl, fileLength, sha1, ParseDependencies(file));
    }

    public static void ValidateAvailability(JsonElement file, long projectId)
    {
        if (!file.TryGetProperty("isAvailable", out var available)) return;
        if (available.ValueKind == JsonValueKind.False) throw new InvalidDataException($"{projectId} 的该文件已不可用");
        if (available.ValueKind is JsonValueKind.True or JsonValueKind.Null) return;
        throw new InvalidDataException($"{projectId} 的文件可用状态无效");
    }

    public static bool SupportsServer(JsonElement file)
    {
        var tags = ReadStrings(file, "gameVersions");
        var hasClient = tags.Any(value => value.Equals("Client", StringComparison.OrdinalIgnoreCase));
        var hasServer = tags.Any(value => value.Equals("Server", StringComparison.OrdinalIgnoreCase));
        return !hasClient || hasServer;
    }

    public static void ValidateServerSupport(JsonElement file, long projectId)
    {
        if (!SupportsServer(file)) throw new InvalidDataException($"{projectId} 仅支持客户端或不支持服务端");
    }

    public static void ValidateGameVersion(JsonElement file, long projectId, string gameVersion)
    {
        if (string.IsNullOrWhiteSpace(gameVersion)) return;
        var versions = ReadStrings(file, "gameVersions").Where(value => !IsNonGameVersionTag(value));
        if (!versions.Any(value => string.Equals(value.Trim(), gameVersion.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"{projectId} 不支持 Minecraft {gameVersion}");
    }

    private static bool IsNonGameVersionTag(string tag)
    {
        var trimmed = tag.Trim();
        if (trimmed.Length == 0) return true;
        if (trimmed.Equals("Client", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Server", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith("Java ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Java", StringComparison.OrdinalIgnoreCase)) return true;
        return ModLoaderTypes.ContainsKey(NormalizeLoader(trimmed));
    }

    public static bool LoaderMatches(JsonElement file, string loader)
    {
        var normalized = NormalizeLoader(loader);
        if (normalized.Length == 0) return true;
        if (!LoaderTags.TryGetValue(normalized, out var tag)) return false;
        var expected = NormalizeLoader(tag);
        return ReadStrings(file, "gameVersions").Any(value => NormalizeLoader(value) == expected);
    }

    public static void ValidateLoader(JsonElement file, long projectId, string loader)
    {
        if (string.IsNullOrWhiteSpace(loader)) return;
        if (!LoaderMatches(file, loader)) throw new InvalidDataException($"{projectId} 不支持 {loader}");
    }

    public static string RequireSha1(JsonElement file, long projectId)
    {
        if (file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in hashes.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!TryGetInt32(entry, "algo", out var algo) || algo != 1) continue;
                if (!entry.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) continue;
                var sha1 = value.GetString();
                if (sha1 is { Length: 40 } && sha1.All(Uri.IsHexDigit)) return sha1.ToLowerInvariant();
            }
        }
        throw new InvalidDataException("缺少可信的 CurseForge SHA-1 摘要，拒绝安装");
    }

    public static string RequireSafeFileName(JsonElement file, long projectId)
    {
        if (!file.TryGetProperty("fileName", out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"{projectId} 的文件名无效");
        var name = value.GetString();
        if (!ResourceMirrors.IsSafeModFileName(name))
            throw new InvalidDataException($"{projectId} 的文件名无效或不是安全的 .jar 文件");
        return name!;
    }

    public static long RequireFileLength(JsonElement file, long projectId)
    {
        if (!TryGetInt64(file, "fileLength", out var length) || length <= 0 || length > InstallBudget.SingleFileLimit)
            throw new InvalidDataException($"{projectId} 的文件长度无效或超过 1 GB");
        return length;
    }

    public static string? ReadDownloadUrl(JsonElement file, long projectId)
    {
        if (!file.TryGetProperty("downloadUrl", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"{projectId} 的下载地址无效");
        var url = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(url)) return null;
        try { ResourceMirrors.ValidateDownloadUrl(url); }
        catch (InvalidDataException error) { throw new InvalidDataException($"CurseForge 下载地址无效：{error.Message}"); }
        return url;
    }

    public static IReadOnlyList<CurseForgeDependencyInfo> ParseDependencies(JsonElement file)
    {
        if (!file.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind == JsonValueKind.Null) return [];
        if (dependencies.ValueKind != JsonValueKind.Array) throw new InvalidDataException("CurseForge 文件依赖信息无效");
        var result = new List<CurseForgeDependencyInfo>();
        foreach (var dependency in dependencies.EnumerateArray())
        {
            if (dependency.ValueKind != JsonValueKind.Object) throw new InvalidDataException("CurseForge 文件依赖信息无效");
            if (!dependency.TryGetProperty("relationType", out _)) continue;
            if (!TryGetInt32(dependency, "relationType", out var relationType))
                throw new InvalidDataException("CurseForge 文件依赖关系无效");
            if (!TryGetInt64(dependency, "modId", out var modId) || modId <= 0)
            {
                if (relationType == RequiredRelation) throw new InvalidDataException("CurseForge 必需依赖信息无效");
                continue;
            }
            result.Add(new CurseForgeDependencyInfo(modId, relationType, ReadFixedVersion(dependency, relationType)));
        }
        return result;
    }

    /// <summary>
    /// 3=required：必须出现在同 provider 的请求批次中；带固定版本要求（fileId/versionId）时版本必须一致。
    /// 5=incompatible：不得与批次中同一 CurseForge 模组共存。1/6 embedded 及其它 optional 关系忽略。
    /// </summary>
    public static void ValidateDependencies(CurseForgeFileInfo file, IReadOnlyDictionary<string, string> selectedVersions)
    {
        foreach (var dependency in file.Dependencies)
        {
            var modId = dependency.ModId.ToString(CultureInfo.InvariantCulture);
            if (dependency.RelationType == RequiredRelation)
            {
                if (!selectedVersions.TryGetValue(modId, out var selectedVersion))
                    throw new InvalidDataException($"缺少必需依赖 {modId}");
                EnsureFixedVersion(dependency, selectedVersion);
            }
            else if (dependency.RelationType == IncompatibleRelation)
            {
                if (dependency.ModId == file.ProjectId) continue;
                if (selectedVersions.ContainsKey(modId))
                    throw new InvalidDataException($"资源 {file.ProjectId} 与 {modId} 不兼容");
            }
        }
    }

    /// <summary>
    /// 跨来源等价复用：同 provider 未选中的 required/incompatible 依赖再按 slug/name 与另一来源已选项匹配。
    /// 无固定版本要求的 required 依赖命中等价已选项时视为已满足；带固定版本时不得放宽。
    /// </summary>
    public static async Task ValidateDependenciesAsync(CurseForgeFileInfo file,
        IReadOnlyDictionary<string, string> selectedVersions,
        IReadOnlySet<string> otherProviderIdentities,
        Func<long, CancellationToken, Task<IReadOnlySet<string>>> loadOtherProviderIdentity,
        CancellationToken token)
    {
        async Task<(IReadOnlySet<string>? Tokens, Exception? Error)> TryLoadAsync(long modId)
        {
            try
            {
                return (await loadOtherProviderIdentity(modId, token), null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (ResourceIdentity.IsLookupFailure(error))
            {
                return (null, error);
            }
        }

        foreach (var dependency in file.Dependencies)
        {
            var modId = dependency.ModId.ToString(CultureInfo.InvariantCulture);
            if (dependency.RelationType == RequiredRelation)
            {
                if (selectedVersions.TryGetValue(modId, out var selectedVersion))
                {
                    EnsureFixedVersion(dependency, selectedVersion);
                    continue;
                }
                if (otherProviderIdentities.Count > 0)
                {
                    var (tokens, error) = await TryLoadAsync(dependency.ModId);
                    if (tokens is not null && ResourceIdentity.Overlaps(tokens, otherProviderIdentities))
                    {
                        if (dependency.FixedVersionId is not null)
                            throw new InvalidDataException($"缺少必需依赖 {modId}：固定版本不能由其它来源的等价资源满足");
                        continue;
                    }
                    if (error is not null)
                        throw new InvalidDataException($"缺少必需依赖 {modId}（无法读取依赖元数据：{error.Message}）", error);
                }
                throw new InvalidDataException($"缺少必需依赖 {modId}");
            }
            else if (dependency.RelationType == IncompatibleRelation)
            {
                if (dependency.ModId == file.ProjectId) continue;
                if (selectedVersions.ContainsKey(modId))
                    throw new InvalidDataException($"资源 {file.ProjectId} 与 {modId} 不兼容");
                if (otherProviderIdentities.Count > 0)
                {
                    var (tokens, error) = await TryLoadAsync(dependency.ModId);
                    if (tokens is not null && ResourceIdentity.Overlaps(tokens, otherProviderIdentities))
                        throw new InvalidDataException($"资源 {file.ProjectId} 与 {modId} 不兼容");
                    if (error is not null)
                        throw new InvalidDataException($"无法检查 {file.ProjectId} 的不兼容依赖 {modId}（{error.Message}）", error);
                }
            }
        }
    }

    private static void EnsureFixedVersion(CurseForgeDependencyInfo dependency, string selectedVersion)
    {
        if (dependency.FixedVersionId is { } fixedVersion &&
            (!TryParseId(selectedVersion, out var selectedFileId) || selectedFileId != fixedVersion))
            throw new InvalidDataException($"依赖 {dependency.ModId} 需要指定版本 {fixedVersion}");
    }

    private static long? ReadFixedVersion(JsonElement dependency, int relationType)
    {
        foreach (var property in new[] { "fileId", "versionId", "version_id" })
        {
            if (!dependency.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) continue;
            long parsed;
            var ok = false;
            if (value.ValueKind == JsonValueKind.Number)
            {
                ok = value.TryGetInt64(out parsed) && parsed > 0;
            }
            else if (value.ValueKind == JsonValueKind.String)
            {
                ok = TryParseId(value.GetString(), out parsed);
            }
            else
            {
                parsed = 0;
            }
            if (ok) return parsed;
            if (relationType == RequiredRelation) throw new InvalidDataException("CurseForge 必需依赖的版本编号无效");
            return null;
        }
        return null;
    }

    private static string NormalizeLoader(string? loader)
    {
        if (string.IsNullOrWhiteSpace(loader)) return string.Empty;
        var normalized = new string(loader.Trim().ToLowerInvariant().Where(ch => ch is not ('-' or '_' or ' ')).ToArray());
        return normalized;
    }

    private static List<string> ReadStrings(JsonElement element, string property)
    {
        var result = new List<string>();
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                result.Add(text);
        return result;
    }

    private static bool TryGetInt32(JsonElement element, string property, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var raw) &&
            raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out value);
    }

    private static bool TryGetInt64(JsonElement element, string property, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var raw) &&
            raw.ValueKind == JsonValueKind.Number && raw.TryGetInt64(out value);
    }
}
