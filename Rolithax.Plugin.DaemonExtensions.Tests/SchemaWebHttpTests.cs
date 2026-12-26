using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Schema;
using Rolithax.Plugin.DaemonExtensions.Tests;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>端点层 HTTP 测试：信封、鉴权/admin、实例资源权限、multipart 导入、媒体降权令牌与端到端流程。</summary>
public sealed class SchemaWebHttpTests : IDisposable
{
    private const string Prefix = "/api/plugin/mslx-plugin-rolithax/schema/web";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("rolithax-schema-web-http-");

    [Fact]
    public async Task AuthorizationAdminImportAndInstancePermissionsAreEnforced()
    {
        TestHost.Reset();
        var admin = TestHost.AddUser("admin", "admin");
        var alice = TestHost.AddUser("alice", "user", "server:1");
        var bob = TestHost.AddUser("bob");
        TestHost.Servers.Add(Server(1));
        TestHost.Servers.Add(Server(2));
        var harness = await StartAsync("basic");
        try
        {
            var client = harness.Client;
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Prefix + "/capabilities")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Prefix + "/instances")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Prefix + "/media/" + new string('a', 64) + "/logo")).StatusCode);

            Use(client, alice);
            var capabilities = await GetJsonAsync(client, Prefix + "/capabilities");
            Assert.Equal(200, capabilities.GetProperty("code").GetInt32());
            Assert.Equal("ok", capabilities.GetProperty("message").GetString());
            var data = capabilities.GetProperty("data");
            Assert.True(data.TryGetProperty("schemaRuntime", out _));
            Assert.Equal(128, data.GetProperty("maxLogBatch").GetInt32());
            Assert.True(data.TryGetProperty("platform", out _));
            Assert.True(data.TryGetProperty("features", out _));
            Assert.True(data.TryGetProperty("nativeAvailable", out _));
            var native = data.GetProperty("schemaRuntime").GetBoolean();
            Assert.Equal(native ? "0.1.0" : null, data.GetProperty("engineVersion").GetString());
            Assert.Equal(native, data.GetProperty("nativeAvailable").GetBoolean());
            if (!native)
            {
                Assert.False(string.IsNullOrWhiteSpace(data.GetProperty("message").GetString()));
                Assert.Equal(0, data.GetProperty("features").GetArrayLength());
            }

            // 降权令牌：普通端点 403；媒体端点后面单独测。
            AddHeader(client, "X-Test-Scope", "media");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/capabilities")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/instances")).StatusCode);
            RemoveHeader(client, "X-Test-Scope");
            AddHeader(client, "X-Test-Scope", "download");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/instances/1/panel")).StatusCode);
            RemoveHeader(client, "X-Test-Scope");

            // 实例列表按当前用户资源权限过滤；实例接口逐次校验 server:{id}。
            var aliceInstances = (await GetJsonAsync(client, Prefix + "/instances")).GetProperty("data").GetProperty("instances");
            Assert.Equal(1, aliceInstances.GetArrayLength());
            Assert.Equal(1, aliceInstances[0].GetProperty("id").GetInt32());
            Assert.Equal("server-1", aliceInstances[0].GetProperty("name").GetString());
            Assert.Equal("paper.jar", aliceInstances[0].GetProperty("core").GetString());
            Assert.False(aliceInstances[0].GetProperty("running").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/instances/2/panel")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Prefix + "/instances/22/preflight", new
            {
                pluginId = "x",
            })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Prefix + "/instances/0/panel")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Prefix + "/instances/abc/panel")).StatusCode);
            var alicePanel = await client.GetAsync(Prefix + "/instances/1/panel");
            if (native)
            {
                Assert.Equal(HttpStatusCode.OK, alicePanel.StatusCode);
                var body = await ReadJsonAsync(alicePanel);
                Assert.Equal(200, body.GetProperty("code").GetInt32());
                Assert.True(body.GetProperty("data").GetProperty("builtin").GetBoolean());
                Assert.Equal(JsonValueKind.Null, body.GetProperty("data").GetProperty("bound").ValueKind);
                Assert.True(body.GetProperty("data").GetProperty("runtime").GetProperty("available").GetBoolean());
            }
            else
            {
                Assert.Equal(HttpStatusCode.NotImplemented, alicePanel.StatusCode);
                var body = await ReadJsonAsync(alicePanel);
                Assert.Equal(501, body.GetProperty("code").GetInt32());
                Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
            }

            Use(client, bob);
            Assert.Equal(0, (await GetJsonAsync(client, Prefix + "/instances")).GetProperty("data").GetProperty("instances").GetArrayLength());
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/instances/1/panel")).StatusCode);

            Use(client, admin);
            var adminInstances = (await GetJsonAsync(client, Prefix + "/instances")).GetProperty("data").GetProperty("instances");
            Assert.Equal(2, adminInstances.GetArrayLength());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Prefix + "/instances/99/panel")).StatusCode);
            var adminPanel = await client.GetAsync(Prefix + "/instances/2/panel");
            Assert.True(adminPanel.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotImplemented);

            // admin-only 变更：普通用户一律 403；管理员到达处理器。
            Use(client, alice);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(Prefix + "/sources", new { sources = new[] { "https://github.com/a/b" } })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Prefix + "/install", new { source = "https://github.com/a/b", id = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(Prefix + "/installed/x")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(Prefix + "/import", new ByteArrayContent([1, 2, 3]))).StatusCode);

            Use(client, admin);
            var putSources = await client.PutAsJsonAsync(Prefix + "/sources",
                new { sources = new[] { "https://github.com/WLudy1012/rolithax-schema-plugins", "https://github.com/a/b/", "https://github.com/WLudy1012/rolithax-schema-plugins" } });
            Assert.Equal(HttpStatusCode.OK, putSources.StatusCode);
            var sourcesBody = await ReadJsonAsync(putSources);
            Assert.Equal(200, sourcesBody.GetProperty("code").GetInt32());
            Assert.Equal(["https://github.com/WLudy1012/rolithax-schema-plugins", "https://github.com/a/b"],
                sourcesBody.GetProperty("data").GetProperty("sources").EnumerateArray().Select(item => item.GetString()!).ToArray());
            Assert.True(File.Exists(Path.Combine(harness.Storage, "sources.json")));
            var badSources = await client.PutAsJsonAsync(Prefix + "/sources", new { sources = new[] { "http://github.com/a/b" } });
            Assert.Equal(HttpStatusCode.BadRequest, badSources.StatusCode);
            Assert.Equal(400, (await ReadJsonAsync(badSources)).GetProperty("code").GetInt32());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Prefix + "/sources", new { })).StatusCode);
            // 空源列表允许保存（之后 catalog 无默认源应 400）。
            var emptySources = await client.PutAsJsonAsync(Prefix + "/sources", new { sources = Array.Empty<string>() });
            Assert.Equal(HttpStatusCode.OK, emptySources.StatusCode);
            Assert.Equal(0, (await ReadJsonAsync(emptySources)).GetProperty("data").GetProperty("sources").GetArrayLength());
            var noSourceCatalog = await client.GetAsync(Prefix + "/catalog");
            Assert.Equal(HttpStatusCode.BadRequest, noSourceCatalog.StatusCode);
            Assert.Equal(400, (await ReadJsonAsync(noSourceCatalog)).GetProperty("code").GetInt32());

            Use(client, alice);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Prefix + "/sources")).StatusCode);

            Use(client, admin);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Prefix + "/install", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(Prefix + "/installed/not-installed")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(Prefix + "/import", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

            // 标准 multipart 但缺少 file 字段 → 400 可读消息（不能因错误字段崩溃）。
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("hello"), "notfile", "x.txt");
            var missingFile = await client.PostAsync(Prefix + "/import", form);
            Assert.Equal(HttpStatusCode.BadRequest, missingFile.StatusCode);
            var missingFileBody = await ReadJsonAsync(missingFile);
            Assert.Equal(400, missingFileBody.GetProperty("code").GetInt32());
            Assert.Contains("file", missingFileBody.GetProperty("message").GetString());

            using var duplicate = new MultipartFormDataContent();
            duplicate.Add(new ByteArrayContent([1]), "file", "one.zip");
            duplicate.Add(new ByteArrayContent([2]), "file", "two.zip");
            using var duplicateResponse = await client.PostAsync(Prefix + "/import", duplicate);
            Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);
            var duplicateBody = await ReadJsonAsync(duplicateResponse);
            Assert.Contains("只允许一个", duplicateBody.GetProperty("message").GetString());
            Assert.Empty(Directory.GetFiles(Path.Combine(_root.FullName, "basic", "imports")));

            // 媒体资源不存在（带降权凭据也走同一信封）。
            AddHeader(client, "X-Test-Scope", "media");
            var missingMedia = await client.GetAsync(Prefix + "/media/" + new string('a', 64) + "/logo");
            Assert.Equal(HttpStatusCode.NotFound, missingMedia.StatusCode);
            var missingMediaBody = await ReadJsonAsync(missingMedia);
            Assert.Equal(404, missingMediaBody.GetProperty("code").GetInt32());
            RemoveHeader(client, "X-Test-Scope");
        }
        finally
        {
            await StopAsync(harness);
        }
    }

    [Fact]
    public async Task EndToEndImportBindCommandFileMediaAndUninstallOverHttp()
    {
        TestHost.Reset();
        var admin = TestHost.AddUser("admin", "admin");
        var alice = TestHost.AddUser("alice", "user", "server:1");
        var instanceDirectory = Path.Combine(_root.FullName, "instance-1");
        Directory.CreateDirectory(Path.Combine(instanceDirectory, "plugins"));
        Directory.CreateDirectory(Path.Combine(instanceDirectory, "mods"));
        File.WriteAllText(Path.Combine(instanceDirectory, "server.properties"), "server-port=25565\nmotd=Hello\n");
        File.WriteAllBytes(Path.Combine(instanceDirectory, "plugins", "TestPlugin.jar"), SchemaWebFixtures.BuildPluginJar("1.0.0"));
        TestHost.Servers.Add(new McServerInfo.ServerInfo
        {
            ID = 1, Name = "server-1", Base = instanceDirectory, Java = "java", Core = "paper.jar", Args = "java -jar paper.jar",
        });
        var harness = await StartAsync("e2e");
        try
        {
            if (!harness.Runtime.Capabilities().SchemaRuntime) return; // 非 Windows / DLL 不可加载：端到端仅在原生可用时运行
            var client = harness.Client;
            harness.Console.Logs =
            [
                "Starting minecraft server version 1.21.1",
                "Done (0.512s)! For help, type \"help\"",
            ];

            // ---- admin multipart 导入 ----
            Use(client, admin);
            var zip = SchemaWebFixtures.BuildYamlPluginZip(_root.FullName);
            string digest;
            using (var form = new MultipartFormDataContent())
            {
                await using var file = File.OpenRead(zip);
                var content = new StreamContent(file);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                content.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse("form-data; name=\"file\"; filename=\"alpha.zip\"");
                form.Add(content);
                form.Add(new StringContent("test"), "description");
                var response = await client.PostAsync(Prefix + "/import", form);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await ReadJsonAsync(response);
                Assert.Equal(200, body.GetProperty("code").GetInt32());
                var installed = body.GetProperty("data").GetProperty("installed");
                Assert.Equal("test.alpha", installed.GetProperty("id").GetString());
                Assert.Equal("1.0.0", installed.GetProperty("version").GetString());
                Assert.Equal("yaml", installed.GetProperty("engine").GetString());
                Assert.Equal(3, installed.GetProperty("sdkVersion").GetInt32());
                Assert.Equal("logo", installed.GetProperty("iconAssetId").GetString());
                digest = installed.GetProperty("digest").GetString()!;
                Assert.Equal(64, digest.Length);
                Assert.Equal(Prefix + "/media/" + digest + "/logo", installed.GetProperty("iconUrl").GetString());
                Assert.Equal(JsonValueKind.Null, installed.GetProperty("source").ValueKind);
                Assert.Equal("本地", installed.GetProperty("revision").GetString());
            }

            // 非法 ZIP → 422 可读消息；不落库。
            using (var bad = new MultipartFormDataContent())
            {
                bad.Add(new ByteArrayContent([1, 2, 3, 4]), "file", "bad.zip");
                var response = await client.PostAsync(Prefix + "/import", bad);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
                var body = await ReadJsonAsync(response);
                Assert.Equal(422, body.GetProperty("code").GetInt32());
                Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
            }

            // ---- 普通用户：已安装/预检/绑定 ----
            Use(client, alice);
            var installedList = (await GetJsonAsync(client, Prefix + "/installed")).GetProperty("data").GetProperty("installed");
            Assert.Equal(1, installedList.GetArrayLength());
            Assert.Equal("test.alpha", installedList[0].GetProperty("id").GetString());

            var preflight = await PostJsonAsync(client, Prefix + "/instances/1/preflight", new { pluginId = "test.alpha", digest });
            Assert.Equal(HttpStatusCode.OK, preflight.Status);
            var preflightData = preflight.Body.GetProperty("data");
            Assert.Equal("test.alpha", preflightData.GetProperty("plugin").GetProperty("id").GetString());
            Assert.Equal(digest, preflightData.GetProperty("plugin").GetProperty("digest").GetString());
            Assert.Equal("list", preflightData.GetProperty("commands").GetProperty("refresh-players").GetString());
            Assert.Equal("host-task", preflightData.GetProperty("actions").GetProperty("diagnostics").GetProperty("kind").GetString());
            Assert.Equal("compatible", preflightData.GetProperty("checks")[0].GetProperty("status").GetString());

            var grants = new[] { "refresh-players", "greet", "list-config", "read-config", "write-config", "download-config" };
            var bind = await PostJsonAsync(client, Prefix + "/instances/1/bind", new { pluginId = "test.alpha", grants, acceptUnknown = false });
            Assert.Equal(HttpStatusCode.OK, bind.Status);
            var panel = bind.Body.GetProperty("data");
            Assert.False(panel.GetProperty("builtin").GetBoolean());
            Assert.Equal("test.alpha", panel.GetProperty("bound").GetProperty("pluginId").GetString());
            Assert.Equal(grants, panel.GetProperty("bound").GetProperty("grants").EnumerateArray().Select(item => item.GetString()).ToArray());
            Assert.Equal("list", panel.GetProperty("bound").GetProperty("commands").GetProperty("refresh-players").GetString());
            Assert.True(panel.GetProperty("bound").GetProperty("actions").TryGetProperty("diagnostics", out _));
            Assert.Equal("启动完成", panel.GetProperty("snapshot").GetProperty("values").GetProperty("lifecycle").GetString()); // GetLogs 回放
            var revision = panel.GetProperty("snapshot").GetProperty("packageRevision").GetInt64();

            var polled = await GetJsonAsync(client, Prefix + "/instances/1/panel");
            Assert.Equal("test.alpha", polled.GetProperty("data").GetProperty("snapshot").GetProperty("pluginId").GetString());

            // ---- 两步命令 ----
            var prepared = await PostJsonAsync(client, Prefix + "/instances/1/prepare-command", new { actionId = "refresh-players", arguments = new { }, expectedRevision = revision });
            Assert.Equal(HttpStatusCode.OK, prepared.Status);
            Assert.Equal("list", prepared.Body.GetProperty("data").GetProperty("command").GetString());
            var wrongConfirm = await PostJsonAsync(client, Prefix + "/instances/1/command", new
            {
                actionId = "refresh-players", arguments = new { }, expectedRevision = revision, confirmedCommand = "stop",
            });
            Assert.Equal(HttpStatusCode.Conflict, wrongConfirm.Status);
            Assert.Equal(409, wrongConfirm.Body.GetProperty("code").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(wrongConfirm.Body.GetProperty("message").GetString()));
            Assert.Empty(harness.Console.Sent);
            var command = await PostJsonAsync(client, Prefix + "/instances/1/command", new
            {
                actionId = "refresh-players", arguments = new { }, expectedRevision = revision, confirmedCommand = "list",
            });
            Assert.Equal(HttpStatusCode.OK, command.Status);
            Assert.True(command.Body.GetProperty("data").GetProperty("sent").GetBoolean());
            Assert.Equal("list", command.Body.GetProperty("data").GetProperty("command").GetString());
            Assert.Equal([(1U, "list", true)], harness.Console.Sent);

            var staleConfirm = await PostJsonAsync(client, Prefix + "/instances/1/command", new
            {
                actionId = "refresh-players", arguments = new { }, expectedRevision = revision - 1, confirmedCommand = "list",
            });
            Assert.Equal(HttpStatusCode.Conflict, staleConfirm.Status);

            // ---- 动作 prepare / file ----
            var actionPrepared = await PostJsonAsync(client, Prefix + "/instances/1/actions/prepare", new { actionId = "list-config", expectedRevision = revision });
            Assert.Equal(HttpStatusCode.OK, actionPrepared.Status);
            var descriptor = actionPrepared.Body.GetProperty("data");
            Assert.Equal("file", descriptor.GetProperty("kind").GetString());
            Assert.Equal("list", descriptor.GetProperty("operation").GetString());
            Assert.Equal("minecraft", descriptor.GetProperty("root").GetString());
            Assert.Equal("", descriptor.GetProperty("path").GetString());

            var listed = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "list-config", expectedRevision = revision, operation = "list", root = "minecraft", path = "",
            });
            Assert.Equal(HttpStatusCode.OK, listed.Status);
            var listedData = listed.Body.GetProperty("data");
            Assert.Equal("test.alpha", listedData.GetProperty("snapshot").GetProperty("pluginId").GetString());
            var entries = listedData.GetProperty("result").GetProperty("entries").EnumerateArray().ToArray();
            Assert.Contains(entries, entry => entry.GetProperty("name").GetString() == "server.properties" && !entry.GetProperty("isDirectory").GetBoolean());
            Assert.Contains(entries, entry => entry.GetProperty("name").GetString() == "plugins" && entry.GetProperty("isDirectory").GetBoolean());

            var written = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "write-config", expectedRevision = revision, operation = "write", root = "minecraft",
                path = "web-written.txt", content = "来自 Web 的写入",
            });
            Assert.Equal(HttpStatusCode.OK, written.Status);
            Assert.Equal("来自 Web 的写入", File.ReadAllText(Path.Combine(instanceDirectory, "web-written.txt")));
            Assert.Equal(JsonValueKind.Object, written.Body.GetProperty("data").GetProperty("result").ValueKind);

            // 文件写入/上传的 JSON 请求体上限必须覆盖 256 KiB 内容（文本转义最坏约 1.5 MiB、base64 约 350 KiB），
            // 不能落回普通 JSON 端点的 64 KiB 上限。分别覆盖文本 write 与二进制 contentBase64 写入。
            var largeText = new string('A', 200 * 1024);
            var largeTextWrite = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "write-config", expectedRevision = revision, operation = "write", root = "minecraft",
                path = "web-large-text.txt", content = largeText,
            });
            Assert.Equal(HttpStatusCode.OK, largeTextWrite.Status);
            Assert.Equal(largeText, File.ReadAllText(Path.Combine(instanceDirectory, "web-large-text.txt")));

            var largeBytes = new byte[100 * 1024];
            for (var i = 0; i < largeBytes.Length; i++) largeBytes[i] = (byte)(i % 251);
            var largeBinary = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "write-config", expectedRevision = revision, operation = "write", root = "minecraft",
                path = "web-large-binary.bin", contentBase64 = Convert.ToBase64String(largeBytes),
            });
            Assert.Equal(HttpStatusCode.OK, largeBinary.Status);
            Assert.Equal(largeBytes, File.ReadAllBytes(Path.Combine(instanceDirectory, "web-large-binary.bin")));

            var read = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "read-config", expectedRevision = revision, operation = "read", root = "minecraft", path = "web-written.txt",
            });
            Assert.Equal("来自 Web 的写入", read.Body.GetProperty("data").GetProperty("result").GetProperty("content").GetString());

            var traversal = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "read-config", expectedRevision = revision, operation = "read", root = "minecraft", path = "../outside.txt",
            });
            Assert.Equal(HttpStatusCode.BadRequest, traversal.Status);
            Assert.Equal(400, traversal.Body.GetProperty("code").GetInt32());

            var wrongRoot = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "read-config", expectedRevision = revision, operation = "read", root = "instance", path = "server.properties",
            });
            Assert.Equal(HttpStatusCode.Conflict, wrongRoot.Status);

            var download = await PostJsonAsync(client, Prefix + "/instances/1/actions/file", new
            {
                actionId = "download-config", expectedRevision = revision, operation = "download", root = "minecraft", path = "web-written.txt",
            });
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("来自 Web 的写入")),
                download.Body.GetProperty("data").GetProperty("result").GetProperty("contentBase64").GetString());
            Assert.Equal("web-written.txt", download.Body.GetProperty("data").GetProperty("result").GetProperty("name").GetString());

            // ---- 媒体：media/download 降权令牌均可，内容与类型来自包内声明资产 ----
            var mediaPath = Prefix + "/media/" + digest + "/logo";
            AddHeader(client, "X-Test-Scope", "media");
            var media = await client.GetAsync(mediaPath);
            Assert.Equal(HttpStatusCode.OK, media.StatusCode);
            Assert.Equal("image/png", media.Content.Headers.ContentType?.MediaType);
            Assert.Equal(SchemaWebFixtures.Png, await media.Content.ReadAsByteArrayAsync());
            var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, mediaPath));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(SchemaWebFixtures.Png.Length, head.Content.Headers.ContentLength);
            // 降权令牌仍不能访问普通接口。
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Prefix + "/instances/1/panel")).StatusCode);
            RemoveHeader(client, "X-Test-Scope");
            AddHeader(client, "X-Test-Scope", "download");
            var videoScope = await client.GetAsync(mediaPath);
            Assert.Equal(HttpStatusCode.OK, videoScope.StatusCode);
            RemoveHeader(client, "X-Test-Scope");
            var unknownAsset = await client.GetAsync(Prefix + "/media/" + digest + "/unknown");
            Assert.Equal(HttpStatusCode.NotFound, unknownAsset.StatusCode);
            var unknownDigest = await client.GetAsync(Prefix + "/media/" + new string('b', 64) + "/logo");
            Assert.Equal(HttpStatusCode.NotFound, unknownDigest.StatusCode);

            // ---- 宿主机任务：特性开关 + Worker 不可用（无 workerLink）错误路径 ----
            var rebind = await PostJsonAsync(client, Prefix + "/instances/1/bind", new
            {
                pluginId = "test.alpha", grants = grants.Append("diagnostics").ToArray(), acceptUnknown = false,
            });
            Assert.Equal(HttpStatusCode.OK, rebind.Status);
            var rev2 = rebind.Body.GetProperty("data").GetProperty("snapshot").GetProperty("packageRevision").GetInt64();
            var hostDisabled = await PostJsonAsync(client, Prefix + "/instances/1/actions/host-task", new
            {
                actionId = "diagnostics", expectedRevision = rev2, taskId = "server-status",
            });
            Assert.Equal(HttpStatusCode.Forbidden, hostDisabled.Status);
            Assert.Contains("hostTasks", hostDisabled.Body.GetProperty("message").GetString());
            TestHost.PluginConfig.WriteConfigKey("enabledApis", Newtonsoft.Json.Linq.JObject.FromObject(new
            {
                pairing = false, serverIcon = false, resourceInstall = false, hostTasks = true,
            }));
            var workerMissing = await PostJsonAsync(client, Prefix + "/instances/1/actions/host-task", new
            {
                actionId = "diagnostics", expectedRevision = rev2, taskId = "server-status",
            });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, workerMissing.Status);
            Assert.Equal(503, workerMissing.Body.GetProperty("code").GetInt32());
            var taskMismatch = await PostJsonAsync(client, Prefix + "/instances/1/actions/host-task", new
            {
                actionId = "diagnostics", expectedRevision = rev2, taskId = "other-task",
            });
            Assert.Equal(HttpStatusCode.Conflict, taskMismatch.Status);

            // ---- gap / reset ----
            var gap = await PostJsonAsync(client, Prefix + "/instances/1/gap", new { });
            Assert.True(gap.Body.GetProperty("data").GetProperty("snapshot").GetProperty("stale").GetBoolean());
            var resetStale = await PostJsonAsync(client, Prefix + "/instances/1/reset", new { expectedRevision = rev2 - 1 });
            Assert.Equal(HttpStatusCode.Conflict, resetStale.Status);
            var reset = await PostJsonAsync(client, Prefix + "/instances/1/reset", new { expectedRevision = rev2 });
            Assert.Equal(HttpStatusCode.OK, reset.Status);
            var resetData = reset.Body.GetProperty("data");
            Assert.False(resetData.GetProperty("snapshot").GetProperty("stale").GetBoolean());
            Assert.Equal(rev2 + 1, resetData.GetProperty("snapshot").GetProperty("packageRevision").GetInt64());
            Assert.Equal("等待服务端日志", resetData.GetProperty("snapshot").GetProperty("values").GetProperty("lifecycle").GetString());

            // ---- unbind → 内置面板 ----
            var unbound = await PostJsonAsync(client, Prefix + "/instances/1/unbind", new { });
            Assert.Equal(HttpStatusCode.OK, unbound.Status);
            Assert.True(unbound.Body.GetProperty("data").GetProperty("builtin").GetBoolean());
            Assert.Equal(JsonValueKind.Null, unbound.Body.GetProperty("data").GetProperty("bound").ValueKind);

            // ---- 管理员卸载：移除绑定，普通用户会话回退内置面板 ----
            Use(client, admin);
            var uninstall = await client.DeleteAsync(Prefix + "/installed/test.alpha");
            Assert.Equal(HttpStatusCode.OK, uninstall.StatusCode);
            Assert.True((await ReadJsonAsync(uninstall)).GetProperty("data").GetProperty("ok").GetBoolean());
            Use(client, alice);
            Assert.Equal(0, (await GetJsonAsync(client, Prefix + "/installed")).GetProperty("data").GetProperty("installed").GetArrayLength());
            var afterUninstall = await GetJsonAsync(client, Prefix + "/instances/1/panel");
            Assert.True(afterUninstall.GetProperty("data").GetProperty("builtin").GetBoolean());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Prefix + "/media/" + digest + "/logo")).StatusCode);
        }
        finally
        {
            await StopAsync(harness);
        }
    }

    // ------------------------------------------------------------------ 测试基础设施

    private sealed record Harness(WebApplication App, SchemaWebRuntime Runtime, HttpClient Client, FakeInstanceConsole Console, string Storage);

    private async Task<Harness> StartAsync(string storageName)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var storage = Path.Combine(_root.FullName, storageName);
        var console = new FakeInstanceConsole();
        var runtime = new SchemaWebRuntime(storage, console, null, new FakeEventBus(), new FeatureSettings());
        runtime.Start();
        var api = app.MapGroup(RolithaxPlugin.ApiPrefix);
        SchemaWebEndpoints.Map(api.MapGroup("/schema/web"), runtime, new FeatureSettings());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient { BaseAddress = new Uri(address) };
        return new Harness(app, runtime, client, console, storage);
    }

    private static async Task StopAsync(Harness harness)
    {
        harness.Client.Dispose();
        await harness.App.StopAsync();
        await harness.App.DisposeAsync();
        harness.Runtime.Dispose();
    }

    private static McServerInfo.ServerInfo Server(int id) => new()
    {
        ID = id, Name = "server-" + id, Base = Path.Combine(Path.GetTempPath(), "rolithax-missing-" + id), Java = "java", Core = "paper.jar",
    };

    private static void Use(HttpClient client, UserInfo user, string? scope = null)
    {
        RemoveHeader(client, "X-Test-Role");
        RemoveHeader(client, "X-Test-User");
        RemoveHeader(client, "X-Test-Scope");
        AddHeader(client, "X-Test-Role", user.Role);
        AddHeader(client, "X-Test-User", user.Id);
        if (scope is not null) AddHeader(client, "X-Test-Scope", scope);
    }

    private static void AddHeader(HttpClient client, string name, string value) => client.DefaultRequestHeaders.Add(name, value);

    private static void RemoveHeader(HttpClient client, string name) => client.DefaultRequestHeaders.Remove(name);

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostJsonAsync(HttpClient client, string path, object payload)
    {
        var response = await client.PostAsJsonAsync(path, payload);
        return (response.StatusCode, await ReadJsonAsync(response));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(text), "响应不是 JSON 信封");
        using var document = JsonDocument.Parse(text);
        Assert.True(document.RootElement.TryGetProperty("code", out _), "响应缺少 code 信封字段");
        Assert.True(document.RootElement.TryGetProperty("message", out _), "响应缺少 message 信封字段");
        return document.RootElement.Clone();
    }

    private sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            var userId = Request.Headers["X-Test-User"].ToString();
            if (role is not ("admin" or "user") || string.IsNullOrEmpty(userId))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([
                new Claim(ClaimTypes.Name, "test"),
                new Claim(ClaimTypes.Role, role),
                new Claim("UserId", userId),
            ], Scheme.Name);
            var scope = Request.Headers["X-Test-Scope"].ToString();
            if (scope.Length > 0) identity.AddClaim(new Claim("Scope", scope));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
