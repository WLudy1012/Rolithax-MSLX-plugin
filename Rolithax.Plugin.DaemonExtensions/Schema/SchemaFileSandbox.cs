using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>
/// 文件动作的目录沙箱：把 manifest 声明的 root 映射到实例目录布局，再对相对路径做严格校验
/// （拒绝绝对路径、<c>..</c>、反斜杠、控制字符、Windows 保留名/尾点尾空格），解析后必须在 root 内，
/// 且路径上任何已存在组件都不能是符号链接/重解析点。读写尽量使用无跟随句柄/原子替换，降低 TOCTOU 风险。
/// </summary>
internal static class SchemaFileSandbox
{
    public const int FileLimit = 256 * 1024;
    public const int MaxListEntries = 512;
    public const int MaxDeleteEntries = 10_000;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly HashSet<string> AllowedRoots = new(StringComparer.Ordinal)
    {
        "instance", "minecraft", "mods", "plugins", "mcdr-config", "mcdr-plugins",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsAllowedRoot(string? root) => root is not null && AllowedRoots.Contains(root);

    /// <summary>把声明 root 解析为实例内的绝对目录（仍会逐个组件检查符号链接）。</summary>
    public static string ResolveRoot(InstanceLayout layout, string instanceBase, string root)
    {
        if (!IsAllowedRoot(root)) throw new SchemaWebException(400, "未知的文件根目录。");
        var baseFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceBase));
        string relative = root switch
        {
            "instance" => "",
            "minecraft" => layout.GameDirectory,
            "mods" => layout.ModsDirectory,
            "plugins" => layout.MinecraftPluginsDirectory,
            "mcdr-config" when layout.Kind == "mcdr" => "config",
            "mcdr-plugins" when layout.Kind == "mcdr" => layout.PluginDirectories.FirstOrDefault()
                ?? throw new SchemaWebException(409, "MCDR 未返回可用的插件目录。"),
            _ => throw new SchemaWebException(409, "当前实例未识别到 MCDR 目录。"),
        };
        if (!Directory.Exists(baseFull)) throw new SchemaWebException(404, "实例目录不存在。");
        if (IsReparsePoint(baseFull)) throw new SchemaWebException(400, "实例目录不能是符号链接。");
        if (relative.Length == 0) return baseFull;
        var parts = ValidateRelative(relative, "实例目录布局");
        var current = baseFull;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current)) throw new SchemaWebException(409, "目标根目录不存在于当前实例布局中。");
            if (IsReparsePoint(current)) throw new SchemaWebException(400, "目录路径包含符号链接，已拒绝。");
        }
        var full = Path.GetFullPath(current);
        if (!IsWithin(baseFull, full)) throw new SchemaWebException(400, "目录超出了当前实例范围。");
        return full;
    }

    public static object Execute(string root, string operation, string? path, string? name, string? content,
        string? contentBase64, string? targetPath)
    {
        return operation switch
        {
            "list" => List(root, path),
            "read" => Read(root, path),
            "download" => Download(root, path),
            "write" => Write(root, path, name, DecodeContent(content, contentBase64)),
            "upload" => Write(root, path, name, DecodeContent(content, contentBase64)),
            "rename" => Rename(root, path, targetPath, name),
            "delete" => Delete(root, path),
            "mkdir" => MakeDirectory(root, path, name),
            _ => throw new SchemaWebException(400, "未知的文件操作。"),
        };
    }

    private static SchemaWebFileListResult List(string root, string? path)
    {
        var full = Resolve(root, ValidateRelative(path, allowEmpty: true), allowRoot: true);
        if (!Directory.Exists(full)) throw new SchemaWebException(404, "目录不存在。");
        if (IsReparsePoint(full)) throw new SchemaWebException(400, "目录是符号链接，已拒绝访问。");
        DirectoryInfo[] directories;
        FileInfo[] files;
        try
        {
            var info = new DirectoryInfo(full);
            directories = info.EnumerateDirectories().Where(item => !IsReparsePoint(item.FullName)).ToArray();
            files = info.EnumerateFiles().Where(item => !IsReparsePoint(item.FullName)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new SchemaWebException(403, "无法读取该目录。");
        }
        var entries = directories.Select(item => new SchemaWebFileEntry(item.Name, true))
            .Concat(files.Select(item => new SchemaWebFileEntry(item.Name, false)))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.Ordinal)
            .Take(MaxListEntries).ToArray();
        return new SchemaWebFileListResult(entries);
    }

    private static SchemaWebReadResult Read(string root, string? path)
    {
        var parts = ValidateRelative(path, allowEmpty: false);
        var full = Resolve(root, parts, allowRoot: false);
        if (!File.Exists(full)) throw new SchemaWebException(404, "文件不存在。");
        if (IsReparsePoint(full)) throw new SchemaWebException(400, "文件是符号链接，已拒绝访问。");
        using var stream = OpenReadVerified(full);
        if (stream.Length > FileLimit) throw new SchemaWebException(413, "文件超过 256 KiB，无法在面板中读取；请直接下载。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        try
        {
            return new SchemaWebReadResult(StrictUtf8.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            throw new SchemaWebException(409, "文件不是有效的 UTF-8 文本，请使用下载。");
        }
    }

    private static SchemaWebDownloadResult Download(string root, string? path)
    {
        var parts = ValidateRelative(path, allowEmpty: false);
        var full = Resolve(root, parts, allowRoot: false);
        if (!File.Exists(full)) throw new SchemaWebException(404, "文件不存在。");
        if (IsReparsePoint(full)) throw new SchemaWebException(400, "文件是符号链接，已拒绝访问。");
        using var stream = OpenReadVerified(full);
        if (stream.Length > FileLimit) throw new SchemaWebException(413, "文件超过 256 KiB，无法通过下载动作读取。");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return new SchemaWebDownloadResult(Convert.ToBase64String(bytes), parts[^1], bytes.LongLength);
    }

    private static SchemaWebEmptyResult Write(string root, string? path, string? name, byte[] bytes)
    {
        if (bytes.Length > FileLimit) throw new SchemaWebException(413, "文件内容超过 256 KiB 上限。");
        var parts = CombineTarget(path, name);
        var full = Resolve(root, parts, allowRoot: false);
        var directory = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(directory)) throw new SchemaWebException(409, "父目录不存在。");
        if (IsReparsePoint(directory)) throw new SchemaWebException(400, "父目录是符号链接，已拒绝写入。");
        if (Directory.Exists(full)) throw new SchemaWebException(409, "目标路径是一个目录。");
        if (Exists(full) && IsReparsePoint(full)) throw new SchemaWebException(400, "目标文件是符号链接，已拒绝写入。");
        var staging = Path.Combine(directory, ".rolithax-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            try
            {
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16_384))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                File.Move(staging, full, overwrite: true);
            }
            catch (UnauthorizedAccessException)
            {
                throw new SchemaWebException(403, "没有写入该目录的权限。");
            }
            catch (IOException error)
            {
                throw new SchemaWebException(409, "文件写入失败：" + error.Message);
            }
        }
        finally
        {
            try { if (File.Exists(staging)) File.Delete(staging); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new SchemaWebEmptyResult();
    }

    private static SchemaWebEmptyResult MakeDirectory(string root, string? path, string? name)
    {
        var parts = CombineTarget(path, name);
        var full = Resolve(root, parts, allowRoot: false);
        if (Exists(full)) throw new SchemaWebException(409, "目标已存在。");
        var parent = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(parent)) throw new SchemaWebException(409, "父目录不存在。");
        if (IsReparsePoint(parent)) throw new SchemaWebException(400, "父目录是符号链接，已拒绝。");
        try
        {
            Directory.CreateDirectory(full);
        }
        catch (UnauthorizedAccessException)
        {
            throw new SchemaWebException(403, "没有在该目录创建的权限。");
        }
        catch (IOException error)
        {
            throw new SchemaWebException(409, "创建目录失败：" + error.Message);
        }
        return new SchemaWebEmptyResult();
    }

    private static SchemaWebEmptyResult Rename(string root, string? path, string? targetPath, string? name)
    {
        var sourceParts = ValidateRelative(path, allowEmpty: false);
        string[] targetParts;
        if (!string.IsNullOrEmpty(targetPath))
        {
            targetParts = ValidateRelative(targetPath, allowEmpty: false);
        }
        else if (!string.IsNullOrEmpty(name))
        {
            var leaf = ValidateLeaf(name);
            targetParts = [.. sourceParts[..^1], leaf];
        }
        else
        {
            throw new SchemaWebException(400, "缺少 targetPath。");
        }
        var source = Resolve(root, sourceParts, allowRoot: false);
        var target = Resolve(root, targetParts, allowRoot: false);
        if (string.Equals(source, target, PathComparison)) throw new SchemaWebException(409, "源路径和目标路径相同。");
        if (!Exists(source)) throw new SchemaWebException(404, "源文件或目录不存在。");
        if (IsReparsePoint(source)) throw new SchemaWebException(400, "源路径是符号链接，已拒绝。");
        if (Exists(target)) throw new SchemaWebException(409, "目标路径已存在。");
        var parent = Path.GetDirectoryName(target)!;
        if (!Directory.Exists(parent)) throw new SchemaWebException(409, "目标父目录不存在。");
        if (IsReparsePoint(parent)) throw new SchemaWebException(400, "目标父目录是符号链接，已拒绝。");
        try
        {
            if (Directory.Exists(source)) Directory.Move(source, target);
            else File.Move(source, target);
        }
        catch (UnauthorizedAccessException)
        {
            throw new SchemaWebException(403, "没有重命名该条目的权限。");
        }
        catch (IOException error)
        {
            throw new SchemaWebException(409, "重命名失败：" + error.Message);
        }
        return new SchemaWebEmptyResult();
    }

    private static SchemaWebEmptyResult Delete(string root, string? path)
    {
        var parts = ValidateRelative(path, allowEmpty: false);
        var full = Resolve(root, parts, allowRoot: false);
        if (IsReparsePoint(full)) throw new SchemaWebException(400, "目标是符号链接，已拒绝删除。");
        try
        {
            if (Directory.Exists(full))
            {
                EnsureTreeHasNoLinks(full);
                Directory.Delete(full, recursive: true);
            }
            else if (File.Exists(full))
            {
                File.Delete(full);
            }
            else
            {
                throw new SchemaWebException(404, "目标不存在。");
            }
        }
        catch (SchemaWebException) { throw; }
        catch (UnauthorizedAccessException)
        {
            throw new SchemaWebException(403, "没有删除该条目的权限。");
        }
        catch (IOException error)
        {
            throw new SchemaWebException(409, "删除失败：" + error.Message);
        }
        return new SchemaWebEmptyResult();
    }

    private static void EnsureTreeHasNoLinks(string directory)
    {
        var stack = new Stack<string>();
        stack.Push(directory);
        var visited = 0;
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(current, "*", new EnumerationOptions
                {
                    AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false,
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new SchemaWebException(403, "无法检查待删除目录。");
            }
            foreach (var entry in entries)
            {
                if (++visited > MaxDeleteEntries) throw new SchemaWebException(409, "目录包含过多条目，无法在面板中删除。");
                if (IsReparsePoint(entry)) throw new SchemaWebException(400, "目录内包含符号链接，已拒绝递归删除。");
                if (Directory.Exists(entry)) stack.Push(entry);
            }
        }
    }

    private static byte[] DecodeContent(string? content, string? contentBase64)
    {
        if (contentBase64 is not null)
        {
            try { return Convert.FromBase64String(contentBase64); }
            catch (FormatException) { throw new SchemaWebException(400, "contentBase64 不是有效的 Base64 文本。"); }
        }
        if (content is not null) return Encoding.UTF8.GetBytes(content);
        throw new SchemaWebException(400, "缺少文件内容（content 或 contentBase64）。");
    }

    private static string[] CombineTarget(string? path, string? name)
    {
        if (!string.IsNullOrEmpty(name))
        {
            var leaf = ValidateLeaf(name);
            var directory = ValidateRelative(path, allowEmpty: true);
            return [.. directory, leaf];
        }
        return ValidateRelative(path, allowEmpty: false);
    }

    internal static string[] ValidateRelative(string? path, bool allowEmpty)
    {
        path ??= "";
        if (path.Length == 0)
        {
            if (allowEmpty) return [];
            throw new SchemaWebException(400, "缺少路径。");
        }
        return ValidateRelative(path, "路径");
    }

    private static string[] ValidateRelative(string path, string what)
    {
        if (path.Length > 512) throw new SchemaWebException(400, what + "过长。");
        if (path.Contains('\\')) throw new SchemaWebException(400, what + "必须使用 / 分隔，且不能包含反斜杠。");
        if (path.StartsWith('/') || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
            throw new SchemaWebException(400, what + "必须是不以 / 开头或结尾的相对路径。");
        var parts = path.Split('/');
        foreach (var part in parts) ValidateLeaf(part, what);
        return parts;
    }

    internal static string ValidateLeaf(string? name) => ValidateLeaf(name, "名称");

    private static string ValidateLeaf(string? name, string what)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 128) throw new SchemaWebException(400, what + "必须是 1–128 位的单一名称。");
        if (name is "." or "..") throw new SchemaWebException(400, what + "不能是 . 或 ..。");
        if (name != name.Trim() || name.EndsWith('.')) throw new SchemaWebException(400, what + "不能以空格或点结尾，也不能以空格开头。");
        if (name.Any(char.IsControl)) throw new SchemaWebException(400, what + "不能包含控制字符。");
        if (name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new SchemaWebException(400, what + "包含不允许的字符。");
        if (ReservedNames.Contains(name.Split('.')[0])) throw new SchemaWebException(400, what + "使用了 Windows 保留名称。");
        return name;
    }

    /// <summary>校验相对 root 的路径并按组件拒绝符号链接，返回完整路径（不要求目标存在）。</summary>
    internal static string Resolve(string rootFull, string[] parts, bool allowRoot)
    {
        if (parts.Length == 0 && !allowRoot) throw new SchemaWebException(400, "缺少路径。");
        if (IsReparsePoint(rootFull)) throw new SchemaWebException(400, "根目录是符号链接，已拒绝访问。");
        var current = rootFull;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (IsReparsePoint(current)) throw new SchemaWebException(400, "路径包含符号链接，已拒绝访问。");
        }
        var full = Path.GetFullPath(current);
        if (!IsWithin(rootFull, full)) throw new SchemaWebException(400, "路径超出了允许的目录。");
        return full;
    }

    internal static bool IsWithin(string rootFull, string full)
    {
        var comparison = PathComparison;
        var root = Path.TrimEndingDirectorySeparator(rootFull);
        if (string.Equals(full, root, comparison)) return true;
        return full.StartsWith(root + Path.DirectorySeparatorChar, comparison) ||
            full.StartsWith(root + Path.AltDirectorySeparatorChar, comparison);
    }

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        return false;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || IsReparsePoint(path);

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>打开后核对句柄实际路径与预期一致，避免在检查后被替换为符号链接。</summary>
    private static FileStream OpenReadVerified(string full)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        }
        catch (UnauthorizedAccessException)
        {
            throw new SchemaWebException(403, "没有读取该文件的权限。");
        }
        catch (FileNotFoundException)
        {
            throw new SchemaWebException(404, "文件不存在。");
        }
        catch (IOException error)
        {
            throw new SchemaWebException(409, "无法打开文件：" + error.Message);
        }
        try
        {
            var actual = ActualPath(stream.SafeFileHandle);
            if (actual.Length > 0 && !string.Equals(Path.GetFullPath(actual), Path.GetFullPath(full), PathComparison))
                throw new SchemaWebException(400, "文件路径在读取时发生变化，已拒绝。");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string ActualPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
        {
            try { return new FileInfo("/proc/self/fd/" + handle.DangerousGetHandle().ToInt64()).LinkTarget ?? ""; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
        }
        if (OperatingSystem.IsWindows())
        {
            var buffer = new StringBuilder(32768);
            var length = WindowsFinalPath(handle, buffer, buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity) return "";
            var path = buffer.ToString();
            return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
                : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        }
        return "";
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint WindowsFinalPath(SafeFileHandle handle, StringBuilder path, int length, uint flags);
}
