using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ResourceMirrorsTests
{
    [Fact]
    public void CurseForge_candidates_from_missing_url_use_unpadded_remainder()
    {
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/files/1234/567/example-mod.jar",
            "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod.jar",
            "https://edge.forgecdn.net/files/1234/567/example-mod.jar",
        }, ResourceMirrors.CurseForgeDownloadCandidates(null, 1234567, "example-mod.jar"));

        var small = ResourceMirrors.CurseForgeDownloadCandidates("  ", 350, "mod.jar");
        Assert.Equal("https://mod.mcimirror.top/files/0/350/mod.jar", small[0]);
        Assert.Equal("https://edge.forgecdn.net/files/0/350/mod.jar", small[2]);

        var boundary = ResourceMirrors.CurseForgeDownloadCandidates(null, 1000, "mod.jar");
        Assert.Equal("https://mod.mcimirror.top/files/1/0/mod.jar", boundary[0]);
    }

    [Theory]
    [InlineData("https://edge.forgecdn.net/files/1234/567/example-mod.jar")]
    [InlineData("https://mediafilez.forgecdn.net/files/1234/567/example-mod.jar")]
    public void CurseForge_candidates_from_cdn_url_prefer_domestic_mirrors(string original)
    {
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/files/1234/567/example-mod.jar",
            "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod.jar",
            original,
        }, ResourceMirrors.CurseForgeDownloadCandidates(original, 1234567, "example-mod.jar"));
    }

    [Fact]
    public void CurseForge_candidates_do_not_rewrite_unrecognized_or_unsafe_urls()
    {
        var evil = "https://evil.example/files/1234/567/example-mod.jar";
        Assert.Equal(new[] { evil }, ResourceMirrors.CurseForgeDownloadCandidates(evil, 1234567, "example-mod.jar"));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl(evil));

        var insecure = "http://edge.forgecdn.net/files/1234/567/example-mod.jar";
        Assert.Equal(new[] { insecure }, ResourceMirrors.CurseForgeDownloadCandidates(insecure, 1234567, "example-mod.jar"));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl(insecure));

        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateDownloadUrl("https://edge.forgecdn.net:8443/files/1234/567/example-mod.jar"));
        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateDownloadUrl("https://user@edge.forgecdn.net/files/1234/567/example-mod.jar"));
    }

    [Fact]
    public void CurseForge_candidates_accept_mirror_urls_returned_by_api()
    {
        var mirror = "https://mod.mcimirror.top/files/1234/567/example-mod.jar";
        Assert.Equal(new[] { mirror }, ResourceMirrors.CurseForgeDownloadCandidates(mirror, 1234567, "example-mod.jar"));
        Assert.Equal(mirror, ResourceMirrors.ValidateDownloadUrl(mirror).AbsoluteUri);
        var mslmc = "https://v2.mirrors.mslmc.cn/resources/curseforge/1234/567/example-mod.jar";
        Assert.Equal(mslmc, ResourceMirrors.ValidateDownloadUrl(mslmc).AbsoluteUri);
    }

    [Fact]
    public void CurseForge_candidates_require_safe_jar_when_constructing()
    {
        Assert.Empty(ResourceMirrors.CurseForgeDownloadCandidates(null, 0, "x.jar"));
        Assert.Empty(ResourceMirrors.CurseForgeDownloadCandidates(null, 1234, "../x.jar"));
        Assert.Empty(ResourceMirrors.CurseForgeDownloadCandidates(null, 1234, "x.zip"));
        Assert.Empty(ResourceMirrors.CurseForgeDownloadCandidates(null, 1234, "dir/x.jar"));
    }

    [Fact]
    public void Modrinth_candidates_prefer_mirrors_and_preserve_query()
    {
        var original = "https://cdn.modrinth.com/data/AANobbMI/versions/abc/sodium.jar?download=1";
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/data/AANobbMI/versions/abc/sodium.jar?download=1",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/AANobbMI/versions/abc/sodium.jar?download=1",
            original,
        }, ResourceMirrors.ModrinthDownloadCandidates(original));

        var net = "https://cdn.modrinth.net/data/x/y.jar";
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/data/x/y.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/x/y.jar",
            net,
        }, ResourceMirrors.ModrinthDownloadCandidates(net));
    }

    [Fact]
    public void Modrinth_candidates_do_not_rewrite_relative_or_foreign_urls()
    {
        Assert.Equal(new[] { "../evil.jar" }, ResourceMirrors.ModrinthDownloadCandidates("../evil.jar"));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl("../evil.jar"));
        var evil = "https://evil.example/data/x/y.jar";
        Assert.Equal(new[] { evil }, ResourceMirrors.ModrinthDownloadCandidates(evil));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl(evil));
        var http = "http://cdn.modrinth.com/data/x/y.jar";
        Assert.Equal(new[] { http }, ResourceMirrors.ModrinthDownloadCandidates(http));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl(http));
        var foreign = "https://edge.forgecdn.net/files/1/2/x.jar";
        Assert.Equal(new[] { foreign }, ResourceMirrors.ModrinthDownloadCandidates(foreign));
        var traversal = "https://cdn.modrinth.com/data/%2e%2e/secret.jar";
        Assert.Equal(new[] { traversal }, ResourceMirrors.ModrinthDownloadCandidates(traversal));
    }

    [Fact]
    public void Manifest_candidates_expand_every_download_url_in_order()
    {
        Assert.Equal(new[]
        {
            "https://mod.mcimirror.top/data/a/one.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/a/one.jar",
            "https://cdn.modrinth.com/data/a/one.jar",
            "https://mod.mcimirror.top/data/b/two.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/b/two.jar",
            "https://cdn.modrinth.net/data/b/two.jar",
        }, ResourceMirrors.ModrinthManifestDownloadCandidates([
            "https://cdn.modrinth.com/data/a/one.jar",
            "https://cdn.modrinth.net/data/b/two.jar",
        ]));
    }

    [Fact]
    public void Download_host_whitelist_accepts_only_known_https_hosts()
    {
        string[] allowed =
        [
            "https://cdn.modrinth.com/data/x/y.jar",
            "https://cdn.modrinth.net/data/x/y.jar",
            "https://edge.forgecdn.net/files/1/2/x.jar",
            "https://mediafilez.forgecdn.net/files/1/2/x.jar",
            "https://mod.mcimirror.top/files/1/2/x.jar",
            "https://mod.mcimirror.top/data/x/y.jar",
            "https://v2.mirrors.mslmc.cn/resources/curseforge/1/2/x.jar",
            "https://v2.mirrors.mslmc.cn/resources/modrinth/x/y.jar",
        ];
        foreach (var url in allowed) Assert.Equal(url, ResourceMirrors.ValidateDownloadUrl(url).AbsoluteUri);

        string[] rejected =
        [
            "http://cdn.modrinth.com/data/x/y.jar",
            "https://cdn.modrinth.com.evil.example/data/x/y.jar",
            "https://api.modrinth.com/v3/project/x",
            "https://api.mslmc.cn/v4/software/cf_token",
            "https://evil.example/x.jar",
            "https://cdn.modrinth.com:8443/data/x/y.jar",
            "https://user:pass@cdn.modrinth.com/data/x/y.jar",
            "file:///etc/passwd",
        ];
        foreach (var url in rejected) Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateDownloadUrl(url));
    }

    [Fact]
    public void Api_urls_must_use_whitelisted_hosts()
    {
        Assert.NotNull(ResourceMirrors.ValidateModrinthApiUrl("https://api.modrinth.com/v3/version/x"));
        Assert.NotNull(ResourceMirrors.ValidateModrinthApiUrl("https://mod.mcimirror.top/modrinth/v2/version/x"));
        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateModrinthApiUrl("https://mod.mcimirror.top/curseforge/v1/mods/1"));
        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateModrinthApiUrl("https://api.modrinth.com/v2/version/x"));
        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateModrinthApiUrl("https://api.modrinth.com.evil.example/v3/version/x"));
        Assert.NotNull(ResourceMirrors.ValidateCurseForgeApiUrl("https://mod.mcimirror.top/curseforge/v1/mods/1"));
        Assert.NotNull(ResourceMirrors.ValidateCurseForgeApiUrl("https://api.curseforge.com/v1/mods/1"));
        Assert.Throws<InvalidDataException>(() => ResourceMirrors.ValidateCurseForgeApiUrl("https://evil.example/v1/mods/1"));
        Assert.NotNull(ResourceMirrors.ValidateMslApiUrl("https://api.mslmc.cn/v4/software/cf_token"));
        Assert.Throws<InvalidDataException>(() =>
            ResourceMirrors.ValidateMslApiUrl("http://api.mslmc.cn/v4/software/cf_token"));
    }

    [Fact]
    public void Modrinth_api_candidates_prefer_official_then_mcim_v2_and_reject_unsafe_paths()
    {
        Assert.Equal(new[]
        {
            "https://api.modrinth.com/v3/version/mr-v1",
            "https://mod.mcimirror.top/modrinth/v2/version/mr-v1",
        }, ResourceMirrors.ModrinthApiCandidates("version/mr-v1"));
        Assert.Equal(new[]
        {
            "https://api.modrinth.com/v3/project/P7dR8mSH",
            "https://mod.mcimirror.top/modrinth/v2/project/P7dR8mSH",
        }, ResourceMirrors.ModrinthApiCandidates("project/P7dR8mSH"));

        foreach (var bad in new[] { "", " ", "version", "/version/x", "../version/x", "version/../../x",
                     "version/x?y=1", "https://evil.example/version/x", "version//x" })
        {
            Assert.Throws<ArgumentException>(() => ResourceMirrors.ModrinthApiCandidates(bad));
        }
    }
}
