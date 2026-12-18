using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using MSLX.SDK.Interfaces;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>
/// 宿主机 Worker 的一键部署（兼容模式）：从插件内嵌资源解压当前平台 Worker，
/// 生成密钥、本机通道配置并作为 Daemon 账户的子进程启动。
///
/// Worker 默认要求独立低权限账户。一键部署为了方便采用同账户兼容模式，隔离性弱于
/// 「独立账户 + systemd/计划任务」的手动部署，只应由可信主机管理员使用。
/// </summary>
public sealed class WorkerDeployment
{
    private const string ConfigId = "mslx-pair";
    private const string ResourcePrefix = "Rolithax.Plugin.DaemonExtensions.WorkerAssets.";
    private const int StartupWaitMilliseconds = 1500;
    private static readonly object Gate = new();
    private static readonly object LogLock = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static Process? _process;

    private sealed record Marker(string Version, string Runtime, int Pid, long StartedAt, bool SameAccount);

    public sealed record Status(
        bool Deployed,
        bool Running,
        string Platform,
        string Runtime,
        bool SameAccount,
        string? Version,
        string? Root,
        string? LinkPath,
        string? LogPath,
        string Message);

    private static string AccountNote()
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem) return " Daemon 以 SYSTEM 运行，Worker 也会继承该账户。";
        try
        {
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return " Daemon 以管理员权限运行，Worker 也会继承管理员权限。";
        }
        catch
        {
            // 无法判断角色时忽略
        }
        return string.Empty;
    }

    private static IPluginConfigBridge Config => global::MSLX.SDK.MSLX.Config.GetPluginConfig(ConfigId);

    /// <summary>测试用：覆盖部署根目录，避免写共享临时目录。</summary>
    internal static string? RootOverride { get; set; }

    private static string Root => RootOverride ?? DefaultRoot();

    /// <summary>
    /// 默认放在插件数据目录。若该路径本身或祖先含重解析点（例如 OneDrive/符号链接目录），
    /// Worker 会拒绝这种本地目录，此时回退到用户本地应用数据目录，避免一键部署必然失败。
    /// </summary>
    private static string DefaultRoot()
    {
        var preferred = Path.Combine(Config.GetDataPath(), "worker");
        if (!OperatingSystem.IsWindows() || !HasReparseAncestor(preferred)) return preferred;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "RolithaxLauncher", "worker");
    }

    private static bool HasReparseAncestor(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;
            if (Path.GetPathRoot(current)?.Equals(current, StringComparison.OrdinalIgnoreCase) == true) break;
        }
        return false;
    }
    private static string AppDir => Path.Combine(Root, "app");
    private static string ExecutableDir => Path.Combine(Root, "executables");
    private static string WorkDir => Path.Combine(Root, "work");
    private static string ConfigFile => Path.Combine(Root, "worker-config.json");
    private static string LinkFile => Path.Combine(Root, "worker-link.json");
    private static string MarkerFile => Path.Combine(Root, "worker.json");
    private static string LogFile => Path.Combine(Root, "worker.log");

    /// <summary>
    /// AF_UNIX sun_path 在 macOS 上限 104 字节、Linux 108 字节；默认数据目录在 macOS 上很容易超过上限。
    /// socket 单独放到系统临时目录下按 uid + 部署目录哈希命名的 0700 目录，其余数据仍留在插件数据目录。
    /// </summary>
    private static string SocketPath => OperatingSystem.IsWindows() ? string.Empty : ShortSocketPath();

    private static string ShortSocketPath()
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root)))[..8].ToLowerInvariant();
        // 优先使用用户主目录下的私有目录，避免 /tmp 可预测目录被低权用户抢占或符号链接攻击。
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var candidate = Path.Combine(home, ".rolithax-" + hash, "control.sock");
            if (Encoding.UTF8.GetByteCount(candidate) <= 100 && !HasReparseAncestor(Path.GetDirectoryName(candidate)!))
                return candidate;
        }
        // 主目录不可用或路径仍过长时才回退短临时目录；macOS /tmp 指向 /private/tmp，必须用真实路径。
        var baseDirectory = OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
        return Path.Combine(baseDirectory, $"rolithax-{EffectiveUid()}-{hash}", "control.sock");
    }

    private static void EnsureSocketDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.GetDirectoryName(SocketPath)!;
        var existed = Directory.Exists(directory);
        if (!existed)
        {
            var parent = Path.GetDirectoryName(directory);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var attributes = File.GetAttributes(directory);
        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
            throw new InvalidDataException("Worker socket 目录不能是符号链接或文件");
        var mode = File.GetUnixFileMode(directory);
        if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                     UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new InvalidDataException($"Worker socket 目录权限不安全（需要 0700）：{directory}");
    }

    public string? LinkConfigPath => File.Exists(LinkFile) ? LinkFile : null;

    public Status GetStatus()
    {
        string runtime;
        try
        {
            runtime = Target().Runtime;
        }
        catch (Exception error)
        {
            var platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
            return new Status(false, false, platform, "unsupported", false, null, null, null, null,
                $"当前平台不支持一键部署：{error.Message}");
        }
        var marker = ReadMarker();
        var deployed = marker is not null && File.Exists(ConfigFile) && File.Exists(LinkFile) &&
            File.Exists(Path.Combine(AppDir, LauncherFor(runtime)));
        var running = deployed && IsAlive(marker);
        var currentVersion = RolithaxPlugin.AssemblyVersion;
        var stale = deployed && marker?.Version != currentVersion;
        var message = !deployed
            ? "尚未部署宿主机 Worker；一键部署会把 Worker 作为 Daemon 账户的子进程启动（兼容模式，隔离性低于独立账户部署）。"
            : running
                ? "Worker 正在运行。宿主机任务仍需在 worker-config.json 中登记后重启 Worker。"
                : "Worker 已部署但当前未运行，可点击启动。";
        if (stale)
            message += $" Worker 版本 {marker?.Version ?? "未知"} 与当前插件 {currentVersion} 不一致，请重新部署 / 更新。";
        message += AccountNote();
        return new Status(deployed, running, OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
            runtime, true, marker?.Version,
            Directory.Exists(Root) ? Root : null,
            File.Exists(LinkFile) ? LinkFile : null,
            File.Exists(LogFile) ? LogFile : null,
            message);
    }

    public (bool Ok, string Message, Status Status) Deploy()
    {
        lock (Gate)
        {
            try
            {
                JsonElement? existingTasks;
                try
                {
                    existingTasks = ReadExistingTasks();
                }
                catch (Exception error)
                {
                    return (false, $"无法读取现有 Worker 配置，已保留原文件未覆盖：{error.Message}", GetStatus());
                }
                StopLocked();
                var (runtime, launcher) = Target();
                var assembly = typeof(WorkerDeployment).Assembly;
                var resource = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name == ResourcePrefix + $"Rolithax.Schema.Worker-{runtime}.zip");
                if (resource is null)
                    return (false, "此插件包未内置当前平台的 Worker；请使用含 Worker 资源的发布包", GetStatus());

                Directory.CreateDirectory(Root);
                ClearDirectory(AppDir);
                Directory.CreateDirectory(AppDir);
                Directory.CreateDirectory(ExecutableDir);
                Directory.CreateDirectory(WorkDir);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Extract(resource, AppDir, launcher);

                var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                // 重新部署/更新时保留主机管理员登记的任务清单，不能把 tasks 重置为空。
                WriteSecure(ConfigFile, BuildWorkerConfigJson(secret, existingTasks));
                WriteSecure(LinkFile, BuildLinkJson(secret));
                Config.WriteConfigKey("workerLink", LinkFile);

                StartLocked(launcher);
                var marker = new Marker(RolithaxPlugin.AssemblyVersion, runtime, _process!.Id,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), true);
                WriteSecure(MarkerFile, JsonSerializer.Serialize(marker, Json));
                return (true, $"Worker {RolithaxPlugin.AssemblyVersion} 已启动（兼容模式）", GetStatus());
            }
            catch (Exception error)
            {
                var tail = ReadLogTail();
                return (false, $"部署失败：{error.Message}" + (string.IsNullOrEmpty(tail) ? "" : $"（{tail}）"), GetStatus());
            }
        }
    }

    public (bool Ok, string Message) Start()
    {
        lock (Gate)
        {
            var marker = ReadMarker();
            if (marker is null || !File.Exists(ConfigFile) || !File.Exists(LinkFile))
                return (false, "尚未部署宿主机 Worker");
            if (marker.Version != RolithaxPlugin.AssemblyVersion)
                return (false, $"Worker 版本 {marker.Version} 与当前插件 {RolithaxPlugin.AssemblyVersion} 不一致，请点击重新部署 / 更新");
            if (IsAlive(marker)) return (true, "Worker 已在运行");
            try
            {
                var (_, launcher) = Target();
                StartLocked(launcher);
                WriteSecure(MarkerFile, JsonSerializer.Serialize(marker with
                {
                    Pid = _process!.Id,
                    StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                }, Json));
                return (true, "Worker 已启动");
            }
            catch (Exception error)
            {
                return (false, "启动失败：" + error.Message);
            }
        }
    }

    public (bool Ok, string Message) Stop()
    {
        lock (Gate)
        {
            try
            {
                StopLocked();
                return (true, "Worker 已停止");
            }
            catch (Exception error)
            {
                return (false, "停止失败：" + error.Message);
            }
        }
    }

    /// <summary>
    /// 插件加载时调用：已部署则确保 Worker 随 Daemon 一起启动。
    /// 若记录的 Worker 版本与当前插件不同（插件已升级），先按同一部署逻辑更新 Worker，
    /// 保留管理员已有任务配置；更新失败时保留日志与状态由面板展示。
    /// </summary>
    public void EnsureStarted()
    {
        try
        {
            lock (Gate)
            {
                var marker = ReadMarker();
                if (marker is null || !File.Exists(ConfigFile) || !File.Exists(LinkFile)) return;
                if (marker.Version != RolithaxPlugin.AssemblyVersion)
                {
                    var (ok, message, _) = Deploy();
                    if (ok)
                        global::MSLX.SDK.MSLX.Logger.Info($"[Worker] 已随插件版本更新自动部署：{message}");
                    else
                        global::MSLX.SDK.MSLX.Logger.Warn($"[Worker] 插件版本更新后自动部署失败：{message}");
                    return;
                }
                if (IsAlive(marker)) return;
                var (_, launcher) = Target();
                StartLocked(launcher);
                WriteSecure(MarkerFile, JsonSerializer.Serialize(marker with
                {
                    Pid = _process!.Id,
                    StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                }, Json));
            }
        }
        catch (Exception ex)
        {
            global::MSLX.SDK.MSLX.Logger.Warn($"[Worker] 自动启动失败：{ex.Message}");
        }
    }

    private static (string Runtime, string Launcher) Target()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        if (OperatingSystem.IsWindows())
        {
            if (arch != Architecture.X64) throw new PlatformNotSupportedException("一键部署目前只支持 Windows x64");
            return ("win-x64", LauncherFor("win-x64"));
        }
        if (OperatingSystem.IsLinux())
        {
            if (arch != Architecture.X64) throw new PlatformNotSupportedException("一键部署目前只支持 Linux x64");
            return ("linux-x64", LauncherFor("linux-x64"));
        }
        if (OperatingSystem.IsMacOS())
            return (arch == Architecture.Arm64 ? "osx-arm64" : "osx-x64", LauncherFor(arch == Architecture.Arm64 ? "osx-arm64" : "osx-x64"));
        throw new PlatformNotSupportedException("一键部署不支持当前平台");
    }

    private static string LauncherFor(string runtime) =>
        runtime == "win-x64" ? "Rolithax.Schema.Worker.exe" : "Rolithax.Schema.Worker";

    /// <summary>测试用：把指定平台的内嵌 Worker 归档解压到目录。</summary>
    internal static void ExtractForTest(string runtime, string destination)
    {
        var resource = typeof(WorkerDeployment).Assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name == ResourcePrefix + $"Rolithax.Schema.Worker-{runtime}.zip")
            ?? throw new InvalidOperationException("此插件包未内置当前平台的 Worker");
        Directory.CreateDirectory(destination);
        Extract(resource, destination, LauncherFor(runtime));
    }

    /// <summary>读取现有 worker-config.json 中的 tasks 原始数组，供重新部署时保留。</summary>
    internal static JsonElement? ReadExistingTasks()
    {
        if (!File.Exists(ConfigFile)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(ConfigFile));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("配置根节点必须是对象");
        if (!document.RootElement.TryGetProperty("tasks", out var tasks)) return null;
        if (tasks.ValueKind != JsonValueKind.Array) throw new InvalidDataException("tasks 必须是数组");
        return tasks.Clone();
    }

    /// <summary>生成 Worker 配置 JSON；测试会再用 Worker 自己的序列化选项反序列化校验字段。</summary>
    internal static string BuildWorkerConfigJson(string secret, JsonElement? tasks = null) =>
        JsonSerializer.Serialize(BuildWorkerConfig(secret, tasks), Json);

    internal static string BuildLinkJson(string secret) =>
        JsonSerializer.Serialize(BuildLink(secret), Json);

    private static Dictionary<string, object?> BuildWorkerConfig(string secret, JsonElement? tasks = null)
    {
        var config = new Dictionary<string, object?>
        {
            ["secret"] = secret,
            ["executableDirectory"] = ExecutableDir,
            ["workDirectory"] = WorkDir,
            ["tasks"] = tasks is { } preserved ? preserved : Array.Empty<object>(),
            ["allowSameAccount"] = true,
        };
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            config["daemonSid"] = identity.User?.Value;
        }
        else
        {
            config["socketPath"] = SocketPath;
            config["daemonUid"] = EffectiveUid();
        }
        return config;
    }

    private static Dictionary<string, object?> BuildLink(string secret)
    {
        var link = new Dictionary<string, object?> { ["secret"] = secret };
        if (!OperatingSystem.IsWindows()) link["socketPath"] = SocketPath;
        return link;
    }

    private static void Extract(string resource, string destination, string launcher)
    {
        using var stream = typeof(WorkerDeployment).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException("此插件包未内置当前平台的 Worker");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            launcher, "Rolithax.Schema.Worker.dll", "Rolithax.Schema.Worker.deps.json",
            "Rolithax.Schema.Worker.runtimeconfig.json", "README.md",
        };
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            if (!allowed.Contains(entry.Name))
                throw new InvalidDataException($"Worker 包包含未知文件：{entry.Name}");
            var target = Path.Combine(destination, entry.Name);
            if (!Path.GetFullPath(target).StartsWith(Path.GetFullPath(destination) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Worker 包路径无效");
            entry.ExtractToFile(target, overwrite: true);
            if (entry.Name == launcher && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(target,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
    }

    private static void StartLocked(string launcher)
    {
        var path = Path.Combine(AppDir, launcher);
        if (!File.Exists(path)) throw new InvalidOperationException("Worker 可执行文件不存在");
        EnsureSocketDirectory();
        var start = new ProcessStartInfo
        {
            FileName = path,
            Arguments = $"--config \"{ConfigFile}\"",
            WorkingDirectory = AppDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, args) => AppendLog(args.Data);
        process.ErrorDataReceived += (_, args) => AppendLog(args.Data);
        File.WriteAllText(LogFile, $"=== {DateTimeOffset.Now:O} 启动 Worker ==={Environment.NewLine}");
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        Thread.Sleep(StartupWaitMilliseconds);
        if (process.HasExited)
        {
            var tail = ReadLogTail();
            throw new InvalidOperationException("Worker 启动后立即退出。" + (string.IsNullOrEmpty(tail) ? "" : " " + tail));
        }
    }

    private static void StopLocked()
    {
        var marker = ReadMarker();
        var candidates = new List<Process>();
        if (_process is not null) candidates.Add(_process);
        if (marker is not null)
        {
            var process = FindProcess(marker.Pid);
            if (process is not null)
            {
                if (MatchesWorkerProcess(process)) candidates.Add(process);
                else process.Dispose();
            }
        }
        try
        {
            foreach (var candidate in candidates.DistinctBy(process => process.Id))
            {
                try
                {
                    if (!candidate.HasExited)
                    {
                        candidate.Kill(entireProcessTree: true);
                        if (!candidate.WaitForExit(3000))
                            throw new InvalidOperationException("Worker 进程未能在超时内退出");
                    }
                }
                finally
                {
                    candidate.Dispose();
                }
            }
        }
        finally
        {
            _process = null;
        }
        // Unix 下 Kill 不会执行 Worker 的 finally，socket 文件会残留；只在确认没有存活的匹配 Worker 后清理，避免误删仍在监听的 socket。
        if (!OperatingSystem.IsWindows() && !IsAlive(marker)) TryDeleteSocket();
    }

    /// <summary>只把本部署目录启动的 Worker 当作自己的进程，避免 PID 复用或伪造 marker 时误杀其他进程。</summary>
    private static bool MatchesWorkerProcess(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            var (runtime, _) = Target();
            var expected = Path.GetFullPath(Path.Combine(AppDir, LauncherFor(runtime)));
            var actual = process.MainModule?.FileName;
            if (string.IsNullOrEmpty(actual)) return false;
            return Path.GetFullPath(actual).Equals(expected,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteSocket()
    {
        try
        {
            // Unix domain socket 在进程被强杀后会残留为文件；File.Delete 对不存在的路径是幂等的。
            File.Delete(SocketPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            global::MSLX.SDK.MSLX.Logger.Warn($"[Worker] 清理旧 socket 失败：{error.Message}");
        }
    }

    private static Process? FindProcess(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAlive(Marker? marker)
    {
        if (marker is null) return false;
        var process = FindProcess(marker.Pid);
        if (process is null) return false;
        try
        {
            return MatchesWorkerProcess(process);
        }
        finally
        {
            process.Dispose();
        }
    }

    private static Marker? ReadMarker()
    {
        try
        {
            return File.Exists(MarkerFile) ? JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerFile), Json) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ClearDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
    }

    private static void WriteSecure(string path, string content)
    {
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void AppendLog(string? line)
    {
        if (line is null) return;
        try
        {
            lock (LogLock)
            {
                File.AppendAllText(LogFile, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志失败不影响 Worker 运行
        }
    }

    private static string ReadLogTail()
    {
        try
        {
            if (!File.Exists(LogFile)) return string.Empty;
            var lines = File.ReadAllLines(LogFile);
            return string.Join(" ", lines.TakeLast(3)).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint getuid();

    private static uint EffectiveUid() => getuid();
}
