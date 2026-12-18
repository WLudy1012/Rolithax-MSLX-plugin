using System.Text.Json;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class CurseForgeCompatibilityTests
{
    private static readonly string Sha1 = new('a', 40);

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string FileJson(
        string fileName = "example-mod.jar",
        long fileLength = 100,
        bool? isAvailable = true,
        string[]? gameVersions = null,
        string? hashes = null,
        string dependencies = "[]",
        string? downloadUrl = "https://edge.forgecdn.net/files/1234/567/example-mod.jar",
        long id = 1234567,
        long modId = 123)
    {
        gameVersions ??= ["1.20.1", "Forge", "Server"];
        hashes ??= $$"""[{"algo":1,"value":"{{Sha1}}"}]""";
        var availability = isAvailable is null ? "" : $",\"isAvailable\":{(isAvailable.Value ? "true" : "false")}";
        var url = downloadUrl is null ? "null" : JsonSerializer.Serialize(downloadUrl);
        return $$"""
        {
          "id": {{id}},
          "modId": {{modId}},
          "displayName": "Example Mod 1.0",
          "fileName": {{JsonSerializer.Serialize(fileName)}},
          "downloadUrl": {{url}},
          "fileLength": {{fileLength}},
          "gameVersions": {{JsonSerializer.Serialize(gameVersions)}},
          "hashes": {{hashes}},
          "dependencies": {{dependencies}}{{availability}}
        }
        """;
    }

    private static CurseForgeFileInfo Parse(string? json = null, string gameVersion = "1.20.1", string loader = "forge",
        long projectId = 123, long fileId = 1234567) =>
        CurseForgeCompatibility.ParseFile(Json(json ?? FileJson()), projectId, fileId, gameVersion, loader);

    private static CurseForgeFileInfo WithDependencies(string dependencies) => Parse(FileJson(dependencies: dependencies));

    [Fact]
    public void Project_must_match_requested_id_and_mod_class()
    {
        CurseForgeCompatibility.ValidateProject(Json("""{"id":123,"classId":6}"""), 123);
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateProject(Json("""{"id":124,"classId":6}"""), 123));
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateProject(Json("""{"id":123,"classId":4471}"""), 123));
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateProject(Json("""{"classId":6}"""), 123));
    }

    [Fact]
    public void File_must_match_requested_file_and_mod()
    {
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(id: 999)));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(modId: 456)));
        Parse(FileJson());
    }

    [Fact]
    public void Game_version_must_be_listed_and_loader_tags_do_not_count()
    {
        var file = Json(FileJson(gameVersions: ["1.20.1", "Forge", "Server"]));
        CurseForgeCompatibility.ValidateGameVersion(file, 123, "1.20.1");
        CurseForgeCompatibility.ValidateGameVersion(file, 123, "");
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateGameVersion(file, 123, "1.21.1"));
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateGameVersion(file, 123, "Forge"));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(gameVersions: ["1.21.1", "Forge", "Server"])));
    }

    [Theory]
    [InlineData("forge", 1)]
    [InlineData("cauldron", 2)]
    [InlineData("liteloader", 3)]
    [InlineData("fabric", 4)]
    [InlineData("quilt", 5)]
    [InlineData("neoforge", 6)]
    [InlineData("Neo-Forge", 6)]
    public void Mod_loader_type_mapping_matches_curseforge(string loader, int expected) =>
        Assert.Equal(expected, CurseForgeCompatibility.ModLoaderType(loader));

    [Theory]
    [InlineData("forge", "Forge")]
    [InlineData("fabric", "Fabric")]
    [InlineData("quilt", "Quilt")]
    [InlineData("neoforge", "NeoForge")]
    [InlineData("liteloader", "LiteLoader")]
    public void Loader_tag_must_match_requested_loader(string requested, string tag)
    {
        var file = Json(FileJson(gameVersions: ["1.20.1", tag, "Server"]));
        CurseForgeCompatibility.ValidateLoader(file, 123, requested);
        var other = requested == "forge" ? "fabric" : "forge";
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateLoader(file, 123, other));
    }

    [Fact]
    public void Loader_request_rejects_missing_tag_and_unsupported_loaders()
    {
        var missing = Json(FileJson(gameVersions: ["1.20.1", "Server"]));
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateLoader(missing, 123, "forge"));
        var forge = Json(FileJson(gameVersions: ["1.20.1", "Forge", "Server"]));
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.ValidateLoader(forge, 123, "paper"));
        CurseForgeCompatibility.ValidateLoader(forge, 123, "");
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(gameVersions: ["1.20.1", "Fabric", "Server"])));
    }

    [Fact]
    public void Client_only_file_is_rejected_but_server_tag_or_absence_is_accepted()
    {
        var clientOnly = Json(FileJson(gameVersions: ["1.20.1", "Forge", "Client"]));
        Assert.False(CurseForgeCompatibility.SupportsServer(clientOnly));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(gameVersions: ["1.20.1", "Forge", "Client"])));
        Assert.True(CurseForgeCompatibility.SupportsServer(Json(FileJson(gameVersions: ["1.20.1", "Forge", "Client", "Server"]))));
        Assert.True(CurseForgeCompatibility.SupportsServer(Json(FileJson(gameVersions: ["1.20.1", "Forge", "Server"]))));
        Assert.True(CurseForgeCompatibility.SupportsServer(Json(FileJson(gameVersions: ["1.20.1", "Forge"]))));
        Parse(FileJson(gameVersions: ["1.20.1", "Forge", "Client", "Server"]));
    }

    [Fact]
    public void Unavailable_file_is_rejected()
    {
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(isAvailable: false)));
        Parse(FileJson(isAvailable: true));
        Parse(FileJson(isAvailable: null));
    }

    [Fact]
    public void Sha1_must_be_present_with_algo_one_and_forty_hex()
    {
        var upper = Sha1.ToUpperInvariant();
        Assert.Equal(Sha1, Parse(FileJson(hashes: $$"""[{"algo":1,"value":"{{upper}}"}]""")).Sha1);
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(hashes: "[]")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(hashes: $$"""[{"algo":2,"value":"{{Sha1}}"}]""")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(hashes: """[{"algo":1,"value":"not-sha1"}]""")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(hashes: """[{"algo":1,"value":null}]""")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(hashes: """[{"algo":1,"value":"aaaa"}]""")));
        var mixed = Parse(FileJson(hashes: $$"""[{"algo":2,"value":"{{Sha1}}"},{"algo":1,"value":"{{Sha1}}"}]"""));
        Assert.Equal(Sha1, mixed.Sha1);
    }

    [Theory]
    [InlineData("../evil.jar")]
    [InlineData("dir/mod.jar")]
    [InlineData("dir\\mod.jar")]
    [InlineData("mod.zip")]
    [InlineData("a:b.jar")]
    [InlineData("a?b.jar")]
    [InlineData("a#b.jar")]
    [InlineData(" mod.jar")]
    [InlineData("mod.jar ")]
    [InlineData("")]
    [InlineData("mod\u0001.jar")]
    public void Unsafe_or_non_jar_file_names_are_rejected(string name)
    {
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(fileName: name)));
    }

    [Fact]
    public void Safe_jar_file_names_are_accepted()
    {
        Assert.Equal("Example-Mod-1.0.jar", Parse(FileJson(fileName: "Example-Mod-1.0.jar")).FileName);
        Assert.Equal("MOD.JAR", Parse(FileJson(fileName: "MOD.JAR")).FileName);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(1073741825L)]
    public void Invalid_file_length_is_rejected(long length) =>
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(fileLength: length)));

    [Fact]
    public void Positive_file_length_is_accepted() => Assert.Equal(100, Parse(FileJson()).FileLength);

    [Fact]
    public void Download_url_if_present_must_use_allowed_https_host()
    {
        Assert.Null(Parse(FileJson(downloadUrl: null)).DownloadUrl);
        Assert.Null(Parse(FileJson(downloadUrl: "   ")).DownloadUrl);
        Assert.Equal("https://edge.forgecdn.net/files/1234/567/example-mod.jar", Parse(FileJson()).DownloadUrl);
        Assert.Equal("https://mod.mcimirror.top/files/1234/567/example-mod.jar",
            Parse(FileJson(downloadUrl: "https://mod.mcimirror.top/files/1234/567/example-mod.jar")).DownloadUrl);
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(downloadUrl: "https://evil.example/files/1/2/example-mod.jar")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(downloadUrl: "http://edge.forgecdn.net/files/1/2/example-mod.jar")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(downloadUrl: "https://user@edge.forgecdn.net/files/1/2/example-mod.jar")));
        Assert.Throws<InvalidDataException>(() => Parse(FileJson(downloadUrl: "https://edge.forgecdn.net:8443/files/1/2/example-mod.jar")));
    }

    [Fact]
    public void Required_dependency_must_be_present_in_batch()
    {
        var info = WithDependencies("""[{"modId":12,"relationType":3}]""");
        CurseForgeCompatibility.ValidateDependencies(info, new Dictionary<string, string> { ["12"] = "2000", ["123"] = "1234567" });
        var error = Assert.Throws<InvalidDataException>(() =>
            CurseForgeCompatibility.ValidateDependencies(info, new Dictionary<string, string> { ["123"] = "1234567" }));
        Assert.Contains("缺少必需依赖 12", error.Message);
    }

    [Fact]
    public void Required_dependency_fixed_version_must_match_batch()
    {
        var numeric = WithDependencies("""[{"modId":12,"relationType":3,"fileId":2000}]""");
        CurseForgeCompatibility.ValidateDependencies(numeric, new Dictionary<string, string> { ["12"] = "2000" });
        Assert.Throws<InvalidDataException>(() =>
            CurseForgeCompatibility.ValidateDependencies(numeric, new Dictionary<string, string> { ["12"] = "2001" }));

        var stringVersion = WithDependencies("""[{"modId":12,"relationType":3,"versionId":"2000"}]""");
        CurseForgeCompatibility.ValidateDependencies(stringVersion, new Dictionary<string, string> { ["12"] = "2000" });
        Assert.Throws<InvalidDataException>(() =>
            CurseForgeCompatibility.ValidateDependencies(stringVersion, new Dictionary<string, string> { ["12"] = "2001" }));
    }

    [Fact]
    public void Incompatible_dependency_must_not_be_present_in_batch()
    {
        var info = WithDependencies("""[{"modId":21,"relationType":5}]""");
        CurseForgeCompatibility.ValidateDependencies(info, new Dictionary<string, string> { ["123"] = "1234567" });
        var error = Assert.Throws<InvalidDataException>(() =>
            CurseForgeCompatibility.ValidateDependencies(info, new Dictionary<string, string> { ["21"] = "3000" }));
        Assert.Contains("不兼容", error.Message);
    }

    [Fact]
    public void Embedded_and_optional_dependencies_are_ignored()
    {
        var info = WithDependencies(
            """[{"modId":31,"relationType":1},{"modId":32,"relationType":2},{"modId":33,"relationType":4},{"modId":34,"relationType":6}]""");
        CurseForgeCompatibility.ValidateDependencies(info, new Dictionary<string, string>());
    }

    [Fact]
    public void UnwrapData_handles_standard_single_object_responses()
    {
        Assert.Equal(123, CurseForgeCompatibility.UnwrapData(Json("""{"data":{"id":123}}""")).GetProperty("id").GetInt32());
        Assert.Equal(123, CurseForgeCompatibility.UnwrapData(Json("""{"data":[{"id":123}]}""")).GetProperty("id").GetInt32());
        Assert.Throws<InvalidDataException>(() => CurseForgeCompatibility.UnwrapData(Json("""{"data":[]}""")));
    }

    [Fact]
    public void ParseFile_returns_parsed_metadata_and_dependencies()
    {
        var info = Parse(FileJson(dependencies: """[{"modId":12,"relationType":3},{"modId":21,"relationType":5}]"""));
        Assert.Equal(123, info.ProjectId);
        Assert.Equal(1234567, info.FileId);
        Assert.Equal("example-mod.jar", info.FileName);
        Assert.Equal("Example Mod 1.0", info.DisplayName);
        Assert.Equal(100, info.FileLength);
        Assert.Equal(Sha1, info.Sha1);
        Assert.Equal("https://edge.forgecdn.net/files/1234/567/example-mod.jar", info.DownloadUrl);
        Assert.Equal(2, info.Dependencies.Count);
        Assert.Equal(12, info.Dependencies[0].ModId);
        Assert.Equal(3, info.Dependencies[0].RelationType);
    }
}
