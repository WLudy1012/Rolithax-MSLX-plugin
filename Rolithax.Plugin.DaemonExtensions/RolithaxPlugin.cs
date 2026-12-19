using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Rolithax.Plugin.DaemonExtensions.Pairing;
using Rolithax.Plugin.DaemonExtensions.ServerIcon;
using Rolithax.Plugin.DaemonExtensions.Resources;
using Rolithax.Plugin.DaemonExtensions.Schema;
using MSLX.SDK;
using MSLX.SDK.Interfaces;
using MSLX.SDK.IServices;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;

[assembly: ApplicationPart("Rolithax.Plugin.DaemonExtensions")]

namespace Rolithax.Plugin.DaemonExtensions;

/// <summary>
/// Rolithax Launcher 扩展插件：为 Rolithax Launcher 提供统一服务端扩展能力的第三方插件。
///
/// Daemon 的 PluginManager 对每个程序集只识别第一个 IPlugin 实现，因此这里用单一入口，
/// 在 OnRegisterEndpoints 中按插件 ID 挂载规范端点。
/// </summary>
public sealed class RolithaxPlugin : IPlugin
{
    /// <summary>
    /// 插件唯一标识须与前端 package.json.name 和 pluginConfig.name 一致。
    /// DLL 文件名是程序集名称，不要求等于 ID；旧插件须先卸载，避免重复注册端点。
    /// </summary>
    public const string PluginId = "mslx-plugin-rolithax";

    // 按官方规范将公开 API 放在 /api/plugin/{plugin-id}/ 下，防止插件之间路由冲突。
    public const string ApiPrefix = "/api/plugin/" + PluginId;
    public const int SchemaProtocolVersion = 1;
    public static string AssemblyVersion =>
        typeof(RolithaxPlugin).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string Id => PluginId;

    public string Name => "Rolithax Launcher Daemon 扩展";

    public string Description =>
        "Rolithax Launcher 配套扩展，提供扫码配对、设备图标、服务器本机资源安装与 Rolithax Schema 面板后端。";

    public string Version => AssemblyVersion;

    public string MinSDKVersion => "1.7.3";

    public string Developer => "WLudy1012";

    public string AuthorUrl => "https://github.com/WLudy1012";

    public string PluginUrl => "https://github.com/WLudy1012/Rolithax-MSLX-plugin";

    public string Icon => "https://cdnjson.com/images/2026/10/10/ic_launcher_foreground.png";

    // 说明：当前工作区 MSLX.SDK 为 1.7.3，尚未定义 PluginMultiNodeSupport / SupportsMultiNode；
    // 编译不过故暂不声明。SDK 升级到含该成员后可在本类补：public PluginMultiNodeSupport SupportsMultiNode => PluginMultiNodeSupport.Unsupported;

    private PairingService? _pairing;
    private ServerIconService? _serverIcon;
    private ResourceInstallService? _resourceInstaller;
    private WorkerDeployment? _workerDeployment;
    private SchemaWebRuntime? _schemaWeb;
    private FeatureSettings? _features;
    private IInstanceConsoleService? _instanceConsole;
    private IInstanceLifecycleService? _instanceLifecycle;
    private bool _pairingInitialized;

    public void OnPluginInitialize(IServiceProvider serviceProvider)
    {
        // 这些宿主服务为单例（Program.cs 注册）；取不到时 Schema 运行时返回 501/503 可读降级，不影响其它端点。
        try { _instanceConsole = serviceProvider.GetService(typeof(IInstanceConsoleService)) as IInstanceConsoleService; }
        catch (Exception error)
        {
            SafeLogError("[SchemaWeb] 无法解析 IInstanceConsoleService", error);
        }
        try { _instanceLifecycle = serviceProvider.GetService(typeof(IInstanceLifecycleService)) as IInstanceLifecycleService; }
        catch (Exception error)
        {
            SafeLogError("[SchemaWeb] 无法解析 IInstanceLifecycleService", error);
        }
    }

    public void OnLoad()
    {
        // 配对：安装密钥准备 + 过期清理定时器（幂等，热加载多次仅初始化一次）
        _pairing ??= new PairingService();
        if (!_pairingInitialized)
        {
            _pairingInitialized = true;
            _pairing.Initialize();
        }

        // 图标：无状态，仅准备实例
        _serverIcon ??= new ServerIconService();
        _resourceInstaller ??= new ResourceInstallService();
        // 宿主机 Worker：已一键部署则随 Daemon 一起拉起
        _workerDeployment ??= new WorkerDeployment();
        _workerDeployment.EnsureStarted();

        // Schema Web 后端：准备插件库/源存储、原生运行时与日志订阅
        try
        {
            EnsureSchemaWeb();
        }
        catch (Exception error)
        {
            SafeLogError("[SchemaWeb] 初始化失败", error);
        }
    }

    public void OnUnload()
    {
        _pairing?.DeviceInvalidated -= OnDeviceInvalidated;
        _pairing?.Shutdown();
        _resourceInstaller?.Shutdown();
        _workerDeployment?.Stop();
        try { _schemaWeb?.Dispose(); }
        catch (Exception error) { SafeLogError("[SchemaWeb] 卸载清理失败", error); }
        _schemaWeb = null;
        _pairingInitialized = false;
    }

    public void OnRegisterEndpoints(IEndpointRouteBuilder endpoints)
    {
        _pairing ??= new PairingService();
        _serverIcon ??= new ServerIconService();
        _resourceInstaller ??= new ResourceInstallService();

        // 三组端点共用一道请求期授权校验：配对设备凭据到期/撤销/签发链失效后立即拒绝。
        // 校验通过后记录一次活动：规律使用时自动续签设备租约。
        var pairing = _pairing;
        var api = endpoints.MapGroup(ApiPrefix);
        api.AddEndpointFilter(async (context, next) =>
        {
            var rejected = DeviceLeaseGuard.Reject(context.HttpContext, pairing);
            if (rejected is not null) return rejected;
            pairing.RecordActivity(context.HttpContext.User?.FindFirst("UserId")?.Value);
            return await next(context);
        });

        var features = _features ??= new FeatureSettings();
        FeatureEndpoints.Map(api, features);
        _pairing.DeviceInvalidated -= OnDeviceInvalidated;
        _pairing.DeviceInvalidated += OnDeviceInvalidated;
        PairingEndpoints.Map(features.Guard(api.MapGroup("/pair"), "pairing"), _pairing, "", null);
        if (_workerDeployment is not null)
            PairingEndpoints.MapWorker(api.MapGroup("/pair"), _workerDeployment, "");
        ServerIconEndpoints.Map(features.Guard(api.MapGroup("/icon"), "serverIcon"), _serverIcon, "");
        ResourceInstallEndpoints.Map(features.Guard(api.MapGroup("/resources"), "resourceInstall"), _resourceInstaller, "");
        SchemaEndpoints.Map(api.MapGroup("/schema"), features, pairing);

        // Schema Web 后端（插件库/源/安装/导入、实例绑定/面板会话、命令/动作/媒体）
        try
        {
            SchemaWebEndpoints.Map(api.MapGroup("/schema/web"), EnsureSchemaWeb(), features);
        }
        catch (Exception error)
        {
            SafeLogError("[SchemaWeb] 挂载接口失败", error);
        }

        global::MSLX.SDK.MSLX.Logger.Info($"[{PluginId}] Rolithax 扩展已挂载配对、图标、资源安装与 Schema Web 接口");
    }

    private SchemaWebRuntime EnsureSchemaWeb()
    {
        if (_schemaWeb is not null) return _schemaWeb;
        _features ??= new FeatureSettings();
        var root = NativeSchemaRuntime.DefaultStorageRoot();
        IMSLXEvents? events = null;
        try { events = global::MSLX.SDK.MSLX.Events; }
        catch { /* 宿主未提供事件总线时退化为无实时日志（仍可轮询面板） */ }
        var runtime = new SchemaWebRuntime(root, _instanceConsole, _instanceLifecycle, events, _features);
        runtime.Start();
        _schemaWeb = runtime;
        return runtime;
    }

    private static void SafeLogError(string message, Exception error)
    {
        try { global::MSLX.SDK.MSLX.Logger.Error($"{message}: {error.GetType().Name}: {error.Message}"); }
        catch { /* 日志不可用时忽略 */ }
    }

    private void OnDeviceInvalidated(string userId) => _resourceInstaller?.CancelForUser(userId);
}
