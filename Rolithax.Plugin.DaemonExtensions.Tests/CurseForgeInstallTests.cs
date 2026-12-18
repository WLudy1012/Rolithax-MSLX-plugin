using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class CurseForgeInstallTests : IDisposable
{
    private const string PublicToken = "cf-public-token-for-tests";
    private const string TokenUrl = "https://api.mslmc.cn/v4/software/cf_token";
    private static readonly string PublicTokenBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(PublicToken));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rolithax-cf-install-" + Guid.NewGuid().ToString("N"));

    public CurseForgeInstallTests() => Directory.CreateDirectory(_root);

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
        new(1, "1.20.1", "forge", items.ToList());

    private static ResourceInstallItem ModItem(string projectId = "123", string versionId = "1234567", string type = "mod") =>
        new(projectId, versionId, type, "curseforge");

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

    private static string TokenResponse(string token) =>
        "{\"code\":200,\"message\":\"ok\",\"data\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(token)) + "\"}";

    private static string ModJson(long projectId = 123) =>
        "{\"data\":{\"id\":" + projectId + ",\"classId\":6,\"name\":\"Example Mod\"}}";

    private static string FileJson(long fileId, long projectId, string fileName, byte[] data,
        string? downloadUrl = null, string[]? tags = null, string dependencies = "[]")
    {
        var sha1 = Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant();
        var url = downloadUrl is null ? "null" : JsonSerializer.Serialize(downloadUrl);
        var versions = tags ?? ["1.20.1", "Forge", "Server"];
        return $$"""
        {"data":{
          "id":{{fileId}},"modId":{{projectId}},"displayName":"Example Mod 1.0",
          "fileName":{{JsonSerializer.Serialize(fileName)}},"downloadUrl":{{url}},"fileLength":{{data.Length}},
          "gameVersions":{{JsonSerializer.Serialize(versions)}},"isAvailable":true,
          "hashes":[{"algo":1,"value":"{{sha1}}"}],"dependencies":{{dependencies}}
        """ + "}}";
    }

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

    private static string FromRoot(string relative, string root) => relative.Replace('\\', '/');

    [Fact]
    public async Task CurseForge_mod_installs_from_mirror_candidates_with_public_token()
    {
        var data = Encoding.UTF8.GetBytes("example-mod-payload-1234567890");
        var wrong = Enumerable.Repeat((byte)'B', data.Length).ToArray();
        var mcimDownload = "https://mod.mcimirror.top/files/1234/567/example-mod-1.0.jar";
        var mslmcDownload = "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod-1.0.jar";
        var edgeDownload = "https://edge.forgecdn.net/files/1234/567/example-mod-1.0.jar";
        var tokenCalls = 0;
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl)
            {
                tokenCalls++;
                return JsonResponse(TokenResponse(PublicToken));
            }
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123") return JsonResponse(ModJson());
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567")
                return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, downloadUrl: null));
            if (url == mcimDownload) return Status(HttpStatusCode.ServiceUnavailable);
            if (url == mslmcDownload) return BytesResponse(wrong);
            if (url == edgeDownload) return BytesResponse(data);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var started = service.Start("tester", Server(), Request(ModItem()));
        var result = await WaitAsync(service, started);

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, tokenCalls);
        var installed = Path.Combine(_root, "mods", "example-mod-1.0.jar");
        Assert.True(File.Exists(installed));
        Assert.Equal(data, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
        Assert.Contains("mods/example-mod-1.0.jar", result.InstalledFiles.Select(path => FromRoot(path, _root)));
        Assert.Empty(Directory.GetDirectories(_root, ".rolithax-install-*"));

        var metadata = handler.Requests.Where(request => request.Url.Contains("/curseforge/v1/mods/123", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, metadata.Count);
        Assert.All(metadata, request => Assert.Equal(PublicToken, request.ApiKey));
        Assert.DoesNotContain(handler.Requests, request => request.ApiKey == PublicTokenBase64);
        Assert.DoesNotContain(handler.Requests, request => request.Url.StartsWith("https://api.curseforge.com/", StringComparison.Ordinal));
        Assert.Equal(new[] { mcimDownload, mslmcDownload, edgeDownload },
            handler.Requests.Where(request => request.Url.EndsWith("example-mod-1.0.jar", StringComparison.Ordinal)).Select(request => request.Url));
        Assert.DoesNotContain(PublicToken, result.Message);
        Assert.DoesNotContain(PublicTokenBase64, result.Message);
    }

    [Fact]
    public async Task CurseForge_metadata_falls_back_to_official_and_uses_provided_download_url()
    {
        var data = Encoding.UTF8.GetBytes("official-fallback-payload");
        var mirrorMod = "https://mod.mcimirror.top/curseforge/v1/mods/123";
        var officialMod = "https://api.curseforge.com/v1/mods/123";
        var mirrorFile = "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567";
        var officialFile = "https://api.curseforge.com/v1/mods/123/files/1234567";
        var mcimDownload = "https://mod.mcimirror.top/files/1234/567/example-mod-1.0.jar";
        var mslmcDownload = "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod-1.0.jar";
        var edgeDownload = "https://edge.forgecdn.net/files/1234/567/example-mod-1.0.jar";
        var tokenCalls = 0;
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl)
            {
                tokenCalls++;
                return JsonResponse(TokenResponse(PublicToken));
            }
            if (url == mirrorMod || url == mirrorFile) return Status(HttpStatusCode.ServiceUnavailable);
            if (url == officialMod) return JsonResponse(ModJson());
            if (url == officialFile) return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, downloadUrl: edgeDownload));
            if (url == mcimDownload) return Status(HttpStatusCode.NotFound);
            if (url == mslmcDownload) return BytesResponse(data);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("completed", result.Status);
        Assert.Equal(1, tokenCalls);
        Assert.Equal(new[] { mirrorMod, officialMod, mirrorFile, officialFile },
            handler.Requests.Where(request => request.Url.Contains("/curseforge/v1/", StringComparison.Ordinal) ||
                request.Url.StartsWith("https://api.curseforge.com/", StringComparison.Ordinal)).Select(request => request.Url));
        Assert.All(handler.Requests.Where(request => request.Url.Contains("/mods/", StringComparison.Ordinal)),
            request => Assert.Equal(PublicToken, request.ApiKey));
        Assert.Equal(new[] { mcimDownload, mslmcDownload },
            handler.Requests.Where(request => request.Url.EndsWith(".jar", StringComparison.Ordinal)).Select(request => request.Url));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "example-mod-1.0.jar"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CurseForge_metadata_failure_is_readable_and_does_not_leak_token()
    {
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl) return JsonResponse(TokenResponse(PublicToken));
            if (url.StartsWith("https://mod.mcimirror.top/", StringComparison.Ordinal)) return Status(HttpStatusCode.ServiceUnavailable);
            if (url.StartsWith("https://api.curseforge.com/", StringComparison.Ordinal)) return Status(HttpStatusCode.TooManyRequests);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("failed", result.Status);
        Assert.Contains("获取 CurseForge 元数据失败", result.Message);
        Assert.Contains("CurseForge 镜像", result.Message);
        Assert.Contains("HTTP 503", result.Message);
        Assert.Contains("CurseForge 官方 API", result.Message);
        Assert.Contains("HTTP 429", result.Message);
        Assert.DoesNotContain(PublicToken, result.Message);
        Assert.DoesNotContain(PublicTokenBase64, result.Message);
        Assert.False(File.Exists(Path.Combine(_root, "mods", "example-mod-1.0.jar")));
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_refreshes_public_token_after_unauthorized()
    {
        var data = Encoding.UTF8.GetBytes("token-refresh-payload");
        var tokenCalls = 0;
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl)
            {
                tokenCalls++;
                return JsonResponse(TokenResponse(tokenCalls == 1 ? "stale-token" : "fresh-token"));
            }
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123")
            {
                var key = request.Headers.TryGetValues("x-api-key", out var values) ? values.FirstOrDefault() : null;
                return key == "stale-token" ? Status(HttpStatusCode.Unauthorized) : JsonResponse(ModJson());
            }
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567")
                return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, downloadUrl: null));
            if (url == "https://mod.mcimirror.top/files/1234/567/example-mod-1.0.jar") return BytesResponse(data);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("completed", result.Status);
        Assert.Equal(2, tokenCalls);
        Assert.Equal(new[] { "stale-token", "fresh-token" },
            handler.Requests.Where(request => request.Url == "https://mod.mcimirror.top/curseforge/v1/mods/123")
                .Select(request => request.ApiKey));
        Assert.Equal("fresh-token",
            handler.Requests.Single(request => request.Url.EndsWith("/files/1234567", StringComparison.Ordinal)).ApiKey);
        Assert.DoesNotContain(handler.Requests, request => request.Url.StartsWith("https://api.curseforge.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_all_download_candidates_failing_returns_clear_error_without_partial_files()
    {
        var data = Encoding.UTF8.GetBytes("download-failure-payload");
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl) return JsonResponse(TokenResponse(PublicToken));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123") return JsonResponse(ModJson());
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567")
                return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, downloadUrl: null));
            if (url.StartsWith("https://mod.mcimirror.top/files/", StringComparison.Ordinal)) return Status(HttpStatusCode.ServiceUnavailable);
            if (url.StartsWith("https://v2.mirrors.mslmc.cn/", StringComparison.Ordinal)) return Status(HttpStatusCode.NotFound);
            if (url.StartsWith("https://edge.forgecdn.net/", StringComparison.Ordinal)) return Status(HttpStatusCode.InternalServerError);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("failed", result.Status);
        Assert.Contains("下载失败：example-mod-1.0.jar", result.Message);
        Assert.Contains("已尝试 3 个来源", result.Message);
        Assert.DoesNotContain(PublicToken, result.Message);
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/files/1234/567/example-mod-1.0.jar",
            "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod-1.0.jar",
            "https://edge.forgecdn.net/files/1234/567/example-mod-1.0.jar",
        }, handler.Requests.Where(request => request.Url.EndsWith(".jar", StringComparison.Ordinal)).Select(request => request.Url));
        Assert.False(File.Exists(Path.Combine(_root, "mods", "example-mod-1.0.jar")));
        Assert.Empty(Directory.GetDirectories(_root, ".rolithax-install-*"));
    }

    [Theory]
    [InlineData("plugin")]
    [InlineData("datapack")]
    [InlineData("modpack")]
    public void Start_rejects_curseforge_non_mod_type_before_network(string type)
    {
        var handler = new FakeHandler(_ => Status(HttpStatusCode.InternalServerError));
        using var client = new HttpClient(handler);
        var service = new ResourceInstallService(client);

        var error = Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), Request(ModItem(type: type))));

        Assert.Contains("CurseForge", error.Message);
        Assert.Contains("type=mod", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void ResourceInstallItem_deserialization_keeps_modrinth_default_and_reads_curseforge_provider()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var omitted = JsonSerializer.Deserialize<ResourceInstallItem>(
            """{"projectId":"AANobbMI","versionId":"v1","type":"mod"}""", options);
        Assert.Equal("modrinth", omitted!.Provider);
        var curseForge = JsonSerializer.Deserialize<ResourceInstallItem>(
            """{"projectId":"123","versionId":"456","type":"mod","provider":"curseforge"}""", options);
        Assert.Equal("curseforge", curseForge!.Provider);
    }

    [Fact]
    public void Start_rejects_unknown_provider_and_non_numeric_curseforge_ids_before_network()
    {
        var handler = new FakeHandler(_ => Status(HttpStatusCode.InternalServerError));
        using var client = new HttpClient(handler);
        var service = new ResourceInstallService(client);

        var provider = Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), Request(new ResourceInstallItem("x", "y", "mod", "github"))));
        Assert.Contains("Modrinth", provider.Message);
        Assert.Contains("CurseForge", provider.Message);

        Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), Request(new ResourceInstallItem("x", "y", "mod", ""))));
        Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), Request(ModItem(projectId: "abc"))));
        Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), Request(ModItem(versionId: "0"))));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Start_rejects_missing_target_game_version_or_loader_before_network()
    {
        var handler = new FakeHandler(_ => Status(HttpStatusCode.InternalServerError));
        using var client = new HttpClient(handler);
        var service = new ResourceInstallService(client);

        var missingVersion = Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), new ResourceInstallRequest(1, "", "fabric", [ModItem()])));
        Assert.Contains("Minecraft 版本", missingVersion.Message);
        var missingLoader = Assert.Throws<ArgumentException>(() =>
            service.Start("tester", Server(), new ResourceInstallRequest(1, "1.20.1", "", [ModItem()])));
        Assert.Contains("加载器", missingLoader.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CurseForge_missing_required_dependency_fails_job_before_download()
    {
        var data = Encoding.UTF8.GetBytes("dependency-payload");
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl) return JsonResponse(TokenResponse(PublicToken));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123") return JsonResponse(ModJson());
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567")
                return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, dependencies: """[{"modId":12,"relationType":3}]"""));
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("failed", result.Status);
        Assert.Contains("缺少必需依赖 12", result.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task CurseForge_incompatible_batch_fails_job_before_download()
    {
        var data = Encoding.UTF8.GetBytes("incompatible-payload");
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl) return JsonResponse(TokenResponse(PublicToken));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123") return JsonResponse(ModJson(123));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/21") return JsonResponse(ModJson(21));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/123/files/1234567")
                return JsonResponse(FileJson(1234567, 123, "example-mod-1.0.jar", data, dependencies: """[{"modId":21,"relationType":5}]"""));
            if (url == "https://mod.mcimirror.top/curseforge/v1/mods/21/files/2100001")
                return JsonResponse(FileJson(2100001, 21, "other-mod.jar", data, dependencies: "[]"));
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);
        var request = Request(ModItem(), ModItem("21", "2100001"));

        var result = await WaitAsync(service, service.Start("tester", Server(), request));

        Assert.Equal("failed", result.Status);
        Assert.Contains("不兼容", result.Message);
        Assert.DoesNotContain(handler.Requests, request => request.Url.EndsWith(".jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurseForge_job_reports_token_failure_without_calling_metadata()
    {
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == TokenUrl) return JsonResponse("""{"code":500,"message":"error","data":"ignored-secret-value"}""");
            return Status(HttpStatusCode.InternalServerError);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, service.Start("tester", Server(), Request(ModItem())));

        Assert.Equal("failed", result.Status);
        Assert.Contains("获取 CurseForge 公共令牌失败", result.Message);
        Assert.Contains("code=500", result.Message);
        Assert.DoesNotContain("ignored-secret-value", result.Message);
        Assert.DoesNotContain(PublicToken, result.Message);
        Assert.Single(handler.Requests);
        Assert.Equal(TokenUrl, handler.Requests[0].Url);
    }

    [Fact]
    public async Task CurseForge_public_token_is_cached_for_twelve_hours_and_invalidated()
    {
        var calls = 0;
        var handler = new FakeHandler(_ =>
        {
            calls++;
            return JsonResponse(TokenResponse(PublicToken));
        });
        using var client = new HttpClient(handler);
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var provider = new CurseForgePublicTokenProvider(client, () => now);

        Assert.Equal(PublicToken, await provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(PublicToken, await provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(1, calls);
        now = now.AddHours(12).AddSeconds(-1);
        Assert.Equal(PublicToken, await provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(1, calls);
        now = now.AddSeconds(1);
        Assert.Equal(PublicToken, await provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(2, calls);
        provider.Invalidate(PublicToken);
        Assert.Equal(PublicToken, await provider.GetTokenAsync(CancellationToken.None));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void CurseForge_public_token_decoder_accepts_whitespace_and_padding_but_rejects_malformed_values()
    {
        Assert.Equal(PublicToken, CurseForgePublicTokenProvider.DecodeToken(" " + PublicTokenBase64 + "\n"));
        Assert.Equal(PublicToken, CurseForgePublicTokenProvider.DecodeToken(PublicTokenBase64.TrimEnd('=')));
        Assert.Null(CurseForgePublicTokenProvider.DecodeToken("not-base64-secret-value"));
        Assert.Null(CurseForgePublicTokenProvider.DecodeToken(""));
        Assert.Null(CurseForgePublicTokenProvider.DecodeToken("   "));
        Assert.Null(CurseForgePublicTokenProvider.DecodeToken("ICAg"));
    }

    [Fact]
    public async Task Modrinth_modpack_installs_manifest_downloads_via_mirror_candidates_and_server_overrides()
    {
        var data = Encoding.UTF8.GetBytes("manifest-download-payload");
        var packManifest = new
        {
            files = new[]
            {
                new
                {
                    path = "mods/a.jar",
                    hashes = new { sha512 = Convert.ToHexString(SHA512.HashData(data)).ToLowerInvariant() },
                    downloads = new[] { "https://cdn.modrinth.com/data/a/one.jar" },
                    fileSize = data.Length,
                },
            },
        };
        using var packBuffer = new MemoryStream();
        using (var zip = new ZipArchive(packBuffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var index = zip.CreateEntry("modrinth.index.json");
            using (var writer = new StreamWriter(index.Open())) writer.Write(JsonSerializer.Serialize(packManifest));
            var overrides = zip.CreateEntry("server-overrides/config/server.txt");
            using (var writer = new StreamWriter(overrides.Open())) writer.Write("server override");
        }
        var packBytes = packBuffer.ToArray();
        var packSha512 = Convert.ToHexString(SHA512.HashData(packBytes)).ToLowerInvariant();
        var packOriginal = "https://cdn.modrinth.com/data/AANobbMI/versions/v1/pack.mrpack";
        var packMcim = "https://mod.mcimirror.top/data/AANobbMI/versions/v1/pack.mrpack";
        var mcim = "https://mod.mcimirror.top/data/a/one.jar";
        var mslmc = "https://v2.mirrors.mslmc.cn/resources/modrinth/a/one.jar";
        var versionJson = $$"""
        {"project_id":"AANobbMI","loaders":["fabric"],"environment":"client_or_server","game_versions":["1.20.1"],
         "files":[{"primary":true,"filename":"pack.mrpack","url":"{{packOriginal}}","hashes":{"sha512":"{{packSha512}}"},"size":{{packBytes.Length}}}]}
        """;
        var projectJson = """{"project_types":["modpack"],"environment":["client_or_server"]}""";
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == "https://api.modrinth.com/v3/version/v1") return JsonResponse(versionJson);
            if (url == "https://api.modrinth.com/v3/project/AANobbMI") return JsonResponse(projectJson);
            if (url == packMcim) return BytesResponse(packBytes);
            if (url == mcim) return Status(HttpStatusCode.ServiceUnavailable);
            if (url == mslmc) return BytesResponse(data);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);
        var request = new ResourceInstallRequest(1, "1.20.1", "fabric",
            [new ResourceInstallItem("AANobbMI", "v1", "modpack")]);

        var result = await WaitAsync(service, service.Start("tester", Server(), request));

        Assert.Equal("completed", result.Status);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_root, "mods", "a.jar"), TestContext.Current.CancellationToken));
        Assert.Equal("server override", await File.ReadAllTextAsync(Path.Combine(_root, "config", "server.txt"), TestContext.Current.CancellationToken));
        Assert.Equal(new[] { mcim, mslmc },
            handler.Requests.Where(item => item.Url.EndsWith("one.jar", StringComparison.Ordinal)).Select(item => item.Url));
        Assert.DoesNotContain(handler.Requests, item => item.Url == "https://cdn.modrinth.com/data/a/one.jar");
    }

    [Fact]
    public async Task Modrinth_mod_installs_from_mirror_candidates()
    {
        var data = Encoding.UTF8.GetBytes("modrinth-mirror-payload");
        var sha512 = Convert.ToHexString(SHA512.HashData(data)).ToLowerInvariant();
        var original = "https://cdn.modrinth.com/data/AANobbMI/versions/v1/sodium.jar";
        var mcim = "https://mod.mcimirror.top/data/AANobbMI/versions/v1/sodium.jar";
        var mslmc = "https://v2.mirrors.mslmc.cn/resources/modrinth/AANobbMI/versions/v1/sodium.jar";
        var versionJson = $$"""
        {"project_id":"AANobbMI","loaders":["fabric"],"environment":"client_or_server","game_versions":["1.20.1"],
         "files":[{"primary":true,"filename":"sodium.jar","url":"{{original}}","hashes":{"sha512":"{{sha512}}"},"size":{{data.Length}}}]}
        """;
        var projectJson = """{"project_types":["mod"],"environment":["client_or_server"]}""";
        var handler = new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == "https://api.modrinth.com/v3/version/v1") return JsonResponse(versionJson);
            if (url == "https://api.modrinth.com/v3/project/AANobbMI") return JsonResponse(projectJson);
            if (url == mcim) return Status(HttpStatusCode.ServiceUnavailable);
            if (url == mslmc) return BytesResponse(data);
            return Status(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);
        var request = new ResourceInstallRequest(1, "1.20.1", "fabric",
            [new ResourceInstallItem("AANobbMI", "v1", "mod")]);

        var result = await WaitAsync(service, service.Start("tester", Server(), request));

        Assert.Equal("completed", result.Status);
        var installed = Path.Combine(_root, "mods", "sodium.jar");
        Assert.Equal(data, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { mcim, mslmc },
            handler.Requests.Where(item => item.Url.EndsWith(".jar", StringComparison.Ordinal)).Select(item => item.Url));
        Assert.DoesNotContain(handler.Requests, item => item.Url == original);
    }
}
