using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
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
    private static string SocketPath => Path.Combine(Root, "control.sock");

    public string? LinkConfigPath => File.Exists(LinkFile) ? LinkFile : null;

    public Status GetStatus()
    {
        var (runtime, launcher) = Target();
        var marker = ReadMarker();
        var deployed = marker is not null && File.Exists(ConfigFile) && File.Exists(LinkFile) &&
            File.Exists(Path.Combine(AppDir, launcher));
        var running = deployed && IsAlive(marker);
        var message = !deployed
            ? "尚未部署宿主机 Worker；一键部署会把 Worker 作为 Daemon 账户的子进程启动（兼容模式，隔离性低于独立账户部署）。"
            : running
                ? "Worker 正在运行。宿主机任务仍需在 worker-config.json 中登记后重启 Worker。"
                : "Worker 已部署但当前未运行，可点击启动。";
        message += AccountNote();
        return new Status(deployed, running, OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux",
            runtime, true, marker?.Version, deployed ? Root : null, deployed ? LinkFile : null,
            deployed ? LogFile : null, message);
    }

    public (bool Ok, string Message, Status Status) Deploy()
    {
        lock (Gate)
        {
            try
            {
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
                WriteSecure(ConfigFile, BuildWorkerConfigJson(secret));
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

    /// <summary>插件加载时调用：已部署则确保 Worker 随 Daemon 一起启动。</summary>
    public void EnsureStarted()
    {
        try
        {
            lock (Gate)
            {
                var marker = ReadMarker();
                if (marker is null || !File.Exists(ConfigFile) || !File.Exists(LinkFile)) return;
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

    /// <summary>生成 Worker 配置 JSON；测试会再用 Worker 自己的序列化选项反序列化校验字段。</summary>
    internal static string BuildWorkerConfigJson(string secret) =>
        JsonSerializer.Serialize(BuildWorkerConfig(secret), Json);

    internal static string BuildLinkJson(string secret) =>
        JsonSerializer.Serialize(BuildLink(secret), Json);

    private static Dictionary<string, object?> BuildWorkerConfig(string secret)
    {
        var config = new Dictionary<string, object?>
        {
            ["secret"] = secret,
            ["executableDirectory"] = ExecutableDir,
            ["workDirectory"] = WorkDir,
            ["tasks"] = Array.Empty<object>(),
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
        foreach (var candidate in new[] { _process, marker is null ? null : FindProcess(marker.Pid) })
        {
            if (candidate is null) continue;
            try
            {
                if (!candidate.HasExited) candidate.Kill(entireProcessTree: true);
                candidate.WaitForExit(3000);
            }
            catch
            {
                // 进程可能已退出
            }
            finally
            {
                candidate.Dispose();
            }
        }
        _process = null;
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
            return process.ProcessName.StartsWith("Rolithax.Schema.Worker", StringComparison.OrdinalIgnoreCase);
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
