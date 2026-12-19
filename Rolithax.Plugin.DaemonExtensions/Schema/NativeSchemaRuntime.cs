using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>原生引擎返回 <c>{"ok":false,...}</c> 时抛出，Message 为原生校验信息。</summary>
internal sealed class NativeSchemaException : Exception
{
    public string? File { get; }
    public int Line { get; }

    public NativeSchemaException(string message, string? file = null, int line = 0) : base(message)
    {
        File = file;
        Line = line;
    }
}

/// <summary>原生运行时在当前平台不可用（未内嵌/未放置本机库/加载失败）。端点据此返回 501。</summary>
internal sealed class SchemaRuntimeUnavailableException : Exception
{
    public SchemaRuntimeUnavailableException(string message) : base(message) { }
}

internal sealed record NativeSchemaVersion(int MinSdk, int MaxSdk, string RuntimeVersion, int MaxLogBatch, string[] Features);

internal sealed record SchemaRuntimeCapabilities(
    bool SchemaRuntime, string? EngineVersion, string Platform, int MaxLogBatch,
    string[] Features, bool NativeAvailable, string? Message);

/// <summary>
/// 原生 C ABI（rolithax_schema_create/destroy/request/free）封装。
/// 每个 <see cref="NativeSchemaSession"/> 对应一个原生会话，内部串行；原生不可用时所有会话创建抛出
/// <see cref="SchemaRuntimeUnavailableException"/>，由上层映射为 501。
/// </summary>
internal sealed class NativeSchemaRuntime : IDisposable
{
    public const int RequestLimit = 512 * 1024;
    public const string EmbeddedWindowsResource = "Rolithax.Plugin.DaemonExtensions.SchemaAssets.win-x64.rolithax_schema.dll";
    internal const string ExpectedWindowsSha256 = "d7c5426095d633395f5e149999601220ff38828535bc77e8246fb7ff2da219e4";

    private readonly object _gate = new();
    private readonly string _root;
    private IntPtr _library;
    private CreateDelegate? _create;
    private DestroyDelegate? _destroy;
    private RequestDelegate? _request;
    private FreeDelegate? _free;
    private NativeSchemaVersion? _version;
    private string? _unavailable;
    private bool _disposed;

    public NativeSchemaRuntime(string storageRoot)
    {
        _root = Path.GetFullPath(storageRoot);
        Platform = PlatformName;
    }

    /// <summary>插件数据目录 + /schema 作为唯一存储根（运行时目录在其中）。</summary>
    public static string DefaultStorageRoot()
    {
        var data = global::MSLX.SDK.MSLX.Config.GetPluginConfig(RolithaxPlugin.PluginId).GetDataPath();
        return Path.Combine(Path.GetFullPath(data), "schema");
    }

    public string StorageRoot => _root;

    public string Platform { get; }

    public static string PlatformName
    {
        get
        {
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                Architecture.Arm64 => "arm64",
                Architecture.Arm => "arm",
                _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            };
            return OperatingSystem.IsWindows() ? "windows-" + arch
                : OperatingSystem.IsLinux() ? "linux-" + arch
                : OperatingSystem.IsMacOS() ? "osx-" + arch
                : "unknown-" + arch;
        }
    }

    public bool IsAvailable
    {
        get
        {
            EnsureLoaded();
            return _library != IntPtr.Zero;
        }
    }

    public string? UnavailableMessage
    {
        get
        {
            EnsureLoaded();
            return _unavailable;
        }
    }

    public NativeSchemaVersion? Version
    {
        get
        {
            EnsureLoaded();
            return _version;
        }
    }

    public SchemaRuntimeCapabilities Capabilities()
    {
        EnsureLoaded();
        var available = _library != IntPtr.Zero && _version is not null;
        return new SchemaRuntimeCapabilities(available, available ? _version!.RuntimeVersion : null, Platform,
            available ? _version!.MaxLogBatch : 128, available ? _version!.Features : [],
            available, available ? null : _unavailable ?? "原生 Schema 运行时不可用。");
    }

    /// <summary>调用 <c>version</c> 确认引擎确实可用；加载失败返回 null 并记录说明。</summary>
    public NativeSchemaSession CreateSession()
    {
        EnsureLoaded();
        if (_library == IntPtr.Zero || _create is null)
            throw new SchemaRuntimeUnavailableException(_unavailable ?? "原生 Schema 运行时不可用。");
        var handle = _create();
        if (handle == 0)
            throw new SchemaRuntimeUnavailableException("无法创建原生 Schema 会话。");
        return new NativeSchemaSession(this, handle);
    }

    internal JsonElement Request(ulong session, string json)
    {
        if (_request is null || _free is null || _library == IntPtr.Zero)
            throw new SchemaRuntimeUnavailableException(_unavailable ?? "原生 Schema 运行时不可用。");
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > RequestLimit)
            throw new NativeSchemaException($"Schema 请求超过原生 {RequestLimit / 1024} KiB 上限。");
        var buffer = Marshal.AllocHGlobal(bytes.Length + 1);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            Marshal.WriteByte(buffer, bytes.Length, 0);
            var pointer = _request(session, buffer);
            if (pointer == IntPtr.Zero)
                throw new NativeSchemaException("Schema 引擎没有返回结果。");
            try
            {
                var text = Marshal.PtrToStringUTF8(pointer) ?? "{}";
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new NativeSchemaException("Schema 引擎返回了无法识别的结果。");
                if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                {
                    var message = "Schema 引擎拒绝了请求。";
                    string? file = null;
                    var line = 0;
                    if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        if (error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } text2)
                            message = text2;
                        if (error.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String) file = f.GetString();
                        if (error.TryGetProperty("line", out var l) && l.TryGetInt32(out var lineNumber)) line = lineNumber;
                    }
                    throw new NativeSchemaException(message, file, line);
                }
                return root.TryGetProperty("data", out var data) ? data.Clone() : default;
            }
            finally
            {
                _free(pointer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void EnsureLoaded()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_library != IntPtr.Zero || _unavailable is not null || _disposed) return;
            try
            {
                var path = ResolveLibraryPath();
                _library = NativeLibrary.Load(path);
                _create = Bind<CreateDelegate>("rolithax_schema_create");
                _destroy = Bind<DestroyDelegate>("rolithax_schema_destroy");
                _request = Bind<RequestDelegate>("rolithax_schema_request");
                _free = Bind<FreeDelegate>("rolithax_schema_free");
                var probe = CreateSession();
                try
                {
                    var data = probe.Request(new { op = "version" });
                    _version = ParseVersion(data);
                }
                finally
                {
                    probe.Dispose();
                }
            }
            catch (Exception error) when (error is SchemaRuntimeUnavailableException or NativeSchemaException or
                DllNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException or
                InvalidOperationException or InvalidDataException or JsonException or PlatformNotSupportedException)
            {
                _version = null;
                _create = null;
                _destroy = null;
                _request = null;
                _free = null;
                if (_library != IntPtr.Zero)
                {
                    try { NativeLibrary.Free(_library); } catch { /* 忽略释放失败 */ }
                    _library = IntPtr.Zero;
                }
                _unavailable = error is SchemaRuntimeUnavailableException ? error.Message : "原生 Schema 运行时不可用：" + error.Message;
            }
        }
    }

    private T Bind<T>(string export) where T : Delegate
    {
        var address = NativeLibrary.GetExport(_library, export);
        if (address == IntPtr.Zero) throw new SchemaRuntimeUnavailableException("原生 Schema 运行时缺少导出：" + export);
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static NativeSchemaVersion ParseVersion(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("原生 Schema 版本信息无效。");
        var runtime = data.TryGetProperty("runtimeVersion", out var rv) && rv.ValueKind == JsonValueKind.String
            ? rv.GetString() ?? "" : "";
        if (runtime.Length == 0) throw new InvalidDataException("原生 Schema 版本信息无效。");
        var batch = data.TryGetProperty("maxLogBatch", out var b) && b.TryGetInt32(out var batchValue) ? batchValue : 128;
        var features = data.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
            : [];
        return new NativeSchemaVersion(
            data.TryGetProperty("minSdk", out var min) && min.TryGetInt32(out var minValue) ? minValue : 1,
            data.TryGetProperty("maxSdk", out var max) && max.TryGetInt32(out var maxValue) ? maxValue : 3,
            runtime, Math.Clamp(batch, 1, 128), features);
    }

    /// <summary>
    /// 解析本机原生库：Windows 优先校验内嵌的 win-x64 DLL 并提取到数据目录；其他平台只使用管理员放置的
    /// librolithax_schema.so/.dylib（数据目录或插件目录）。任何写入都先经 SHA-256 校验，且拒绝符号链接目标。
    /// </summary>
    private string ResolveLibraryPath()
    {
        var pluginDirectory = PluginDirectory();
        if (OperatingSystem.IsWindows())
        {
            var external = new[]
            {
                Path.Combine(_root, "runtime", "rolithax_schema.dll"),
                Path.Combine(_root, "rolithax_schema.dll"),
                Path.Combine(pluginDirectory, "rolithax_schema.dll"),
            };
            foreach (var candidate in external)
                if (IsUsableFile(candidate)) return candidate;
            return ExtractEmbeddedWindows();
        }

        var names = OperatingSystem.IsMacOS()
            ? new[] { "librolithax_schema.dylib", "librolithax_schema.so" }
            : new[] { "librolithax_schema.so" };
        foreach (var directory in new[] { Path.Combine(_root, "runtime"), _root, pluginDirectory })
        foreach (var name in names)
        {
            var candidate = Path.Combine(directory, name);
            if (IsUsableFile(candidate)) return candidate;
        }
        throw new SchemaRuntimeUnavailableException(
            $"未找到当前平台（{Platform}）的原生 Schema 运行时。请将 librolithax_schema.so 放到插件数据目录的 schema 目录（{_root}）或插件目录后重启/重试。");
    }

    private string ExtractEmbeddedWindows()
    {
        var directory = Path.Combine(_root, "runtime", "win-x64");
        EnsureSafeDirectory(directory);
        var target = Path.Combine(directory, "rolithax_schema.dll");
        using var resource = typeof(NativeSchemaRuntime).Assembly.GetManifestResourceStream(EmbeddedWindowsResource);
        if (resource is null)
            throw new SchemaRuntimeUnavailableException("插件未内嵌 win-x64 原生 Schema 运行时，且数据目录与插件目录未放置 rolithax_schema.dll。");
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        var embedded = memory.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(embedded));
        if (!digest.Equals(ExpectedWindowsSha256, StringComparison.Ordinal))
            throw new SchemaRuntimeUnavailableException("内嵌的原生 Schema 运行时摘要校验失败，已拒绝使用。");

        if (!File.Exists(target) || FileHash(target) != digest)
        {
            var staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(embedded, 0, embedded.Length);
                    output.Flush(true);
                }
                if (FileHash(staging) != digest)
                    throw new SchemaRuntimeUnavailableException("原生 Schema 运行时提取后摘要校验失败。");
                File.Move(staging, target, overwrite: true);
            }
            finally
            {
                TryDelete(staging);
            }
        }
        if (IsReparse(target) || FileHash(target) != digest)
            throw new SchemaRuntimeUnavailableException("原生 Schema 运行时文件校验失败，已拒绝加载。");
        return target;
    }

    private static void EnsureSafeDirectory(string directory)
    {
        // 拒绝数据目录链上的符号链接/联接，避免提取目标被重定向。
        var full = Path.GetFullPath(directory);
        for (var current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) && IsReparse(current))
                throw new SchemaRuntimeUnavailableException("原生运行时目录不能是符号链接。");
            if (Path.GetPathRoot(current)?.Equals(current, StringComparison.OrdinalIgnoreCase) == true) break;
        }
        Directory.CreateDirectory(full);
        if (IsReparse(full)) throw new SchemaRuntimeUnavailableException("原生运行时目录不能是符号链接。");
    }

    private static bool IsUsableFile(string path)
    {
        try
        {
            if (!File.Exists(path) || IsReparse(path)) return false;
            for (var current = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (Directory.Exists(current) && IsReparse(current)) return false;
                if (Path.GetPathRoot(current)?.Equals(current, StringComparison.OrdinalIgnoreCase) == true) break;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string FileHash(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65_536, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static string PluginDirectory()
    {
        var location = typeof(NativeSchemaRuntime).Assembly.Location;
        if (!string.IsNullOrEmpty(location))
        {
            var directory = Path.GetDirectoryName(location);
            if (!string.IsNullOrEmpty(directory)) return directory;
        }
        return AppContext.BaseDirectory;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void Destroy(ulong session)
    {
        try { _destroy?.Invoke(session); }
        catch { /* 会话销毁失败不影响宿主 */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _create = null;
            _destroy = null;
            _request = null;
            _free = null;
            if (_library != IntPtr.Zero)
            {
                try { NativeLibrary.Free(_library); } catch { /* 忽略 */ }
                _library = IntPtr.Zero;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong CreateDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void DestroyDelegate(ulong session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr RequestDelegate(ulong session, IntPtr request);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeDelegate(IntPtr pointer);
}

/// <summary>单个原生会话句柄：同一会话内请求串行（原生要求），销毁不会与在途请求并发。</summary>
internal sealed class NativeSchemaSession : IDisposable
{
    private const int TextLimit = 512 * 1024;
    private readonly NativeSchemaRuntime _runtime;
    private readonly object _gate = new();
    private ulong _handle;
    private bool _disposed;

    internal NativeSchemaSession(NativeSchemaRuntime runtime, ulong handle)
    {
        _runtime = runtime;
        _handle = handle;
    }

    public JsonElement Request(object payload)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0) throw new ObjectDisposedException(nameof(NativeSchemaSession));
            return _runtime.Request(_handle, JsonSerializer.Serialize(payload, SchemaWebJson.Options));
        }
    }

    public JsonElement RequestRaw(string json)
    {
        lock (_gate)
        {
            if (_disposed || _handle == 0) throw new ObjectDisposedException(nameof(NativeSchemaSession));
            return _runtime.Request(_handle, json);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            var handle = _handle;
            _handle = 0;
            if (handle != 0) _runtime.Destroy(handle);
        }
    }
}

/// <summary>Web 端 JSON 选项：camelCase、允许 null 字段出现在契约响应里，深度受控。</summary>
internal static class SchemaWebJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 64,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };
}
