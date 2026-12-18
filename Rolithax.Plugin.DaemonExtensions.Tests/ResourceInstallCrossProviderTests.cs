using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>跨来源依赖等价复用：Modrinth 与 CurseForge 按共享 Resolver 的 slug/name 身份匹配。</summary>
public sealed class ResourceInstallCrossProviderTests : IDisposable
{
    private const string PublicToken = "cf-public-token-for-tests";
    private const string TokenUrl = "https://api.mslmc.cn/v4/software/cf_token";
    private static readonly string PublicTokenBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(PublicToken));
    private const string FabricApiMrId = "P7dR8mSH";
    private const string FabricApiCfId = "306612";
    private const string SodiumMrId = "AANobbMI";
    private const string ExampleCfId = "123456";

    private const string FabricMrUrl = "https://cdn.modrinth.com/data/P7dR8mSH/versions/mr-fabric-v1/fabric-api.jar";
    private const string FabricMrMcim = "https://mod.mcimirror.top/data/P7dR8mSH/versions/mr-fabric-v1/fabric-api.jar";
    private const string SodiumUrl = "https://cdn.modrinth.com/data/AANobbMI/versions/mr-sodium-v1/sodium.jar";
    private const string SodiumMcim = "https://mod.mcimirror.top/data/AANobbMI/versions/mr-sodium-v1/sodium.jar";
    private const string FabricCfModUrl = "https://mod.mcimirror.top/curseforge/v1/mods/306612";
    private const string FabricCfFileUrl = "https://mod.mcimirror.top/curseforge/v1/mods/306612/files/3066121";
    private const string FabricCfDownload = "https://mod.mcimirror.top/files/3066/121/fabric-api-cf.jar";
    private const string ExampleCfModUrl = "https://mod.mcimirror.top/curseforge/v1/mods/123456";
    private const string ExampleCfFileUrl = "https://mod.mcimirror.top/curseforge/v1/mods/123456/files/1234567";
    private const string ExampleCfDownload = "https://mod.mcimirror.top/files/1234/567/example-mod.jar";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rolithax-cross-" + Guid.NewGuid().ToString("N"));

    public ResourceInstallCrossProviderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private McServerInfo.ServerInfo Server() => new()
    {
        ID = 1,
        Name = "test",
        Base = _root,
        Java = "java",
        Core = "paper",
    };

    private static ResourceInstallRequest Request(params ResourceInstallItem[] items) =>
        new(1, "1.21.1", "fabric", items.ToList());

    private static ResourceInstallItem MrItem(string projectId, string versionId) =>
        new(projectId, versionId, "mod", "modrinth");

    private static ResourceInstallItem CfItem(string projectId, string versionId) =>
        new(projectId, versionId, "mod", "curseforge");

    private sealed record RecordedRequest(string Method, string Url, string? ApiKey);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? apiKey = request.Headers.TryGetValues("x-api-key", out var values) ? values.FirstOrDefault() : null;
            Requests.Add(new RecordedRequest(request.Method.Method, request.RequestUri!.AbsoluteUri, apiKey));
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage BytesResponse(byte[] data) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static string TokenResponse() =>
        "{\"code\":200,\"message\":\"ok\",\"data\":\"" + PublicTokenBase64 + "\"}";

    private static string CfModJson(long id, string slug, string name) =>
        JsonSerializer.Serialize(new { data = new { id, classId = 6, slug, name } });

    private static string CfFileJson(long fileId, long modId, string fileName, byte[] data, string dependenciesJson = "[]")
    {
        var sha1 = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
        using var dependencies = JsonDocument.Parse(dependenciesJson);
        return JsonSerializer.Serialize(new
        {
            data = new
            {
                id = fileId,
                modId,
                displayName = fileName,
                fileName,
                downloadUrl = (string?)null,
                fileLength = data.Length,
                gameVersions = new[] { "1.21.1", "Fabric", "Server" },
                isAvailable = true,
                hashes = new[] { new { algo = 1, value = sha1 } },
                dependencies = dependencies.RootElement,
            },
        });
    }

    private static string MrProjectJson(string id, string slug, string title) =>
        JsonSerializer.Serialize(new
        {
            id,
            slug,
            title,
            project_types = new[] { "mod" },
            environment = new[] { "client_or_server" },
        });

    private static string MrVersionJson(string projectId, string versionId, string fileName, string url, byte[] data,
        string dependenciesJson = "[]")
    {
        var sha512 = Convert.ToHexString(SHA512.HashData(data)).ToLowerInvariant();
        using var dependencies = JsonDocument.Parse(dependenciesJson);
        return JsonSerializer.Serialize(new
        {
            id = versionId,
            project_id = projectId,
            loaders = new[] { "fabric" },
            environment = "client_or_server",
            game_versions = new[] { "1.21.1" },
            dependencies = dependencies.RootElement,
            files = new[]
            {
                new
                {
                    primary = true,
                    filename = fileName,
                    url,
                    size = data.Length,
                    hashes = new { sha512 },
                },
            },
        });
    }

    private static FakeHandler Handler(Func<string, HttpResponseMessage?> route) => new(request =>
    {
        var url = request.RequestUri!.AbsoluteUri;
        if (url == TokenUrl) return JsonResponse(TokenResponse());
        return route(url) ?? Status(HttpStatusCode.NotFound);
    });

    private static async Task<ResourceInstallTaskData> WaitAsync(ResourceInstallService service, ResourceInstallTaskData started)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = service.Get(started.Id, "tester") ?? throw new InvalidOperationException("安装任务记录消失");
            if (snapshot.Status != "running") return snapshot;
            await Task.Delay(20);
        }
        throw new TimeoutException("安装任务未在时限内结束");
    }

    [Fact]
    public async Task Modrinth_fabric_api_root_satisfies_curseforge_required_dependency()
    {
        var fabricMrData = Encoding.UTF8.GetBytes("fabric-api-from-modrinth");
        var exampleCfData = Encoding.UTF8.GetBytes("example-mod-from-curseforge");
        var handler = Handler(url => url switch
        {
            "https://api.modrinth.com/v3/version/mr-fabric-v1" => JsonResponse(
                MrVersionJson(FabricApiMrId, "mr-fabric-v1", "fabric-api.jar", FabricMrUrl, fabricMrData)),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            FabricMrMcim => BytesResponse(fabricMrData),
            ExampleCfModUrl => JsonResponse(CfModJson(123456, "example-mod", "Example Mod")),
            ExampleCfFileUrl => JsonResponse(CfFileJson(1234567, 123456, "example-mod.jar", exampleCfData,
                """[{"modId":306612,"relationType":3}]""")),
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            ExampleCfDownload => BytesResponse(exampleCfData),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            MrItem(FabricApiMrId, "mr-fabric-v1"),
            CfItem(ExampleCfId, "1234567"))));

        Assert.Equal("completed", result.Status);
        Assert.Equal(2, result.InstalledFiles.Count);
        Assert.Equal(fabricMrData, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "fabric-api.jar"), TestContext.Current.CancellationToken));
        Assert.Equal(exampleCfData, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "example-mod.jar"), TestContext.Current.CancellationToken));
        Assert.Contains(handler.Requests, request => request.Url == FabricCfModUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url.Contains("3066121", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_fabric_api_root_satisfies_modrinth_required_dependency()
    {
        var fabricCfData = Encoding.UTF8.GetBytes("fabric-api-from-curseforge");
        var sodiumData = Encoding.UTF8.GetBytes("sodium-from-modrinth");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            FabricCfFileUrl => JsonResponse(CfFileJson(3066121, 306612, "fabric-api-cf.jar", fabricCfData)),
            FabricCfDownload => BytesResponse(fabricCfData),
            "https://api.modrinth.com/v3/version/mr-sodium-v1" => JsonResponse(
                MrVersionJson(SodiumMrId, "mr-sodium-v1", "sodium.jar", SodiumUrl, sodiumData,
                    """[{"project_id":"P7dR8mSH","dependency_type":"required"}]""")),
            "https://api.modrinth.com/v3/project/AANobbMI" => JsonResponse(
                MrProjectJson(SodiumMrId, "sodium", "Sodium")),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            SodiumMcim => BytesResponse(sodiumData),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            CfItem(FabricApiCfId, "3066121"),
            MrItem(SodiumMrId, "mr-sodium-v1"))));

        Assert.Equal("completed", result.Status);
        Assert.Equal(2, result.InstalledFiles.Count);
        Assert.Equal(fabricCfData, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "fabric-api-cf.jar"), TestContext.Current.CancellationToken));
        Assert.Equal(sodiumData, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "sodium.jar"), TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Requests.Count(request => request.Url == "https://api.modrinth.com/v3/project/P7dR8mSH"));
    }

    [Fact]
    public async Task Modrinth_required_dependency_without_equivalent_other_provider_still_fails()
    {
        var exampleCfData = Encoding.UTF8.GetBytes("example-mod-without-equivalent");
        var sodiumData = Encoding.UTF8.GetBytes("sodium-with-missing-fabric-api");
        var handler = Handler(url => url switch
        {
            ExampleCfModUrl => JsonResponse(CfModJson(123456, "example-mod", "Example Mod")),
            ExampleCfFileUrl => JsonResponse(CfFileJson(1234567, 123456, "example-mod.jar", exampleCfData)),
            "https://api.modrinth.com/v3/version/mr-sodium-v1" => JsonResponse(
                MrVersionJson(SodiumMrId, "mr-sodium-v1", "sodium.jar", SodiumUrl, sodiumData,
                    """[{"project_id":"P7dR8mSH","dependency_type":"required"}]""")),
            "https://api.modrinth.com/v3/project/AANobbMI" => JsonResponse(
                MrProjectJson(SodiumMrId, "sodium", "Sodium")),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            MrItem(SodiumMrId, "mr-sodium-v1"),
            CfItem(ExampleCfId, "1234567"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("缺少必需依赖 P7dR8mSH", result.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_required_dependency_without_equivalent_other_provider_still_fails()
    {
        var exampleCfData = Encoding.UTF8.GetBytes("example-mod-without-equivalent");
        var sodiumData = Encoding.UTF8.GetBytes("sodium-unrelated");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            ExampleCfModUrl => JsonResponse(CfModJson(123456, "example-mod", "Example Mod")),
            ExampleCfFileUrl => JsonResponse(CfFileJson(1234567, 123456, "example-mod.jar", exampleCfData,
                """[{"modId":306612,"relationType":3}]""")),
            "https://api.modrinth.com/v3/version/mr-sodium-v1" => JsonResponse(
                MrVersionJson(SodiumMrId, "mr-sodium-v1", "sodium.jar", SodiumUrl, sodiumData)),
            "https://api.modrinth.com/v3/project/AANobbMI" => JsonResponse(
                MrProjectJson(SodiumMrId, "sodium", "Sodium")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            CfItem(ExampleCfId, "1234567"),
            MrItem(SodiumMrId, "mr-sodium-v1"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("缺少必需依赖 306612", result.Message);
        Assert.Contains(handler.Requests, request => request.Url == FabricCfModUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Modrinth_fixed_version_dependency_is_not_satisfied_by_other_provider()
    {
        var fabricCfData = Encoding.UTF8.GetBytes("fabric-api-cf");
        var sodiumData = Encoding.UTF8.GetBytes("sodium-fixed-dependency");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            FabricCfFileUrl => JsonResponse(CfFileJson(3066121, 306612, "fabric-api-cf.jar", fabricCfData)),
            "https://api.modrinth.com/v3/version/mr-sodium-v1" => JsonResponse(
                MrVersionJson(SodiumMrId, "mr-sodium-v1", "sodium.jar", SodiumUrl, sodiumData,
                    """[{"project_id":"P7dR8mSH","dependency_type":"required","version_id":"mr-fabric-v1"}]""")),
            "https://api.modrinth.com/v3/project/AANobbMI" => JsonResponse(
                MrProjectJson(SodiumMrId, "sodium", "Sodium")),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            MrItem(SodiumMrId, "mr-sodium-v1"),
            CfItem(FabricApiCfId, "3066121"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("缺少必需依赖 P7dR8mSH", result.Message);
        Assert.Contains("固定版本", result.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_fixed_version_dependency_is_not_satisfied_by_other_provider()
    {
        var exampleCfData = Encoding.UTF8.GetBytes("example-mod-fixed-dependency");
        var fabricMrData = Encoding.UTF8.GetBytes("fabric-api-mr");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            ExampleCfModUrl => JsonResponse(CfModJson(123456, "example-mod", "Example Mod")),
            ExampleCfFileUrl => JsonResponse(CfFileJson(1234567, 123456, "example-mod.jar", exampleCfData,
                """[{"modId":306612,"relationType":3,"fileId":999999}]""")),
            "https://api.modrinth.com/v3/version/mr-fabric-v1" => JsonResponse(
                MrVersionJson(FabricApiMrId, "mr-fabric-v1", "fabric-api.jar", FabricMrUrl, fabricMrData)),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            CfItem(ExampleCfId, "1234567"),
            MrItem(FabricApiMrId, "mr-fabric-v1"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("缺少必需依赖 306612", result.Message);
        Assert.Contains("固定版本", result.Message);
        Assert.Contains(handler.Requests, request => request.Url == FabricCfModUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Modrinth_incompatible_dependency_is_blocked_by_equivalent_other_provider_item()
    {
        var fabricCfData = Encoding.UTF8.GetBytes("fabric-api-cf-incompatible");
        var sodiumData = Encoding.UTF8.GetBytes("sodium-incompatible");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            FabricCfFileUrl => JsonResponse(CfFileJson(3066121, 306612, "fabric-api-cf.jar", fabricCfData)),
            "https://api.modrinth.com/v3/version/mr-sodium-v1" => JsonResponse(
                MrVersionJson(SodiumMrId, "mr-sodium-v1", "sodium.jar", SodiumUrl, sodiumData,
                    """[{"project_id":"P7dR8mSH","dependency_type":"incompatible"}]""")),
            "https://api.modrinth.com/v3/project/AANobbMI" => JsonResponse(
                MrProjectJson(SodiumMrId, "sodium", "Sodium")),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            MrItem(SodiumMrId, "mr-sodium-v1"),
            CfItem(FabricApiCfId, "3066121"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("不兼容", result.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_incompatible_dependency_is_blocked_by_equivalent_other_provider_item()
    {
        var exampleCfData = Encoding.UTF8.GetBytes("example-mod-incompatible");
        var fabricMrData = Encoding.UTF8.GetBytes("fabric-api-mr-incompatible");
        var handler = Handler(url => url switch
        {
            FabricCfModUrl => JsonResponse(CfModJson(306612, "fabric-api", "Fabric API")),
            ExampleCfModUrl => JsonResponse(CfModJson(123456, "example-mod", "Example Mod")),
            ExampleCfFileUrl => JsonResponse(CfFileJson(1234567, 123456, "example-mod.jar", exampleCfData,
                """[{"modId":306612,"relationType":5}]""")),
            "https://api.modrinth.com/v3/version/mr-fabric-v1" => JsonResponse(
                MrVersionJson(FabricApiMrId, "mr-fabric-v1", "fabric-api.jar", FabricMrUrl, fabricMrData)),
            "https://api.modrinth.com/v3/project/P7dR8mSH" => JsonResponse(
                MrProjectJson(FabricApiMrId, "fabric-api", "Fabric API")),
            _ => null,
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(
            CfItem(ExampleCfId, "1234567"),
            MrItem(FabricApiMrId, "mr-fabric-v1"))));

        Assert.Equal("failed", result.Status);
        Assert.Contains("不兼容", result.Message);
        Assert.Contains(handler.Requests, request => request.Url == FabricCfModUrl);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }
}
