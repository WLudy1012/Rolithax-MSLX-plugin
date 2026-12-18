namespace Rolithax.Plugin.DaemonExtensions.Resources;

/// <summary>
/// 资源下载镜像候选与主机白名单的唯一来源，与 Android 客户端的 ResourceMirrors 对齐。
/// 只对已知 CDN 的规范路径生成镜像地址；无法识别的地址原样返回，交给主机白名单拒绝。
/// </summary>
internal static class ResourceMirrors
{
    public const string McimHost = "mod.mcimirror.top";
    public const string MslmcMirrorHost = "v2.mirrors.mslmc.cn";
    public const string ModrinthCdnHost = "cdn.modrinth.com";
    public const string ModrinthNetHost = "cdn.modrinth.net";
    public const string ForgeCdnHost = "edge.forgecdn.net";
    public const string MediaFilezHost = "mediafilez.forgecdn.net";
    public const string ModrinthApiHost = "api.modrinth.com";
    public const string ModrinthOfficialApiBase = "https://api.modrinth.com/v3/";
    public const string ModrinthMirrorApiBase = "https://mod.mcimirror.top/modrinth/v2/";
    public const string CurseForgeApiHost = "api.curseforge.com";
    public const string MslApiHost = "api.mslmc.cn";

    private static readonly HashSet<string> ModrinthCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ModrinthCdnHost, ModrinthNetHost,
    };

    private static readonly HashSet<string> CurseForgeCdnHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ForgeCdnHost, MediaFilezHost,
    };

    private static readonly HashSet<string> DownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        ModrinthCdnHost, ModrinthNetHost, ForgeCdnHost, MediaFilezHost, McimHost, MslmcMirrorHost,
    };

    private static readonly HashSet<string> CurseForgeApiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        McimHost, CurseForgeApiHost,
    };

    internal static IReadOnlySet<string> AllowedDownloadHosts => DownloadHosts;

    internal static IReadOnlySet<string> AllowedCurseForgeApiHosts => CurseForgeApiHosts;

    /// <summary>Modrinth CDN 文件 → [MCIM, MSLMC, 原 URL]；只处理规范 /data/ 路径，保留查询串。</summary>
    public static List<string> ModrinthDownloadCandidates(string original)
    {
        var raw = original;
        if (string.IsNullOrWhiteSpace(raw)) return [raw];
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0 || !ModrinthCdnHosts.Contains(uri.IdnHost))
            return [raw];
        var path = uri.AbsolutePath;
        const string prefix = "/data/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return [raw];
        var rest = path[prefix.Length..];
        if (rest.Length == 0) return [raw];
        var segments = rest.Split('/');
        foreach (var encoded in segments)
        {
            string decoded;
            try { decoded = Uri.UnescapeDataString(encoded); }
            catch { return [raw]; }
            if (!IsSafeUrlPathSegment(decoded)) return [raw];
        }
        var query = uri.Query;
        return new List<string>
        {
            $"https://{McimHost}/data/{rest}{query}",
            $"https://{MslmcMirrorHost}/resources/modrinth/{rest}{query}",
            raw,
        }.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>整合包 manifest 的 downloads 数组：逐个 URL 展开镜像候选，保持声明顺序并去重。</summary>
    public static List<string> ModrinthManifestDownloadCandidates(IEnumerable<string> downloads) =>
        downloads.Where(url => !string.IsNullOrWhiteSpace(url))
            .SelectMany(ModrinthDownloadCandidates)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// CurseForge 文件 → [MCIM, MSLMC, 原 URL]；downloadUrl 缺省时按 fileId + 文件名构造三条候选。
    /// 对已声明的非规范/非法地址只返回原地址，由调用方的主机白名单拒绝（不降级改写）。
    /// 按 fileId 构造时 b = fileId % 1000，余数不补零。
    /// </summary>
    public static List<string> CurseForgeDownloadCandidates(string? original, long fileId, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(original))
        {
            var raw = original.Trim();
            if (TryParseCurseForgeCdnFileUrl(raw, out var a, out var b, out var encodedName))
            {
                return new List<string>
                {
                    $"https://{McimHost}/files/{a}/{b}/{encodedName}",
                    $"https://{MslmcMirrorHost}/resources/curseforge/{a}/{b}/{encodedName}",
                    raw,
                }.Distinct(StringComparer.Ordinal).ToList();
            }
            return [raw];
        }
        if (fileId <= 0 || !IsSafeModFileName(fileName)) return [];
        var (directory, remainder) = CurseForgePath(fileId);
        var encoded = Uri.EscapeDataString(fileName);
        return new List<string>
        {
            $"https://{McimHost}/files/{directory}/{remainder}/{encoded}",
            $"https://{MslmcMirrorHost}/resources/curseforge/{directory}/{remainder}/{encoded}",
            $"https://{ForgeCdnHost}/files/{directory}/{remainder}/{encoded}",
        }.Distinct(StringComparer.Ordinal).ToList();
    }

    internal static (long Directory, long Remainder) CurseForgePath(long fileId) => (fileId / 1000, fileId % 1000);

    public static Uri ValidateDownloadUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
            throw new InvalidDataException("只允许安全的 HTTPS 下载地址");
        var host = uri.IdnHost.ToLowerInvariant();
        if (!DownloadHosts.Contains(host)) throw new InvalidDataException("资源下载域名不在允许列表");
        return uri;
    }

    internal static Uri ValidateModrinthApiUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
            throw new InvalidDataException("Modrinth API 地址无效");
        var host = uri.IdnHost.ToLowerInvariant();
        var allowed = (host == ModrinthApiHost && uri.AbsolutePath.StartsWith("/v3/", StringComparison.Ordinal)) ||
            (host == McimHost && uri.AbsolutePath.StartsWith("/modrinth/v2/", StringComparison.Ordinal));
        if (!allowed)
            throw new InvalidDataException("Modrinth API 域名无效");
        return uri;
    }

    /// <summary>
    /// Modrinth 安装校验元数据：官方 v3 优先，失败回退 MCIM 的 Modrinth v2 镜像（与客户端搜索/解析一致）。
    /// 相对路径必须是受控的 'version/{id}' 或 'project/{id}'，不允许绝对地址或路径穿越。
    /// </summary>
    public static List<string> ModrinthApiCandidates(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.StartsWith('/') ||
            relativePath.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Modrinth API 相对路径无效", nameof(relativePath));
        var trimmed = relativePath.Trim();
        if (trimmed.Any(ch => char.IsControl(ch) || ch is '?' or '#'))
            throw new ArgumentException("Modrinth API 相对路径无效", nameof(relativePath));
        var segments = trimmed.Split('/');
        if (segments.Length < 2 || segments.Any(segment => segment.Length == 0 || segment is "." or ".."))
            throw new ArgumentException("Modrinth API 相对路径无效", nameof(relativePath));
        return new List<string>
        {
            ModrinthOfficialApiBase + trimmed,
            ModrinthMirrorApiBase + trimmed,
        };
    }

    internal static Uri ValidateCurseForgeApiUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
            throw new InvalidDataException("CurseForge API 地址无效");
        if (!CurseForgeApiHosts.Contains(uri.IdnHost))
            throw new InvalidDataException("CurseForge API 域名无效");
        return uri;
    }

    internal static Uri ValidateMslApiUrl(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
            throw new InvalidDataException("MSLAPI 地址无效");
        if (!string.Equals(uri.IdnHost, MslApiHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("MSLAPI 域名无效");
        return uri;
    }

    public static bool IsSafeResourceFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return false;
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1])) return false;
        foreach (var ch in name)
        {
            if (char.IsControl(ch)) return false;
            if (ch is '/' or '\\' or ':' or '?' or '#' or '"' or '<' or '>' or '|' or '*') return false;
        }
        return true;
    }

    public static bool IsSafeModFileName(string? name) =>
        IsSafeResourceFileName(name) && name!.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseCurseForgeCdnFileUrl(string raw, out string a, out string b, out string encodedName)
    {
        a = b = encodedName = string.Empty;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0 || !CurseForgeCdnHosts.Contains(uri.IdnHost))
            return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        var segments = uri.AbsolutePath.Split('/');
        if (segments.Length != 5 || segments[0].Length != 0 || segments[1] != "files") return false;
        if (!IsDigits(segments[2]) || !IsDigits(segments[3]) || segments[4].Length == 0) return false;
        string decoded;
        try { decoded = Uri.UnescapeDataString(segments[4]); }
        catch { return false; }
        if (!IsSafeResourceFileName(decoded)) return false;
        a = segments[2];
        b = segments[3];
        encodedName = segments[4];
        return true;
    }

    private static bool IsDigits(string value) => value.Length > 0 && value.All(ch => ch is >= '0' and <= '9');

    private static bool IsSafeUrlPathSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or "..") return false;
        foreach (var ch in segment)
            if (ch is '/' or '\\' || char.IsControl(ch)) return false;
        return true;
    }
}
