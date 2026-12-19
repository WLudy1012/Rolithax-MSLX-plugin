using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MSLX.SDK.Events;
using MSLX.SDK.Interfaces;
using MSLX.SDK.IServices;
using MSLX.SDK.Models;
using Newtonsoft.Json.Linq;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>
/// Windows 原生集成测试：导入真实 SDK3 包（YAML + Lua）、会话回放、两步命令、文件动作、
/// 宿主动作错误路径、reset/gap、实时日志、媒体与按用户隔离。非 Windows 或 DLL 不可加载时直接跳过。
/// </summary>
public sealed class SchemaWebNativeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rolithax-schema-web-native-");

    [Fact]
    public async Task NativeRuntimeCoversImportPanelCommandsActionsEventsMediaAndIsolation()
    {
        if (!OperatingSystem.IsWindows()) return; // CI ubuntu：原生集成测试跳过
        TestHost.Reset();
        var token = TestContext.Current.CancellationToken;
        var console = new FakeInstanceConsole();
        var events = new FakeEventBus();
        var storage = Path.Combine(_root.FullName, "storage");
        var runtime = new SchemaWebRuntime(storage, console, null, events, new FeatureSettings());
        runtime.Start();
        try
        {
            var capabilities = runtime.Capabilities();
            if (!capabilities.SchemaRuntime) return; // Windows 上原生 DLL 不可加载：条件跳过
            Assert.True(capabilities.NativeAvailable);
            Assert.Equal("0.1.0", capabilities.EngineVersion);
            Assert.Equal(NativeSchemaRuntime.PlatformName, capabilities.Platform);
            Assert.Equal("windows-x64", capabilities.Platform);
            Assert.Equal(128, capabilities.MaxLogBatch);
            Assert.Contains("yaml.exclude", capabilities.Features);
            Assert.Null(capabilities.Message);

            // 提取到数据目录的 DLL 必须与内嵌摘要一致，且不留临时文件。
            var runtimeDll = Path.Combine(storage, "runtime", "win-x64", "rolithax_schema.dll");
            Assert.True(File.Exists(runtimeDll));
            Assert.Equal(NativeSchemaRuntime.ExpectedWindowsSha256, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(runtimeDll))));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(runtimeDll)!, "*.tmp"));

            var alice = TestHost.AddUser("alice", resources: "server:1");
            var bob = TestHost.AddUser("bob");
            var server = CreateServer(1);
            console.Logs =
            [
                "Starting minecraft server version 1.21.1",
                "Done (0.512s)! For help, type \"help\"",
                "There are 2/20 players online: Alice, Bob",
            ];

            // ---- 导入 YAML 插件 ----
            var yamlZip = SchemaWebFixtures.BuildYamlPluginZip(_root.FullName);
            var installed = await runtime.ImportAsync(yamlZip, token);
            Assert.Equal("test.alpha", installed.Id);
            Assert.Equal("Alpha 面板", installed.Name);
            Assert.Equal("1.0.0", installed.Version);
            Assert.Equal("yaml", installed.Engine);
            Assert.Equal(3, installed.SdkVersion);
            Assert.Equal(["Tester"], installed.Authors);
            Assert.Equal("MIT", installed.License);
            Assert.Equal("https://example.com/alpha", installed.Homepage);
            Assert.Null(installed.Source);
            Assert.Equal("本地", installed.Revision);
            Assert.Equal(64, installed.Digest.Length);
            Assert.Equal("logo", installed.IconAssetId);
            Assert.Equal($"/api/plugin/mslx-plugin-rolithax/schema/web/media/{installed.Digest}/logo", installed.IconUrl);
            Assert.Equal(installed.Digest, runtime.Installed().Single().Digest);
            Assert.True(File.Exists(Path.Combine(storage, "packages", installed.Digest + ".zip")));

            // ---- 媒体解析（仅库中已安装 digest + 声明资产） ----
            var media = runtime.ResolveMedia(installed.Digest, "logo");
            Assert.NotNull(media);
            Assert.Equal("image/png", media!.Asset.MediaType);
            Assert.Equal(SchemaWebFixtures.Png, File.ReadAllBytes(media.Path));
            Assert.Null(runtime.ResolveMedia(installed.Digest, "missing"));
            Assert.Null(runtime.ResolveMedia(new string('0', 64), "logo"));
            Assert.Null(runtime.ResolveMedia(installed.Digest[..32], "logo"));

            // ---- 无绑定面板 = 内置 Paper（restore） ----
            var builtin = runtime.Panel(alice.Id, 1, token);
            Assert.True(builtin.Builtin);
            Assert.Null(builtin.Bound);
            Assert.Equal("rolithax.paper", builtin.Snapshot.GetProperty("pluginId").GetString());
            Assert.Empty(builtin.Preflight);
            Assert.Null(builtin.Compatibility);
            Assert.True(builtin.Runtime.Available);
            Assert.Equal("0.1.0", builtin.Runtime.EngineVersion);
            Assert.Equal(128, builtin.Runtime.MaxLogBatch);
            Assert.True(builtin.Snapshot.GetProperty("nodes").GetArrayLength() > 0);
            Assert.True(builtin.Snapshot.GetProperty("values").ValueKind == JsonValueKind.Object);

            // ---- 实例列表按资源权限过滤 ----
            var aliceInstances = runtime.Instances(alice.Id);
            Assert.Equal(1, Assert.Single(aliceInstances.Instances).Id);
            Assert.Equal("server", aliceInstances.Instances[0].Name);
            Assert.Empty(runtime.Instances(bob.Id).Instances);

            // ---- preflight（含 plugin/commands/actions/checks） ----
            var preflight = runtime.Preflight(alice.Id, 1, "test.alpha", installed.Digest, token);
            Assert.Equal("test.alpha", preflight.Plugin.Id);
            Assert.Equal("1.0.0", preflight.Plugin.Version);
            Assert.Equal(installed.Digest, preflight.Plugin.Digest);
            Assert.Equal("list", preflight.Commands["refresh-players"]);
            Assert.Equal("say hello {name}", preflight.Commands["greet"]);
            Assert.Equal("file", preflight.Actions["list-config"].GetProperty("kind").GetString());
            Assert.Equal("host-task", preflight.Actions["diagnostics"].GetProperty("kind").GetString());
            var check = Assert.Single(preflight.Checks);
            Assert.Equal("minecraftPlugin", check.Kind);
            Assert.Equal("TestPlugin", check.Id);
            Assert.Equal("1.0.0", check.Version);
            Assert.Equal("compatible", check.Status);
            Assert.Equal("1.0.0", check.Detected);
            Assert.Contains("TestPlugin", check.Label);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.Preflight(alice.Id, 1, "test.alpha", new string('0', 64), token)).Status);
            Assert.Equal(404, Assert.Throws<SchemaWebException>(() => runtime.Preflight(alice.Id, 1, "test.missing", null, token)).Status);

            // ---- 绑定前校验：不兼容 / 未知 / 未知授权 ----
            File.WriteAllBytes(Path.Combine(server.Base, "plugins", "TestPlugin.jar"), SchemaWebFixtures.BuildPluginJar("2.0.0"));
            Assert.Equal("incompatible", Assert.Single(runtime.Preflight(alice.Id, 1, "test.alpha", null, token).Checks).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.Bind(alice.Id, 1, "test.alpha", ["refresh-players"], false, token)).Status);
            File.WriteAllBytes(Path.Combine(server.Base, "plugins", "TestPlugin.jar"), SchemaWebFixtures.BuildPluginJar("1.0.0"));

            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.Bind(alice.Id, 1, "test.alpha", ["not-declared"], false, token)).Status);
            Assert.Equal(404, Assert.Throws<SchemaWebException>(() =>
                runtime.Bind(alice.Id, 1, "test.missing", [], false, token)).Status);

            var grants = new[] { "refresh-players", "greet", "list-config", "read-config", "write-config", "download-config" };
            var bound = runtime.Bind(alice.Id, 1, "test.alpha", grants, false, token);
            Assert.False(bound.Builtin);
            Assert.NotNull(bound.Bound);
            Assert.Equal("test.alpha", bound.Bound!.PluginId);
            Assert.Equal("Alpha 面板", bound.Bound.Name);
            Assert.Equal(installed.Digest, bound.Bound.Digest);
            Assert.Equal(grants, bound.Bound.Grants);
            Assert.Equal("list", bound.Bound.Commands["refresh-players"]);
            Assert.True(bound.Bound.Commands.ContainsKey("greet"));
            Assert.Equal("file", bound.Bound.Actions["list-config"].GetProperty("kind").GetString());
            Assert.True(bound.Bound.Actions.ContainsKey("diagnostics")); // actions 全量声明；未授权由 grants 决定
            Assert.Equal("compatible", Assert.Single(bound.Preflight).Status);
            Assert.Equal("已验证插件所需版本。", bound.Compatibility);
            var snapshot = bound.Snapshot;
            Assert.Equal("test.alpha", snapshot.GetProperty("pluginId").GetString());
            Assert.Equal("启动完成", Value(snapshot, "lifecycle")); // 绑定后按 GetLogs 回放
            var revision = PackageRevision(snapshot);
            Assert.Equal(1, revision);

            // 轮询返回同一绑定与状态。
            var polled = runtime.Panel(alice.Id, 1, token);
            Assert.False(polled.Builtin);
            Assert.Equal("启动完成", Value(polled.Snapshot, "lifecycle"));
            Assert.Equal("test.alpha", polled.Snapshot.GetProperty("pluginId").GetString());

            // ---- 命令两步确认 ----
            Assert.Equal("list", runtime.PrepareCommand(alice.Id, 1, "refresh-players", null, revision, token).Command);
            Assert.Equal("say hello Steve", runtime.PrepareCommand(alice.Id, 1, "greet", new() { ["name"] = "Steve" }, revision, token).Command);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "greet", new() { ["name"] = "bad name" }, revision, token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "greet", null, revision, token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "refresh-players", null, revision - 1, token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "refresh-players", null, null, token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "diagnostics", null, revision, token)).Status); // actions 不能被 command 解析
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(alice.Id, 1, "no-such-action", null, revision, token)).Status);

            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.Command(alice.Id, 1, "refresh-players", null, revision, "stop", token)).Status);
            Assert.Empty(console.Sent);
            var sent = runtime.Command(alice.Id, 1, "refresh-players", null, revision, "list", token);
            Assert.True(sent.Sent);
            Assert.Equal("list", sent.Command);
            Assert.Equal([(1U, "list", true)], console.Sent);
            console.Sent.Clear();
            Assert.Equal("say hello Alex", runtime.Command(alice.Id, 1, "greet", new() { ["name"] = "Alex" }, revision, "say hello Alex", token).Command);
            Assert.Equal([(1U, "say hello Alex", true)], console.Sent);
            console.Sent.Clear();
            console.SendResult = false;
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.Command(alice.Id, 1, "refresh-players", null, revision, "list", token)).Status);
            console.SendResult = true;

            // ---- 动作准备 ----
            var listAction = runtime.PrepareAction(alice.Id, 1, "list-config", revision, token);
            Assert.Equal("file", listAction["kind"]);
            Assert.Equal("list", listAction["operation"]);
            Assert.Equal("minecraft", listAction["root"]);
            Assert.Equal("", listAction["path"]);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareAction(alice.Id, 1, "diagnostics", revision, token)).Status); // 尚未授权 → 409
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareAction(alice.Id, 1, "list-config", revision - 1, token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareAction(alice.Id, 1, "refresh-players", revision, token)).Status); // 命令不能被 prepareAction 解析

            // ---- 文件动作：list / read / write / download（逐次 native prepareAction 校验） ----
            var listed = runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("list-config", revision, null, null, "", null, null, null, null), token);
            var listResult = Assert.IsType<SchemaWebFileListResult>(listed.Result);
            Assert.Contains(listResult.Entries, entry => entry.Name == "server.properties" && !entry.IsDirectory);
            Assert.Contains(listResult.Entries, entry => entry.Name == "plugins" && entry.IsDirectory);
            Assert.Equal("test.alpha", listed.Snapshot.GetProperty("pluginId").GetString());
            Assert.Equal("启动完成", Value(listed.Snapshot, "lifecycle"));
            Assert.Equal(revision, PackageRevision(listed.Snapshot));

            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("list-config", revision, "write", null, "x.txt", null, "x", null, null), token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("list-config", revision, "list", "instance", "", null, null, null, null), token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("write-config", revision - 1, "write", "minecraft", "x.txt", null, "x", null, null), token)).Status);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("diagnostics", revision, null, null, null, null, null, null, null), token)).Status);

            var readResult = Assert.IsType<SchemaWebReadResult>(runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("read-config", revision, "read", "minecraft", "server.properties", null, null, null, null), token).Result);
            Assert.Contains("server-port=25565", readResult.Content);
            Assert.Equal(400, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("read-config", revision, "read", "minecraft", "../server.properties", null, null, null, null), token)).Status);
            Assert.Equal(400, Assert.Throws<SchemaWebException>(() => runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("write-config", revision, "write", "minecraft", "/abs.txt", null, "x", null, null), token)).Status);

            var writeResult = runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("write-config", revision, "write", "minecraft", "written.txt", null, "hello from action", null, null), token);
            Assert.IsType<SchemaWebEmptyResult>(writeResult.Result);
            Assert.Equal("hello from action", File.ReadAllText(Path.Combine(server.Base, "written.txt")));
            Assert.Equal("hello from action", Assert.IsType<SchemaWebReadResult>(runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("read-config", revision, "read", "minecraft", "written.txt", null, null, null, null), token).Result).Content);
            var downloaded = Assert.IsType<SchemaWebDownloadResult>(runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("download-config", revision, "download", "minecraft", "written.txt", null, null, null, null), token).Result);
            Assert.Equal("written.txt", downloaded.Name);
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("hello from action")), downloaded.ContentBase64);
            Assert.Equal(Encoding.UTF8.GetByteCount("hello from action"), downloaded.Size);

            // ---- 宿主机任务：授权与任务、特性开关、Worker 不可用错误路径 ----
            var rebound = runtime.Bind(alice.Id, 1, "test.alpha", [.. grants, "diagnostics"], false, token);
            Assert.Contains("diagnostics", rebound.Bound!.Grants);
            var revoked = PackageRevision(rebound.Snapshot);
            Assert.Equal(1, revoked); // bind 重建全新原生会话：packageRevision 从 reload 后的 1 开始
            var taskAction = runtime.PrepareAction(alice.Id, 1, "diagnostics", revoked, token);
            Assert.Equal("host-task", taskAction["kind"]);
            Assert.Equal("server-status", taskAction["taskId"]);
            Assert.Equal(409, (await Assert.ThrowsAsync<SchemaWebException>(() =>
                runtime.HostTaskAsync(alice.Id, 1, "diagnostics", revoked, "other-task", token))).Status);
            Assert.Equal(409, (await Assert.ThrowsAsync<SchemaWebException>(() =>
                runtime.HostTaskAsync(alice.Id, 1, "list-config", revoked, null, token))).Status);
            Assert.Equal(403, (await Assert.ThrowsAsync<SchemaWebException>(() =>
                runtime.HostTaskAsync(alice.Id, 1, "diagnostics", revoked, "server-status", token))).Status); // hostTasks 默认关闭
            TestHost.PluginConfig.WriteConfigKey("enabledApis", JObject.FromObject(new
            {
                pairing = false, serverIcon = false, resourceInstall = false, hostTasks = true,
            }));
            Assert.Equal(503, (await Assert.ThrowsAsync<SchemaWebException>(() =>
                runtime.HostTaskAsync(alice.Id, 1, "diagnostics", revoked, "server-status", token))).Status); // 未配置 Worker

            // ---- gap / reset ----
            var gap = runtime.Gap(alice.Id, 1, token);
            Assert.True(Stale(gap.Snapshot));
            Assert.True(Stale(runtime.Panel(alice.Id, 1, token).Snapshot));
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.Reset(alice.Id, 1, revoked - 1, token)).Status);
            var reset = runtime.Reset(alice.Id, 1, revoked, token);
            Assert.False(Stale(reset.Snapshot));
            Assert.Equal("等待服务端日志", Value(reset.Snapshot, "lifecycle")); // reset 清空历史恢复 initial
            Assert.Equal(revoked + 1, PackageRevision(reset.Snapshot));
            Assert.Equal("test.alpha", reset.Snapshot.GetProperty("pluginId").GetString());
            var resetRevision = PackageRevision(reset.Snapshot);
            Assert.Equal("等待服务端日志", Value(runtime.Panel(alice.Id, 1, token).Snapshot, "lifecycle"));

            // ---- 实时日志：事件线程只入队，后台分发；>8192 B 触发 gap ----
            events.PublishLog(1, "Starting minecraft server version 1.21.1");
            events.PublishLog(1, "Done (1.2s)! For help, type \"help\"");
            await WaitUntil(() => Value(runtime.Panel(alice.Id, 1, token).Snapshot, "lifecycle") == "启动完成", token);
            Assert.False(Stale(runtime.Panel(alice.Id, 1, token).Snapshot));
            events.PublishLog(1, new string('x', 9000));
            await WaitUntil(() => Stale(runtime.Panel(alice.Id, 1, token).Snapshot), token);
            var cleared = runtime.Reset(alice.Id, 1, resetRevision, token);
            Assert.False(Stale(cleared.Snapshot));
            Assert.Equal(resetRevision + 1, PackageRevision(cleared.Snapshot));

            // ---- 未知版本：不带 acceptUnknown → 409；带上 → 绑定成功并提示 ----
            var jarPath = Path.Combine(server.Base, "plugins", "TestPlugin.jar");
            var backupJar = jarPath + ".bak";
            File.Move(jarPath, backupJar);
            var brokenJar = Path.Combine(server.Base, "plugins", "broken.jar");
            File.WriteAllBytes(brokenJar, [1, 2, 3, 4]);
            var unknownCheck = Assert.Single(runtime.Preflight(alice.Id, 1, "test.alpha", null, token).Checks);
            Assert.Equal("unknown", unknownCheck.Status);
            Assert.Null(unknownCheck.Detected);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.Bind(alice.Id, 1, "test.alpha", ["refresh-players"], false, token)).Status);
            var unknownBound = runtime.Bind(alice.Id, 1, "test.alpha", ["refresh-players"], true, token);
            Assert.NotNull(unknownBound.Bound);
            Assert.Equal("部分版本无法确认，已按你的选择启用。", unknownBound.Compatibility);
            Assert.Equal("unknown", Assert.Single(unknownBound.Preflight).Status);
            File.Delete(brokenJar);
            File.Move(backupJar, jarPath);

            // ---- reset 重新检查绑定：环境变为不兼容 → 回退内置并给出说明；恢复后可重新载入 ----
            File.WriteAllBytes(jarPath, SchemaWebFixtures.BuildPluginJar("2.0.0"));
            var fallback = runtime.Reset(alice.Id, 1, null, token);
            Assert.True(fallback.Builtin);
            Assert.Null(fallback.Bound);
            Assert.Equal("已绑定的插件版本要求未满足，当前使用内置 Schema。", fallback.Compatibility);
            Assert.Equal("incompatible", Assert.Single(fallback.Preflight).Status);
            File.WriteAllBytes(jarPath, SchemaWebFixtures.BuildPluginJar("1.0.0"));
            var recovered = runtime.Reset(alice.Id, 1, null, token);
            Assert.False(recovered.Builtin);
            Assert.NotNull(recovered.Bound);
            Assert.Equal("test.alpha", recovered.Snapshot.GetProperty("pluginId").GetString());
            Assert.Equal("等待服务端日志", Value(recovered.Snapshot, "lifecycle"));
            Assert.Equal("已验证插件所需版本。", recovered.Compatibility);

            // ---- 按 userId + instanceId 隔离；空授权合法但不可执行 ----
            var aliceUnbound = runtime.Unbind(alice.Id, 1, token);
            Assert.True(aliceUnbound.Builtin);
            Assert.Null(aliceUnbound.Bound);
            var bobBound = runtime.Bind(bob.Id, 1, "test.alpha", [], false, token);
            Assert.False(bobBound.Builtin);
            Assert.Empty(bobBound.Bound!.Grants);
            Assert.Equal("list", bobBound.Bound.Commands["refresh-players"]); // 全量声明，供前端按 grants 判定
            Assert.Equal("启动完成", Value(bobBound.Snapshot, "lifecycle"));
            var bobRevision = PackageRevision(bobBound.Snapshot);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() =>
                runtime.PrepareCommand(bob.Id, 1, "refresh-players", null, bobRevision, token)).Status); // 空 grants 不可执行
            Assert.True(runtime.Panel(alice.Id, 1, token).Builtin);
            var aliceAgain = runtime.Bind(alice.Id, 1, "test.alpha", ["refresh-players"], false, token);
            Assert.Equal("list", runtime.PrepareCommand(alice.Id, 1, "refresh-players", null, PackageRevision(aliceAgain.Snapshot), token).Command);
            runtime.Unbind(alice.Id, 1, token);
            Assert.False(runtime.Panel(bob.Id, 1, token).Builtin);
            Assert.True(runtime.Panel(alice.Id, 1, token).Builtin);

            // ---- 卸载移除所有绑定并让会话回退内置面板 ----
            Assert.True(runtime.Uninstall("test.alpha").Ok);
            Assert.Empty(runtime.Installed());
            Assert.True(runtime.Panel(bob.Id, 1, token).Builtin);
            Assert.Null(runtime.ResolveMedia(installed.Digest, "logo"));
            Assert.Equal(404, Assert.Throws<SchemaWebException>(() => runtime.Uninstall("test.alpha")).Status);
        }
        finally
        {
            runtime.Dispose();
        }
    }

    [Fact]
    public async Task NativeLuaPluginReceivesActionEventAndLiveLogs()
    {
        if (!OperatingSystem.IsWindows()) return;
        TestHost.Reset();
        var token = TestContext.Current.CancellationToken;
        var console = new FakeInstanceConsole();
        var events = new FakeEventBus();
        var runtime = new SchemaWebRuntime(Path.Combine(_root.FullName, "lua-storage"), console, null, events, new FeatureSettings());
        runtime.Start();
        try
        {
            if (!runtime.Capabilities().SchemaRuntime) return;
            var alice = TestHost.AddUser("alice", resources: "server:1");
            var server = CreateServer(1);

            var zip = SchemaWebFixtures.BuildLuaPluginZip(_root.FullName);
            var installed = await runtime.ImportAsync(zip, token);
            Assert.Equal("test.lua", installed.Id);
            Assert.Equal("lua", installed.Engine);
            Assert.Empty(runtime.Preflight(alice.Id, 1, "test.lua", installed.Digest, token).Checks);
            var bound = runtime.Bind(alice.Id, 1, "test.lua", ["refresh", "list-config"], false, token);
            Assert.Equal("init", Value(bound.Snapshot, "lifecycle"));
            Assert.Equal("", Value(bound.Snapshot, "action"));
            var revision = PackageRevision(bound.Snapshot);

            Assert.Equal("list", runtime.PrepareCommand(alice.Id, 1, "refresh", null, revision, token).Command);
            Assert.True(runtime.Command(alice.Id, 1, "refresh", null, revision, "list", token).Sent);
            Assert.IsType<SchemaWebFileListResult>(runtime.FileAction(alice.Id, 1,
                new SchemaWebFileActionRequest("list-config", revision, null, null, "", null, null, null, null), token).Result);

            var after = runtime.Panel(alice.Id, 1, token).Snapshot;
            Assert.Equal("list-config:completed", Value(after, "action")); // native event(action) 驱动 on_action
            events.PublishLog(1, "Done (0.25s)! For help, type \"help\"");
            await WaitUntil(() => Value(runtime.Panel(alice.Id, 1, token).Snapshot, "lifecycle") == "running", token);

            // 未绑定用户仍看到内置面板（按用户隔离）；Lua 动作仅授权后才可执行。
            var bob = TestHost.AddUser("bob");
            Assert.True(runtime.Panel(bob.Id, 1, token).Builtin);
            var narrow = runtime.Bind(bob.Id, 1, "test.lua", ["refresh"], false, token);
            Assert.Equal(409, Assert.Throws<SchemaWebException>(() => runtime.PrepareAction(bob.Id, 1, "list-config",
                PackageRevision(narrow.Snapshot), token)).Status);
            _ = server;
        }
        finally
        {
            runtime.Dispose();
        }
    }

    private static async Task WaitUntil(Func<bool> condition, CancellationToken cancellationToken, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return;
            await Task.Delay(25, cancellationToken);
        }
        Assert.True(condition(), "条件在超时前未满足");
    }

    private static string Value(JsonElement snapshot, string field) =>
        snapshot.GetProperty("values").TryGetProperty(field, out var value) ? value.GetString() ?? "" : "";

    private static long PackageRevision(JsonElement snapshot) => snapshot.GetProperty("packageRevision").GetInt64();

    private static bool Stale(JsonElement snapshot) => snapshot.GetProperty("stale").GetBoolean();

    private McServerInfo.ServerInfo CreateServer(int id)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root.FullName, "instance-" + id)).FullName;
        Directory.CreateDirectory(Path.Combine(directory, "plugins"));
        Directory.CreateDirectory(Path.Combine(directory, "mods"));
        File.WriteAllText(Path.Combine(directory, "server.properties"), "server-port=25565\nmotd=Hello\n");
        File.WriteAllBytes(Path.Combine(directory, "plugins", "TestPlugin.jar"), SchemaWebFixtures.BuildPluginJar("1.0.0"));
        var server = new McServerInfo.ServerInfo
        {
            ID = id, Name = "server", Base = directory, Java = "java", Core = "paper.jar", Args = "java -jar paper.jar",
        };
        TestHost.Servers.Add(server);
        return server;
    }

    public void Dispose() => _root.Delete(recursive: true);
}

internal sealed class FakeInstanceConsole : IInstanceConsoleService
{
    public List<string> Logs { get; set; } = new();
    public List<(uint InstanceId, string Command, bool Repeat)> Sent { get; } = new();
    public bool SendResult { get; set; } = true;

    public bool SendCommand(uint instanceId, string command, bool repeatCommandToLog = false)
    {
        Sent.Add((instanceId, command, repeatCommandToLog));
        return SendResult;
    }

    public List<string> GetLogs(uint instanceId) => [.. Logs];
    public bool SendPtyInput(uint instanceId, string data) => false;
    public bool SendPtyInput(uint instanceId, byte[] data) => false;
    public bool ResizePty(uint instanceId, int cols, int rows) => false;
    public bool IsServerPtyMode(uint instanceId) => false;
    public List<string> GetPtyHistory(uint instanceId) => [];
}

/// <summary>可发布日志事件的最小事件总线替身（其余事件占位）。</summary>
internal sealed class FakeEventBus : IMSLXEvents
{
    public event EventHandler<ServerLogEventArgs>? OnServerLogReceived;
    public event EventHandler<BackupStartingEventArgs>? OnBackupStarting { add { } remove { } }
    public event EventHandler<BackupCompletedEventArgs>? OnBackupCompleted { add { } remove { } }
    public event EventHandler<BackupFailedEventArgs>? OnBackupFailed { add { } remove { } }
    public event EventHandler<BackupDeletedEventArgs>? OnBackupDeleted { add { } remove { } }
    public event EventHandler<ServerStartingEventArgs>? OnServerStarting { add { } remove { } }
    public event EventHandler<ServerStartedEventArgs>? OnServerStarted { add { } remove { } }
    public event EventHandler<ServerStoppingEventArgs>? OnServerStopping { add { } remove { } }
    public event EventHandler<ServerStoppedEventArgs>? OnServerStopped { add { } remove { } }
    public event EventHandler<ServerCrashedEventArgs>? OnServerCrashed { add { } remove { } }
    public event EventHandler<ServerCommandExecutingEventArgs>? OnServerCommandExecuting { add { } remove { } }
    public event EventHandler<TaskExecutingEventArgs>? OnTaskExecuting { add { } remove { } }
    public event EventHandler<TaskExecutedEventArgs>? OnTaskExecuted { add { } remove { } }
    public event EventHandler<FrpStartingEventArgs>? OnFrpStarting { add { } remove { } }
    public event EventHandler<FrpStartedEventArgs>? OnFrpStarted { add { } remove { } }
    public event EventHandler<FrpStoppingEventArgs>? OnFrpStopping { add { } remove { } }
    public event EventHandler<FrpStoppedEventArgs>? OnFrpStopped { add { } remove { } }
    public event EventHandler<FrpLogEventArgs>? OnFrpLogReceived { add { } remove { } }

    public void PublishLog(uint instanceId, string line) =>
        OnServerLogReceived?.Invoke(this, new ServerLogEventArgs { InstanceId = instanceId, LogLine = line });

    public void PublishBackupStarting(BackupStartingEventArgs e) { }
    public void PublishBackupCompleted(BackupCompletedEventArgs e) { }
    public void PublishBackupFailed(BackupFailedEventArgs e) { }
    public void PublishBackupDeleted(BackupDeletedEventArgs e) { }
    public void PublishServerStarting(ServerStartingEventArgs e) { }
    public void PublishServerStarted(ServerStartedEventArgs e) { }
    public void PublishServerStopping(ServerStoppingEventArgs e) { }
    public void PublishServerStopped(ServerStoppedEventArgs e) { }
    public void PublishServerCrashed(ServerCrashedEventArgs e) { }
    public void PublishServerLogReceived(ServerLogEventArgs e) => OnServerLogReceived?.Invoke(this, e);
    public void PublishServerCommandExecuting(ServerCommandExecutingEventArgs e) { }
    public void PublishTaskExecuting(TaskExecutingEventArgs e) { }
    public void PublishTaskExecuted(TaskExecutedEventArgs e) { }
    public void PublishFrpStarting(FrpStartingEventArgs e) { }
    public void PublishFrpStarted(FrpStartedEventArgs e) { }
    public void PublishFrpStopping(FrpStoppingEventArgs e) { }
    public void PublishFrpStopped(FrpStoppedEventArgs e) { }
    public void PublishFrpLogReceived(FrpLogEventArgs e) { }
    public void UnregisterPlugin(Assembly pluginAssembly) { }
}
