using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ResourceInstallManifestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rlx-manifest-test-" + Guid.NewGuid().ToString("N"));
    private readonly string _stage;

    public ResourceInstallManifestTests()
    {
        _stage = Path.Combine(_dir, "stage");
        Directory.CreateDirectory(_stage);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string BuildPack(string path, byte[] data, string[] downloads)
    {
        var manifest = new
        {
            files = new[]
            {
                new
                {
                    path,
                    hashes = new { sha512 = Convert.ToHexString(SHA512.HashData(data)).ToLowerInvariant() },
                    downloads,
                    fileSize = data.Length,
                },
            },
        };
        var pack = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".mrpack");
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Create))
        {
            var index = zip.CreateEntry("modrinth.index.json");
            using (var writer = new StreamWriter(index.Open())) writer.Write(JsonSerializer.Serialize(manifest));
        }
        return pack;
    }

    [Fact]
    public async Task Manifest_downloads_try_every_candidate_and_url_in_order_and_clean_partial_failures()
    {
        var data = new byte[] { 1, 2, 3, 4 };
        var pack = BuildPack("mods/a.jar", data, [
            "https://cdn.modrinth.com/data/a/one.jar",
            "https://cdn.modrinth.net/data/b/two.jar",
        ]);
        var calls = new List<string>();
        var budget = new InstallBudget(1000);
        var pending = new List<ResourceInstallService.PendingFile>();
        var expectedOrder = new[]
        {
            "https://mod.mcimirror.top/data/a/one.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/a/one.jar",
            "https://cdn.modrinth.com/data/a/one.jar",
            "https://mod.mcimirror.top/data/b/two.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/b/two.jar",
            "https://cdn.modrinth.net/data/b/two.jar",
        };

        async Task Download(string address, string path, JsonElement hashes, long expectedSize, InstallBudget currentBudget,
            CancellationToken token, Action<int> onProgress)
        {
            ResourceMirrors.ValidateDownloadUrl(address);
            calls.Add(address);
            if (calls.Count < expectedOrder.Length)
            {
                await File.WriteAllBytesAsync(path, new byte[2], TestContext.Current.CancellationToken);
                currentBudget.Charge(2);
                throw new InvalidDataException("模拟下载失败");
            }
            await File.WriteAllBytesAsync(path, data, TestContext.Current.CancellationToken);
            currentBudget.Charge(data.Length);
        }

        await ResourceInstallService.ExpandModpackAsync(pack, _stage, pending, budget, Download, CancellationToken.None);

        Assert.Equal(expectedOrder, calls);
        var only = Assert.Single(pending);
        Assert.Equal("mods/a.jar".Replace('/', Path.DirectorySeparatorChar), only.RelativeTarget);
        Assert.Equal(data, await File.ReadAllBytesAsync(only.StagedPath, TestContext.Current.CancellationToken));
        Assert.Equal(data.Length, budget.Used);
        Assert.Single(Directory.GetFiles(_stage, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Manifest_downloads_all_failing_report_clear_error_without_partial_files()
    {
        var pack = BuildPack("mods/a.jar", new byte[] { 1, 2, 3, 4 }, [
            "https://cdn.modrinth.com/data/a/one.jar",
            "https://cdn.modrinth.net/data/b/two.jar",
        ]);
        var budget = new InstallBudget(1000);
        var calls = 0;
        Task Download(string address, string path, JsonElement hashes, long expectedSize, InstallBudget currentBudget,
            CancellationToken token, Action<int> onProgress)
        {
            ResourceMirrors.ValidateDownloadUrl(address);
            calls++;
            File.WriteAllBytes(path, new byte[2]);
            currentBudget.Charge(2);
            return Task.FromException(new InvalidDataException("模拟下载失败"));
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ResourceInstallService.ExpandModpackAsync(pack, _stage, new(), budget, Download, CancellationToken.None));

        Assert.Contains("下载失败：mods", error.Message);
        Assert.Contains("已尝试 6 个来源", error.Message);
        Assert.Equal(6, calls);
        Assert.Equal(0, budget.Used);
        Assert.Empty(Directory.GetFiles(_stage, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Manifest_relative_or_invalid_download_urls_are_rejected()
    {
        var pack = BuildPack("mods/a.jar", new byte[] { 1, 2, 3, 4 }, ["../evil.jar"]);
        var budget = new InstallBudget(1000);
        var calls = new List<string>();
        Task Download(string address, string path, JsonElement hashes, long expectedSize, InstallBudget currentBudget,
            CancellationToken token, Action<int> onProgress)
        {
            calls.Add(address);
            ResourceMirrors.ValidateDownloadUrl(address);
            File.WriteAllBytes(path, new byte[4]);
            currentBudget.Charge(4);
            return Task.CompletedTask;
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ResourceInstallService.ExpandModpackAsync(pack, _stage, new(), budget, Download, CancellationToken.None));

        Assert.Contains("下载失败", error.Message);
        Assert.Contains("只允许安全的 HTTPS 下载地址", error.Message);
        Assert.Equal(new[] { "../evil.jar" }, calls);
        Assert.Empty(Directory.GetFiles(_stage, "*", SearchOption.AllDirectories));
    }
}
