using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>Modrinth 安装元数据官方不可达时回退 MCIM v2 镜像，再用镜像下载候选完成安装。</summary>
public sealed class ModrinthMirrorInstallTests : IDisposable
{
    private const string ProjectId = "P7dR8mSH";
    private const string VersionId = "mr-fabric-v1";
    private const string FileName = "fabric-api.jar";
    private const string OfficialVersion = "https://api.modrinth.com/v3/version/" + VersionId;
    private const string OfficialProject = "https://api.modrinth.com/v3/project/" + ProjectId;
    private const string MirrorVersion = "https://mod.mcimirror.top/modrinth/v2/version/" + VersionId;
    private const string MirrorProject = "https://mod.mcimirror.top/modrinth/v2/project/" + ProjectId;
    private const string MirrorDownload = "https://mod.mcimirror.top/data/" + ProjectId + "/versions/" + VersionId + "/" + FileName;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rolithax-mrmirror-" + Guid.NewGuid().ToString("N"));

    public ModrinthMirrorInstallTests() => Directory.CreateDirectory(_root);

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
        Core = "fabric",
    };

    private ResourceInstallTaskData Start(ResourceInstallService service) =>
        service.Start("tester", Server(),
            new ResourceInstallRequest(1, "1.21.1", "fabric",
                [new ResourceInstallItem(ProjectId, VersionId, "mod", "modrinth")]));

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
    public async Task Modrinth_metadata_falls_back_to_mcim_v2_when_official_api_is_unavailable()
    {
        var data = Encoding.UTF8.GetBytes("modrinth-mirror-metadata-and-download");
        var sha512 = Convert.ToHexString(SHA512.HashData(data)).ToLowerInvariant();
        var versionJson = JsonSerializer.Serialize(new
        {
            id = VersionId,
            project_id = ProjectId,
            name = "Fabric API",
            version_number = "0.116.0",
            loaders = new[] { "fabric" },
            game_versions = new[] { "1.21.1" },
            dependencies = Array.Empty<object>(),
            files = new[]
            {
                new
                {
                    primary = true,
                    filename = FileName,
                    url = $"https://cdn.modrinth.com/data/{ProjectId}/versions/{VersionId}/{FileName}",
                    size = data.Length,
                    hashes = new { sha512 },
                },
            },
        });
        var projectJson = JsonSerializer.Serialize(new
        {
            id = ProjectId,
            slug = "fabric-api",
            title = "Fabric API",
            project_type = "mod",
            environment = new[] { "client_and_server" },
        });
        var requests = new List<string>();
        using var client = new HttpClient(new FakeHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url == MirrorVersion) return JsonResponse(versionJson);
            if (url == MirrorProject) return JsonResponse(projectJson);
            if (url == MirrorDownload) return BytesResponse(data);
            if (url.StartsWith("https://api.modrinth.com/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { Timeout = TimeSpan.FromSeconds(20) };
        var service = new ResourceInstallService(client);

        var result = await WaitAsync(service, Start(service));

        Assert.Equal("completed", result.Status);
        var installed = Path.Combine(_root, "mods", FileName);
        Assert.True(File.Exists(installed));
        Assert.Equal(data, await File.ReadAllBytesAsync(installed, TestContext.Current.CancellationToken));
        Assert.Contains(OfficialVersion, requests);
        Assert.Contains(OfficialProject, requests);
        Assert.Contains(MirrorVersion, requests);
        Assert.Contains(MirrorProject, requests);
        Assert.True(requests.IndexOf(OfficialVersion) < requests.IndexOf(MirrorVersion));
        Assert.True(requests.IndexOf(OfficialProject) < requests.IndexOf(MirrorProject));
        Assert.Contains(MirrorDownload, requests);
        Assert.DoesNotContain(requests, url => url.StartsWith("https://cdn.modrinth.com/", StringComparison.Ordinal));
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage BytesResponse(byte[] data) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
