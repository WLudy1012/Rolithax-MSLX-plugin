using System.Globalization;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MSLX.SDK.Events;
using MSLX.SDK.Interfaces;
using MSLX.SDK.IServices;
using MSLX.SDK.Models;
using Rolithax.Schema.HostTasks;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>
/// Schema Web 后端运行时：插件库/源操作、按 userId+instanceId 隔离的原生会话、日志回放与实时喂入、
/// 两步命令确认、文件/宿主机动作与媒体解析。事件线程只入队，后台单消费者分发；所有原生会话内请求串行。
/// </summary>
internal sealed class SchemaWebRuntime : IDisposable
{
    private const int MaxLogLineBytes = 8192;
    private const int HistoryMaxLines = 256;
    private const int HistoryMaxBytes = 256 * 1024;
    private const int LogBatchSize = 128;
    private const int LogQueueCapacity = 4096;
    private const short MaxLogBatch = 128;

    private readonly object _sessionsGate = new();
    private readonly Dictionary<string, WebSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, byte> _gapPending = new();
    // 日志事件不能阻塞宿主线程，也不能无限占内存：队列满时拒绝新行并记录待标记 gap；日志消费者/面板请求
    // 会显式调用原生 gap 将受影响会话置为 stale，避免静默缺行。
    private readonly Channel<LogItem> _logQueue = Channel.CreateBounded<LogItem>(
        new BoundedChannelOptions(LogQueueCapacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _stop = new();
    private readonly NativeSchemaRuntime _native;
    private readonly SchemaLibrary _library;
    private readonly SchemaRepositoryClient _repository;
    private readonly IInstanceConsoleService? _console;
    private readonly IInstanceLifecycleService? _lifecycle;
    private readonly IMSLXEvents? _events;
    private readonly FeatureSettings? _features;
    private Task? _logWorker;
    private int _started;
    private int _disposed;

    private enum SessionMode { Builtin, Plugin }

    private readonly record struct LogItem(int InstanceId, string Line);

    private sealed class WebSession
    {
        public WebSession(string userId, int instanceId)
        {
            UserId = userId;
            InstanceId = instanceId;
            Key = userId + "\u001f" + instanceId.ToString(CultureInfo.InvariantCulture);
        }

        public string UserId { get; }
        public int InstanceId { get; }
        public string Key { get; }
        public object Gate { get; } = new();
        public NativeSchemaSession? Native { get; set; }
        public SessionMode Mode { get; set; } = SessionMode.Builtin;
        public string? EvaluatedKey { get; set; }
        public SchemaInstallation? Installation { get; set; }
        public SchemaBinding? Binding { get; set; }
        public SchemaPackage? Package { get; set; }
        public SchemaWebPreflightCheckView[] Checks { get; set; } = [];
        public string? Compatibility { get; set; }
        public HistoryTracker History { get; set; } = new();
        public volatile bool Disposed;

        public void DisposeNative()
        {
            lock (Gate)
            {
                Disposed = true;
                var native = Native;
                Native = null;
                native?.Dispose();
            }
        }
    }

    /// <summary>镜像原生会话日志历史（256 行 / 256 KiB）以检测溢出并调用 gap。</summary>
    private sealed class HistoryTracker
    {
        private readonly Queue<int> _sizes = new();
        private long _bytes;

        public bool WouldOverflow(int trimmedBytes) =>
            _sizes.Count + 1 > HistoryMaxLines || _bytes + trimmedBytes > HistoryMaxBytes;

        public void Accept(string line)
        {
            var size = Classify(line, out var kind);
            if (kind != TextKind.History) return;
            _sizes.Enqueue(size);
            _bytes += size;
            while (_sizes.Count > HistoryMaxLines || _bytes > HistoryMaxBytes)
                _bytes -= _sizes.Dequeue();
        }

        public void Clear()
        {
            _sizes.Clear();
            _bytes = 0;
        }
    }

    private enum TextKind { History, Ignored, Oversize }

    /// <summary>与原生 log() 对齐：原文字节数 &gt;8192 触发 gap 且不入历史；空白/内嵌换行被忽略；其余计入历史。</summary>
    private static int Classify(string line, out TextKind kind)
    {
        if (Encoding.UTF8.GetByteCount(line) > MaxLogLineBytes)
        {
            kind = TextKind.Oversize;
            return 0;
        }
        var trimmed = line.TrimEnd('\r', '\n');
        if (trimmed.Length == 0 || trimmed.All(character => character is ' ' or '\t') ||
            trimmed.IndexOfAny(['\r', '\n']) >= 0)
        {
            kind = TextKind.Ignored;
            return 0;
        }
        kind = TextKind.History;
        return Encoding.UTF8.GetByteCount(trimmed);
    }

    public SchemaWebRuntime(string storageRoot, IInstanceConsoleService? console,
        IInstanceLifecycleService? lifecycle, IMSLXEvents? events, FeatureSettings? features)
    {
        StorageRoot = Path.GetFullPath(storageRoot);
        _console = console;
        _lifecycle = lifecycle;
        _events = events;
        _features = features;
        _native = new NativeSchemaRuntime(StorageRoot);
        _library = new SchemaLibrary(StorageRoot);
        _library.AttachRuntime(_native);
        _repository = new SchemaRepositoryClient(StorageRoot);
    }

    public string StorageRoot { get; }

    internal NativeSchemaRuntime Native => _native;

    internal SchemaLibrary Library => _library;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        if (_events is not null) _events.OnServerLogReceived += HandleServerLogReceived;
        _logWorker = Task.Run(() => RunLogWorkerAsync(_stop.Token));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_events is not null)
        {
            try { _events.OnServerLogReceived -= HandleServerLogReceived; }
            catch { /* 事件总线可能已卸载 */ }
        }
        _stop.Cancel();
        _logQueue.Writer.TryComplete();
        try { _logWorker?.Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
        catch (OperationCanceledException) { }
        WebSession[] sessions;
        lock (_sessionsGate)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }
        foreach (var session in sessions) session.DisposeNative();
        _native.Dispose();
        _stop.Dispose();
    }

    // ------------------------------------------------------------------ 能力/插件中心

    public SchemaWebCapabilitiesView Capabilities()
    {
        var capabilities = _native.Capabilities();
        return new SchemaWebCapabilitiesView(capabilities.SchemaRuntime, capabilities.EngineVersion, capabilities.Platform,
            capabilities.MaxLogBatch, capabilities.Features, capabilities.NativeAvailable, capabilities.Message);
    }

    public SchemaWebSourcesView Sources() => new(_repository.LoadSources().ToArray());

    public SchemaWebSourcesView SetSources(string[]? sources)
    {
        if (sources is null) throw new SchemaWebException(400, "缺少 sources 数组。");
        if (sources.Any(value => value is null)) throw new SchemaWebException(400, "插件源地址必须是字符串。");
        try
        {
            _repository.SaveSources(sources);
        }
        catch (ArgumentException error) { throw new SchemaWebException(400, error.Message); }
        catch (InvalidDataException error) { throw new SchemaWebException(400, error.Message); }
        return Sources();
    }

    public async Task<SchemaWebCatalogView> CatalogAsync(string? source, CancellationToken cancellationToken)
    {
        var configured = _repository.LoadSources();
        string? chosen;
        if (!string.IsNullOrWhiteSpace(source))
        {
            chosen = source.Trim();
            if (!configured.Any(value => string.Equals(value, chosen, StringComparison.OrdinalIgnoreCase)))
                throw new SchemaWebException(400, "该插件源未在已配置来源中。");
        }
        else
        {
            chosen = configured.FirstOrDefault();
            if (chosen is null) throw new SchemaWebException(400, "尚未配置 Schema 插件源。");
        }
        var catalog = await _repository.FetchAsync(chosen, cancellationToken).ConfigureAwait(false);
        var installed = _library.Installed();
        var entries = catalog.Plugins.Select(entry =>
        {
            var current = installed.FirstOrDefault(item => item.Metadata.Id == entry.Id);
            return new SchemaWebCatalogEntryView(entry.Id, entry.Name, entry.Version, entry.Description, entry.Engine,
                entry.SdkVersion, entry.Authors ?? [], entry.License, entry.Homepage, entry.Compatibility,
                current is not null, current?.Digest, entry.Icon?.Id);
        }).ToArray();
        return new SchemaWebCatalogView(catalog.Url, catalog.Revision, catalog.Name, catalog.Description, entries);
    }

    public SchemaWebInstalledView[] Installed() => _library.Installed().Select(InstalledView).ToArray();

    private SchemaWebInstalledView InstalledView(SchemaInstallation installation)
    {
        var metadata = installation.Metadata;
        return new SchemaWebInstalledView(metadata.Id, metadata.Name, metadata.Version, metadata.Description, metadata.Engine,
            metadata.SdkVersion, metadata.Authors ?? [], metadata.License, metadata.Homepage, installation.Digest,
            installation.Source, installation.Revision, installation.IconAssetId,
            installation.IconAssetId is { } icon ? MediaPath(installation.Digest, icon) : null);
    }

    private static string MediaPath(string digest, string assetId) =>
        RolithaxPlugin.ApiPrefix + "/schema/web/media/" + digest + "/" + assetId;

    public async Task<SchemaWebInstalledView> InstallAsync(string? source, string? pluginId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) throw new SchemaWebException(400, "缺少插件 ID。");
        if (string.IsNullOrWhiteSpace(source)) throw new SchemaWebException(400, "缺少插件源地址。");
        pluginId = pluginId.Trim();
        if (pluginId.Length > 128) throw new SchemaWebException(400, "插件 ID 无效。");
        EnsureNativeAvailable();
        var catalog = await _repository.FetchAsync(source.Trim(), cancellationToken).ConfigureAwait(false);
        var entry = catalog.Plugins.FirstOrDefault(item => item.Id == pluginId)
            ?? throw new SchemaWebException(404, "插件源中没有找到该插件。");
        var installation = await _library.InstallAsync(catalog, entry, cancellationToken).ConfigureAwait(false);
        return InstalledView(installation);
    }

    public async Task<SchemaWebInstalledView> ImportAsync(string zipPath, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var installation = await _library.ImportAsync(zipPath, cancellationToken).ConfigureAwait(false);
        return InstalledView(installation);
    }

    public SchemaWebOkResponse Uninstall(string? pluginId)
    {
        pluginId = pluginId?.Trim() ?? "";
        if (pluginId.Length is < 1 or > 128) throw new SchemaWebException(400, "插件 ID 无效。");
        var installation = _library.Find(pluginId) ?? throw new SchemaWebException(404, "插件未安装。");
        _library.Uninstall(installation);
        EvictPlugin(pluginId);
        return new SchemaWebOkResponse(true);
    }

    /// <summary>卸载或版本替换后，让仍运行该插件的会话立即回到内置面板（下次请求也会自动校正）。</summary>
    public void EvictPlugin(string pluginId)
    {
        WebSession[] sessions;
        lock (_sessionsGate) sessions = [.. _sessions.Values];
        foreach (var session in sessions)
        {
            lock (session.Gate)
            {
                if (session.Disposed || session.Native is null) continue;
                if (session.Mode != SessionMode.Plugin && !string.Equals(session.Installation?.Metadata.Id, pluginId, StringComparison.Ordinal))
                    continue;
                if (!string.Equals(session.Installation?.Metadata.Id ?? session.Binding?.PluginId, pluginId, StringComparison.Ordinal))
                    continue;
                try
                {
                    var instance = Server(session.InstanceId);
                    ActivateBuiltin(session, instance, null, [], null, CancellationToken.None);
                }
                catch
                {
                    // 实例已不存在或原生异常：标记失配，下一次请求重新解析。
                    try { session.DisposeNative(); } catch { /* 忽略 */ }
                }
            }
        }
    }

    // ------------------------------------------------------------------ 实例列表

    public SchemaWebInstancesView Instances(string userId)
    {
        var servers = global::MSLX.SDK.MSLX.Config.Servers.GetServerList();
        var list = new List<SchemaWebInstanceView>();
        foreach (var server in servers)
        {
            if (server.ID <= 0) continue;
            if (!global::MSLX.SDK.MSLX.Config.Users.HasResourcePermission(userId, "server", server.ID)) continue;
            var running = false;
            try { running = _lifecycle?.IsServerRunning((uint)server.ID) ?? false; }
            catch { running = false; }
            list.Add(new SchemaWebInstanceView(server.ID, server.Name, server.Core ?? "", running));
        }
        return new SchemaWebInstancesView([.. list]);
    }

    // ------------------------------------------------------------------ 面板/绑定

    public SchemaWebPanelResponse Panel(string userId, int instanceId, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        ApplyPendingGap(instanceId);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var snapshot = session.Native!.Request(new { op = "snapshot" });
            return BuildPanel(session, snapshot);
        }
    }

    public SchemaWebPreflightView Preflight(string userId, int instanceId, string? pluginId, string? digest, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        pluginId = pluginId?.Trim() ?? "";
        if (pluginId.Length is < 1 or > 128) throw new SchemaWebException(400, "缺少有效的 pluginId。");
        var installation = _library.Find(pluginId) ?? throw new SchemaWebException(404, "插件未安装。");
        if (!string.IsNullOrWhiteSpace(digest) && !installation.Digest.Equals(digest.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new SchemaWebException(409, "已安装插件的摘要与请求不一致，请刷新后重试。");
        SchemaPackage package;
        try { package = _library.Load(installation); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new SchemaWebException(409, "已安装插件完整性校验失败：" + error.Message);
        }
        var checks = CheckPackage(package, instance, cancellationToken);
        return new SchemaWebPreflightView(
            new SchemaWebPreflightPluginView(installation.Metadata.Id, installation.Metadata.Name, installation.Metadata.Version, installation.Digest),
            package.Commands, package.Actions, checks);
    }

    public SchemaWebPanelResponse Bind(string userId, int instanceId, string? pluginId, string[]? grants, bool acceptUnknown, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        pluginId = pluginId?.Trim() ?? "";
        if (pluginId.Length is < 1 or > 128) throw new SchemaWebException(400, "缺少有效的 pluginId。");
        var installation = _library.Find(pluginId) ?? throw new SchemaWebException(404, "插件未安装。");
        SchemaPackage package;
        try { package = _library.Load(installation); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new SchemaWebException(409, "已安装插件完整性校验失败：" + error.Message);
        }

        var grantList = (grants ?? []).Where(value => value is not null).Distinct(StringComparer.Ordinal).ToArray();
        var declared = new HashSet<string>(package.Commands.Keys, StringComparer.Ordinal);
        foreach (var action in package.Actions.Keys) declared.Add(action);
        var unknownGrants = grantList.Where(value => !declared.Contains(value)).ToArray();
        if (unknownGrants.Length > 0)
            throw new SchemaWebException(409, "授权包含插件未声明的操作：" + string.Join("、", unknownGrants.Take(5)));

        var checks = CheckPackage(package, instance, cancellationToken);
        var incompatible = checks.Where(check => check.Status == "incompatible").ToArray();
        if (incompatible.Length > 0)
            throw new SchemaWebException(409, "版本要求未满足，无法绑定：" + string.Join("；", incompatible.Select(check => check.Label)));
        if (!acceptUnknown && checks.Any(check => check.Status == "unknown"))
            throw new SchemaWebException(409, "部分版本要求无法确认：" + string.Join("；", checks.Where(check => check.Status == "unknown").Select(check => check.Label)) +
                "。确认要启用请带 acceptUnknown=true 重试。");

        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            NativeSchemaSession native;
            HistoryTracker tracker;
            try
            {
                (native, tracker) = BuildPluginNative(instance, package, grantList, cancellationToken);
            }
            catch (NativeSchemaException error)
            {
                throw new SchemaWebException(409, "插件载入失败：" + error.Message);
            }
            catch (InvalidDataException error)
            {
                throw new SchemaWebException(409, error.Message);
            }
            JsonElement snapshot;
            try { snapshot = native.Request(new { op = "snapshot" }); }
            catch
            {
                native.Dispose();
                throw;
            }
            SchemaBinding binding;
            try
            {
                var instanceKey = instanceId.ToString(CultureInfo.InvariantCulture);
                _library.Bind(userId, instanceKey, installation, grantList, acceptUnknown);
                binding = new SchemaBinding(userId, instanceKey, installation.Metadata.Id,
                    installation.Digest, grantList, acceptUnknown);
            }
            catch (InvalidDataException error)
            {
                native.Dispose();
                throw new SchemaWebException(409, error.Message);
            }
            catch
            {
                native.Dispose();
                throw;
            }
            ApplyPlugin(session, native, tracker, installation, binding, package, checks, CompatibilityFor(checks), Signature(binding));
            return BuildPanel(session, snapshot);
        }
    }

    public SchemaWebPanelResponse Unbind(string userId, int instanceId, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        _library.ClearBinding(userId, instanceId.ToString(CultureInfo.InvariantCulture));
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            ActivateBuiltin(session, instance, null, [], null, cancellationToken);
            var snapshot = session.Native!.Request(new { op = "snapshot" });
            return BuildPanel(session, snapshot);
        }
    }

    public SchemaWebPanelResponse Reset(string userId, int instanceId, long? expectedRevision, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken); // 先同步绑定变化（签名不同才重建）
            var current = session.Native!.Request(new { op = "snapshot" });
            var packageRevision = current.Field("packageRevision").LongValue();
            if (expectedRevision is { } expected && expected != packageRevision)
                throw new SchemaWebException(409, "面板版本已变更，请刷新后重试。");

            // reset 兼作「重新检查绑定/从回退状态恢复」入口：重新执行 preflight；健康插件不重建会话，
            // 仅在 回退内置→恢复插件 或 插件→不兼容回退 时切换模型，保证正常 reset 的 packageRevision 递增。
            var binding = _library.Binding(session.UserId, session.InstanceId.ToString(CultureInfo.InvariantCulture));
            if (binding is not null)
            {
                var signature = Signature(binding.Value.Binding);
                SchemaPackage? package = null;
                try { package = _library.Load(binding.Value.Installation); }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
                {
                    if (session.Mode == SessionMode.Plugin || !string.Equals(session.EvaluatedKey, signature, StringComparison.Ordinal))
                        ActivateBuiltin(session, instance, signature, [], "无法载入已绑定的插件。请从插件中心检查或重新安装。", cancellationToken);
                }
                if (package is not null)
                {
                    var checks = CheckPackage(package, instance, cancellationToken);
                    var blocked = BlockReason(checks, binding.Value.Binding.AcceptUnknown);
                    if (blocked is not null)
                    {
                        if (session.Mode == SessionMode.Plugin || !string.Equals(session.EvaluatedKey, signature, StringComparison.Ordinal))
                            ActivateBuiltin(session, instance, signature, checks, blocked, cancellationToken);
                        else
                        {
                            session.Checks = checks;
                            session.Compatibility = blocked;
                        }
                    }
                    else if (session.Mode == SessionMode.Builtin)
                    {
                        try
                        {
                            var (native, tracker) = BuildPluginNative(instance, package, binding.Value.Binding.Grants, cancellationToken);
                            ApplyPlugin(session, native, tracker, binding.Value.Installation, binding.Value.Binding, package, checks,
                                CompatibilityFor(checks), signature);
                        }
                        catch (Exception error) when (error is InvalidDataException or NativeSchemaException or IOException or UnauthorizedAccessException)
                        {
                            ActivateBuiltin(session, instance, signature, checks, "无法载入已绑定的插件。请从插件中心检查或重新安装。", cancellationToken);
                        }
                    }
                    else
                    {
                        session.Checks = checks;
                        session.Compatibility = CompatibilityFor(checks);
                    }
                }
            }

            session.Native!.Request(new { op = "reset" });
            session.History = new HistoryTracker();
            var snapshot = session.Native.Request(new { op = "snapshot" });
            return BuildPanel(session, snapshot);
        }
    }

    public SchemaWebPanelResponse Gap(string userId, int instanceId, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            session.Native!.Request(new { op = "gap" });
            var snapshot = session.Native.Request(new { op = "snapshot" });
            return BuildPanel(session, snapshot);
        }
    }

    private SchemaWebPanelResponse BuildPanel(WebSession session, JsonElement snapshot)
    {
        SchemaWebPanelBound? bound = null;
        if (session.Mode == SessionMode.Plugin && session.Installation is { } installation &&
            session.Package is { } package && session.Binding is { } binding)
        {
            bound = new SchemaWebPanelBound(package.Metadata.Id, package.Metadata.Name, package.Metadata.Version,
                installation.Digest, binding.Grants, package.Commands, package.Actions);
        }
        return new SchemaWebPanelResponse(bound, bound is null, snapshot, session.Checks, session.Compatibility,
            new SchemaRuntimeInfo(true, _native.Version?.RuntimeVersion, _native.Version?.MaxLogBatch ?? MaxLogBatch));
    }

    private static void ApplyPlugin(WebSession session, NativeSchemaSession native, HistoryTracker tracker,
        SchemaInstallation installation, SchemaBinding binding, SchemaPackage package, SchemaWebPreflightCheckView[] checks,
        string? compatibility, string signature)
    {
        var old = session.Native;
        session.Native = native;
        old?.Dispose();
        session.Mode = SessionMode.Plugin;
        session.Installation = installation;
        session.Binding = binding;
        session.Package = package;
        session.Checks = checks;
        session.Compatibility = compatibility;
        session.EvaluatedKey = signature;
        session.History = tracker;
    }

    private void ActivateBuiltin(WebSession session, McServerInfo.ServerInfo instance, string? evaluatedKey,
        SchemaWebPreflightCheckView[] checks, string? compatibility, CancellationToken cancellationToken)
    {
        var native = _native.CreateSession();
        try
        {
            native.Request(new { op = "restore" });
            var tracker = new HistoryTracker();
            ReplayLogs(native, tracker, instance.ID, cancellationToken);
            var old = session.Native;
            session.Native = native;
            old?.Dispose();
            session.Mode = SessionMode.Builtin;
            session.Installation = null;
            session.Binding = null;
            session.Package = null;
            session.Checks = checks;
            session.Compatibility = compatibility;
            session.EvaluatedKey = evaluatedKey;
            session.History = tracker;
        }
        catch
        {
            native.Dispose();
            throw;
        }
    }

    private (NativeSchemaSession Native, HistoryTracker History) BuildPluginNative(McServerInfo.ServerInfo instance,
        SchemaPackage package, string[] grants, CancellationToken cancellationToken)
    {
        var native = _native.CreateSession();
        try
        {
            native.Request(new { op = "reload", source = package.Source, allowedCommands = grants });
            var tracker = new HistoryTracker();
            ReplayLogs(native, tracker, instance.ID, cancellationToken);
            return (native, tracker);
        }
        catch
        {
            native.Dispose();
            throw;
        }
    }

    private void EnsureSessionState(WebSession session, McServerInfo.ServerInfo instance, CancellationToken cancellationToken)
    {
        var binding = _library.Binding(session.UserId, session.InstanceId.ToString(CultureInfo.InvariantCulture));
        var signature = binding is null ? null : Signature(binding.Value.Binding);
        if (session.Native is not null && string.Equals(session.EvaluatedKey, signature, StringComparison.Ordinal)) return;
        if (binding is null)
        {
            ActivateBuiltin(session, instance, null, [], null, cancellationToken);
            return;
        }
        SchemaPackage package;
        try { package = _library.Load(binding.Value.Installation); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            ActivateBuiltin(session, instance, signature, [], "无法载入已绑定的插件。请从插件中心检查或重新安装。", cancellationToken);
            return;
        }
        var checks = CheckPackage(package, instance, cancellationToken);
        var blocked = BlockReason(checks, binding.Value.Binding.AcceptUnknown);
        if (blocked is not null)
        {
            ActivateBuiltin(session, instance, signature, checks, blocked, cancellationToken);
            return;
        }
        try
        {
            var (native, tracker) = BuildPluginNative(instance, package, binding.Value.Binding.Grants, cancellationToken);
            ApplyPlugin(session, native, tracker, binding.Value.Installation, binding.Value.Binding, package, checks,
                CompatibilityFor(checks), signature!);
        }
        catch (Exception error) when (error is InvalidDataException or NativeSchemaException or IOException or UnauthorizedAccessException)
        {
            ActivateBuiltin(session, instance, signature, checks, "无法载入已绑定的插件。请从插件中心检查或重新安装。", cancellationToken);
        }
    }

    // ------------------------------------------------------------------ 命令

    public SchemaWebPrepareCommandView PrepareCommand(string userId, int instanceId, string? actionId,
        Dictionary<string, string?>? arguments, long? expectedRevision, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var revision = RequireRevision(expectedRevision);
        var id = RequireActionId(actionId);
        var args = NormalizeArguments(arguments);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var command = ResolveCommand(session, id, args, revision);
            return new SchemaWebPrepareCommandView(command);
        }
    }

    public SchemaWebCommandSentView Command(string userId, int instanceId, string? actionId,
        Dictionary<string, string?>? arguments, long? expectedRevision, string? confirmedCommand, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var revision = RequireRevision(expectedRevision);
        var id = RequireActionId(actionId);
        var args = NormalizeArguments(arguments);
        if (confirmedCommand is null) throw new SchemaWebException(400, "缺少 confirmedCommand。");
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var command = ResolveCommand(session, id, args, revision);
            if (!string.Equals(command, confirmedCommand, StringComparison.Ordinal))
                throw new SchemaWebException(409, "确认的命令与当前校验结果不一致，请刷新面板后重试。");
            if (_console is null) throw new SchemaWebException(503, "实例控制台服务不可用。");
            bool sent;
            try { sent = _console.SendCommand((uint)instanceId, command, true); }
            catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException or ArgumentException)
            {
                sent = false;
            }
            if (!sent) throw new SchemaWebException(409, "命令发送失败：实例未运行或控制台不可用。");
            return new SchemaWebCommandSentView(true, command);
        }
    }

    private static string ResolveCommand(WebSession session, string actionId, Dictionary<string, string>? arguments, long expectedRevision)
    {
        JsonElement result;
        try
        {
            result = session.Native!.Request(new
            {
                op = "command", actionId, arguments = arguments ?? new Dictionary<string, string>(), expectedRevision,
            });
        }
        catch (NativeSchemaException error)
        {
            throw new SchemaWebException(409, error.Message);
        }
        if (result.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(result.GetString()))
            throw new SchemaWebException(409, "操作未授权、参数不合法或面板版本已变更，请刷新后重试。");
        return result.GetString()!;
    }

    private static Dictionary<string, string>? NormalizeArguments(Dictionary<string, string?>? arguments)
    {
        if (arguments is null) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
        {
            if (key.Length is < 1 or > 128 || value is null)
                throw new SchemaWebException(400, "命令参数必须是字符串键值对象。");
            result[key] = value;
        }
        return result;
    }

    // ------------------------------------------------------------------ 动作

    public Dictionary<string, object?> PrepareAction(string userId, int instanceId, string? actionId, long? expectedRevision,
        CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var revision = RequireRevision(expectedRevision);
        var id = RequireActionId(actionId);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var action = ResolveAction(session, id, revision);
            var kind = action.Field("kind").StringValue();
            if (kind == "file")
            {
                return new Dictionary<string, object?>
                {
                    ["kind"] = "file",
                    ["operation"] = action.Field("operation").StringValue(),
                    ["root"] = action.Field("root").StringValue(),
                    ["path"] = action.Field("path").StringValue(),
                };
            }
            if (kind == "host-task")
            {
                return new Dictionary<string, object?>
                {
                    ["kind"] = "host-task",
                    ["taskId"] = action.Field("taskId").StringValue(),
                };
            }
            throw new SchemaWebException(409, "插件声明了不支持的动作类型。");
        }
    }

    private static JsonElement ResolveAction(WebSession session, string actionId, long expectedRevision)
    {
        JsonElement result;
        try
        {
            result = session.Native!.Request(new { op = "prepareAction", actionId, expectedRevision });
        }
        catch (NativeSchemaException error)
        {
            throw new SchemaWebException(409, error.Message);
        }
        if (result.ValueKind != JsonValueKind.Object)
            throw new SchemaWebException(409, "操作未授权或面板版本已变更，请刷新后重试。");
        return result;
    }

    public async Task<SchemaWebHostTaskView> HostTaskAsync(string userId, int instanceId, string? actionId, long? expectedRevision,
        string? taskId, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var revision = RequireRevision(expectedRevision);
        var id = RequireActionId(actionId);
        var session = GetOrCreateSession(userId, instanceId);
        string resolvedTask;
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var action = ResolveAction(session, id, revision);
            if (action.Field("kind").StringValue() != "host-task")
                throw new SchemaWebException(409, "该动作不是宿主机任务。");
            resolvedTask = action.Field("taskId").StringValue();
            if (resolvedTask.Length == 0 || !WorkerProtocol.IsTaskId(resolvedTask))
                throw new SchemaWebException(409, "插件声明的宿主机任务无效。");
            if (!string.IsNullOrEmpty(taskId) && !string.Equals(taskId, resolvedTask, StringComparison.Ordinal))
                throw new SchemaWebException(409, "任务与插件声明的动作不一致。");
        }
        if (!HostTasksEnabled())
            throw new SchemaWebException(403, "宿主机任务未启用，请先在扩展 API 设置中开启 hostTasks。");

        TaskResult result;
        try
        {
            var reply = await WorkerClient.RequestAsync(new WorkerRequest("run", userId, instanceId, resolvedTask), cancellationToken)
                .ConfigureAwait(false);
            if (reply.Code == 403) throw new SchemaWebException(403, "没有此宿主机任务的权限。");
            if (reply.Code == 429) throw new SchemaWebException(429, "宿主机任务繁忙，请稍后重试。");
            if (reply.Code != 200 || reply.Result is null) throw new SchemaWebException(503, "宿主机 Worker 暂不可用。");
            result = reply.Result;
        }
        catch (Exception error) when (WorkerUnavailable(error))
        {
            throw new SchemaWebException(503, "宿主机 Worker 暂不可用。");
        }

        var status = result.Status is "completed" or "failed" or "timedOut" ? result.Status : "failed";
        var summary = status switch { "completed" => "任务已完成。", "timedOut" => "任务已超时。", _ => "任务失败。" };
        if (result.Truncated) summary += " 输出已截断。";
        var exitCode = result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "";
        var output = result.Output ?? "";

        JsonElement snapshot;
        lock (session.Gate)
        {
            EnsureAlive(session);
            try
            {
                // 运行期间可能发生 reset/reload/重新绑定：仅当动作与 revision 仍有效才回传事件。
                var again = session.Native!.Request(new { op = "prepareAction", actionId = id, expectedRevision = revision });
                if (again.ValueKind == JsonValueKind.Object && again.Field("kind").StringValue() == "host-task" &&
                    again.Field("taskId").StringValue() == resolvedTask)
                {
                    session.Native.Request(new
                    {
                        op = "event", expectedRevision = revision, eventType = "action",
                        result = new { actionId = id, status, summary },
                    });
                }
            }
            catch (NativeSchemaException) { /* 仅 SDK 3 Lua 接受 event；其余插件忽略 */ }
            snapshot = session.Native!.Request(new { op = "snapshot" });
        }
        return new SchemaWebHostTaskView(status, summary, exitCode, output, result.Truncated, snapshot);
    }

    public SchemaWebFileActionView FileAction(string userId, int instanceId, SchemaWebFileActionRequest request, CancellationToken cancellationToken)
    {
        EnsureNativeAvailable();
        var instance = Server(instanceId);
        var revision = RequireRevision(request.ExpectedRevision);
        var id = RequireActionId(request.ActionId);
        var session = GetOrCreateSession(userId, instanceId);
        lock (session.Gate)
        {
            EnsureAlive(session);
            EnsureSessionState(session, instance, cancellationToken);
            var action = ResolveAction(session, id, revision);
            if (action.Field("kind").StringValue() != "file")
                throw new SchemaWebException(409, "该动作不是文件操作。");
            var declaredOperation = action.Field("operation").StringValue();
            var declaredRoot = action.Field("root").StringValue();
            var declaredPath = action.Field("path").StringValue();
            var operation = string.IsNullOrEmpty(request.Operation) ? declaredOperation : request.Operation!;
            var root = string.IsNullOrEmpty(request.Root) ? declaredRoot : request.Root!;
            if (!string.Equals(operation, declaredOperation, StringComparison.Ordinal))
                throw new SchemaWebException(409, "文件操作与插件声明的动作不一致。");
            if (!string.Equals(root, declaredRoot, StringComparison.Ordinal))
                throw new SchemaWebException(409, "目录根与插件声明的动作不一致。");
            if (!SchemaFileSandbox.IsAllowedRoot(declaredRoot))
                throw new SchemaWebException(409, "插件声明的目录根无效。");
            // manifest 的 path 只是默认目标；显式传入 "" 表示 root 本身（前端可浏览到声明 path 之上/根目录）。
            var path = request.Path ?? declaredPath;

            InstanceLayout layout;
            try { layout = InstanceMetadata.Layout(instance); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                throw new SchemaWebException(422, "无法识别当前实例的目录布局。");
            }
            string rootFull;
            try { rootFull = SchemaFileSandbox.ResolveRoot(layout, instance.Base, declaredRoot); }
            catch (SchemaWebException) { throw; }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                throw new SchemaWebException(422, "无法解析实例目录。");
            }

            var result = SchemaFileSandbox.Execute(rootFull, operation, path, request.Name, request.Content,
                request.ContentBase64, request.TargetPath);
            var summary = FileOperationName(operation) + "已完成。";
            try
            {
                session.Native!.Request(new
                {
                    op = "event", expectedRevision = revision, eventType = "action",
                    result = new { actionId = id, status = "completed", summary },
                });
            }
            catch (NativeSchemaException) { /* 仅 SDK 3 Lua 接受 event；其余插件忽略 */ }
            var snapshot = session.Native!.Request(new { op = "snapshot" });
            return new SchemaWebFileActionView(snapshot, result);
        }
    }

    public SchemaMediaFile? ResolveMedia(string digest, string assetId) => _library.ResolveMedia(digest, assetId);

    // ------------------------------------------------------------------ 日志

    private void HandleServerLogReceived(object? sender, ServerLogEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (args is null || args.InstanceId == 0 || args.InstanceId > int.MaxValue) return;
        var line = args.LogLine;
        if (string.IsNullOrEmpty(line)) return;
        try
        {
            if (!_logQueue.Writer.TryWrite(new LogItem((int)args.InstanceId, line)))
                _gapPending[(int)args.InstanceId] = 1;
        }
        catch (ChannelClosedException) { }
    }

    /// <summary>日志队列曾溢出：给该实例现有会话显式补一次原生 gap，置 stale 而不是静默漏行。</summary>
    private void ApplyPendingGap(int instanceId)
    {
        if (!_gapPending.TryRemove(instanceId, out _)) return;
        WebSession[] sessions;
        lock (_sessionsGate)
            sessions = _sessions.Values.Where(session => session.InstanceId == instanceId && !session.Disposed).ToArray();
        foreach (var session in sessions)
        {
            lock (session.Gate)
            {
                if (session.Disposed || session.Native is null) continue;
                try { session.Native.Request(new { op = "gap" }); }
                catch (Exception error) when (error is SchemaRuntimeUnavailableException or ObjectDisposedException or IOException) { }
            }
        }
    }

    private async Task RunLogWorkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _logQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                ApplyPendingGap(item.InstanceId);
                WebSession[] sessions;
                lock (_sessionsGate)
                    sessions = _sessions.Values.Where(session => session.InstanceId == item.InstanceId && !session.Disposed).ToArray();
                foreach (var session in sessions)
                {
                    if (session.Disposed) continue;
                    try { FeedLiveLog(session, item.Line); }
                    catch (Exception error) when (error is SchemaRuntimeUnavailableException or ObjectDisposedException or IOException)
                    {
                        // 会话销毁/运行时卸载期间丢弃；不阻塞日志分发。
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
    }

    private static void FeedLiveLog(WebSession session, string line)
    {
        lock (session.Gate)
        {
            if (session.Disposed || session.Native is null) return;
            var size = Classify(line, out var kind);
            try
            {
                if (kind == TextKind.Oversize)
                {
                    session.Native.Request(new { op = "gap" });
                    return;
                }
                if (kind == TextKind.Ignored) return;
                if (session.History.WouldOverflow(size)) session.Native.Request(new { op = "gap" });
                session.Native.Request(new { op = "log", text = line });
                session.History.Accept(line);
            }
            catch (Exception error) when (error is NativeSchemaException or SchemaRuntimeUnavailableException or ObjectDisposedException)
            {
                // 原生拒绝单行日志不影响后续日志与宿主。
            }
        }
    }

    /// <summary>按原生保留策略（≤256 行 / ≤256 KiB）从主机日志尾部取可回放的一段，再按 ≤128 行分批送入。</summary>
    private void ReplayLogs(NativeSchemaSession native, HistoryTracker tracker, int instanceId, CancellationToken cancellationToken)
    {
        List<string> logs;
        try { logs = _console?.GetLogs((uint)instanceId) ?? []; }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            logs = [];
        }
        var selected = SelectReplayLines(logs, cancellationToken);
        if (selected.Count == 0) return;
        for (var offset = 0; offset < selected.Count; offset += LogBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = selected.GetRange(offset, Math.Min(LogBatchSize, selected.Count - offset)).ToArray();
            native.Request(new { op = "logs", lines = batch });
            foreach (var line in batch) tracker.Accept(line);
        }
    }

    internal static List<string> SelectReplayLines(IReadOnlyList<string> logs, CancellationToken cancellationToken)
    {
        var picked = new List<string>();
        var count = 0;
        long bytes = 0;
        for (var index = logs.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = logs[index] ?? "";
            var size = Classify(line, out var kind);
            if (kind == TextKind.History)
            {
                if (count + 1 > HistoryMaxLines || bytes + size > HistoryMaxBytes) break;
                count++;
                bytes += size;
            }
            else if (kind == TextKind.Oversize && picked.Count >= HistoryMaxLines)
            {
                // 超大行（原生会 gap 且不入历史）不占历史额度，但回放数量仍需有界。
                break;
            }
            picked.Add(line);
            if (picked.Count >= HistoryMaxLines + LogBatchSize) break;
        }
        picked.Reverse();
        return picked;
    }

    // ------------------------------------------------------------------ 基础设施

    private string SessionKey(string userId, int instanceId) => userId + "\u001f" + instanceId.ToString(CultureInfo.InvariantCulture);

    private WebSession GetOrCreateSession(string userId, int instanceId)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new SchemaWebException(503, "Schema 运行时正在关闭，请稍后重试。");
        lock (_sessionsGate)
        {
            if (!_sessions.TryGetValue(SessionKey(userId, instanceId), out var session))
            {
                session = new WebSession(userId, instanceId);
                _sessions[session.Key] = session;
            }
            return session;
        }
    }

    private static void EnsureAlive(WebSession session)
    {
        if (session.Disposed) throw new SchemaWebException(503, "Schema 会话已关闭，请重试。");
    }

    private static McServerInfo.ServerInfo Server(int instanceId)
    {
        if (instanceId <= 0) throw new SchemaWebException(400, "实例编号无效。");
        var server = global::MSLX.SDK.MSLX.Config.Servers.GetServer((uint)instanceId);
        return server ?? throw new SchemaWebException(404, "实例不存在。");
    }

    private void EnsureNativeAvailable()
    {
        if (!_native.IsAvailable)
            throw new SchemaRuntimeUnavailableException(_native.UnavailableMessage ?? "原生 Schema 运行时不可用。");
    }

    private static long RequireRevision(long? expectedRevision) =>
        expectedRevision ?? throw new SchemaWebException(409, "缺少 expectedRevision，请刷新面板后重试。");

    private static string RequireActionId(string? actionId)
    {
        actionId = actionId?.Trim() ?? "";
        if (actionId.Length is < 1 or > 128) throw new SchemaWebException(400, "缺少有效的 actionId。");
        return actionId;
    }

    private static string Signature(SchemaBinding binding) =>
        binding.PluginId + "|" + binding.Digest + "|" + (binding.AcceptUnknown ? "1" : "0") + "|" +
        string.Join("\u001f", binding.Grants.OrderBy(value => value, StringComparer.Ordinal));

    private static string? BlockReason(SchemaWebPreflightCheckView[] checks, bool acceptUnknown)
    {
        if (checks.Any(check => check.Status == "incompatible"))
            return "已绑定的插件版本要求未满足，当前使用内置 Schema。";
        if (!acceptUnknown && checks.Any(check => check.Status == "unknown"))
            return "请确认已绑定插件的版本要求后再启用。当前使用内置 Schema。";
        return null;
    }

    private static string? CompatibilityFor(SchemaWebPreflightCheckView[] checks)
    {
        if (checks.Length == 0) return null;
        return checks.Any(check => check.Status == "unknown") ? "部分版本无法确认，已按你的选择启用。" : "已验证插件所需版本。";
    }

    private static SchemaWebPreflightCheckView[] CheckPackage(SchemaPackage package, McServerInfo.ServerInfo instance,
        CancellationToken cancellationToken)
    {
        var result = new List<SchemaWebPreflightCheckView>(package.Preflight.Length);
        foreach (var probe in package.Preflight)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VersionProbe observed;
            try { observed = InstanceMetadata.Probe(instance, probe.Kind, probe.Id, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or
                UnauthorizedAccessException or PlatformNotSupportedException)
            {
                observed = new VersionProbe("unknown");
            }
            var status = observed.Status switch
            {
                "found" when string.Equals(observed.Version, probe.Version, StringComparison.Ordinal) => "compatible",
                "found" => "incompatible",
                "missing" => "incompatible",
                _ => "unknown",
            };
            var detected = observed.Status == "found" ? observed.Version : null;
            var kind = probe.Kind switch
            {
                "mod" => "模组",
                "minecraftPlugin" => "Minecraft 插件",
                "mcdrPlugin" => "MCDR 插件",
                _ => "插件",
            };
            var observedText = detected is { Length: > 0 } version ? $"检测到 {version}" : status == "incompatible" ? "未找到" : "无法确认";
            result.Add(new SchemaWebPreflightCheckView(probe.Kind, probe.Id, probe.Version, status, detected,
                $"{kind} {probe.Id}：要求 {probe.Version}，{observedText}"));
        }
        return [.. result];
    }

    private bool HostTasksEnabled()
    {
        if (_features is null) return false;
        try { return _features.Get()["hostTasks"]; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool WorkerUnavailable(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or InvalidOperationException or JsonException or
        System.Net.Sockets.SocketException or System.Security.Cryptography.CryptographicException or TimeoutException;

    private static string FileOperationName(string operation) => operation switch
    {
        "list" => "查看目录",
        "read" => "查看文件",
        "write" => "编辑文件",
        "upload" => "上传文件",
        "download" => "下载文件",
        "rename" => "重命名",
        "delete" => "删除",
        "mkdir" => "新建目录",
        _ => "文件操作",
    };
}
