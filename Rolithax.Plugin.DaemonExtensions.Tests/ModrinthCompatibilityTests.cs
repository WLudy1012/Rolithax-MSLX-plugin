using System.Text.Json;
using Rolithax.Plugin.DaemonExtensions.Resources;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ModrinthCompatibilityTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Project(string environment, string types = "[\"mod\"]") =>
        $$"""{"project_types":{{types}},"environment":{{environment}}}""";

    private static string Version(string loaders, string mrpack = "null", string environment = "\"\"", string game = "[\"1.20.1\"]") =>
        $$"""{"loaders":{{loaders}},"mrpack_loaders":{{mrpack}},"environment":{{environment}},"game_versions":{{game}}}""";

    [Fact]
    public void Reads_v3_project_environment_array()
    {
        Assert.False(ModrinthCompatibility.SupportsServer(Json(Project("[\"client_only\"]"))));
        Assert.True(ModrinthCompatibility.SupportsServer(Json(Project("[\"server_only\"]"))));
        Assert.True(ModrinthCompatibility.SupportsServer(Json(Project("[\"client_or_server_prefers_both\"]"))));
        Assert.True(ModrinthCompatibility.SupportsServer(Json(Project("[\"client_or_server\"]"))));
    }

    [Fact]
    public void Reads_legacy_project_loader_fields_and_server_side()
    {
        var legacy = """{"project_loader_fields":{"environment":["client_only"]}}""";
        Assert.False(ModrinthCompatibility.SupportsServer(Json(legacy)));
        var unsupported = """{"server_side":"unsupported"}""";
        Assert.False(ModrinthCompatibility.SupportsServer(Json(unsupported)));
    }

    [Fact]
    public void Version_environment_client_only_is_rejected()
    {
        Assert.False(ModrinthCompatibility.SupportsServer(Json("""{"environment":"client_only"}""")));
        Assert.True(ModrinthCompatibility.SupportsServer(Json("""{"environment":"client_or_server"}""")));
    }

    [Fact]
    public void Project_type_must_match_requested_type()
    {
        var datapack = Json(Project("[\"server_only\"]", "[\"datapack\",\"mod\"]"));
        Assert.True(ModrinthCompatibility.ProjectTypeMatches(datapack, "datapack"));
        Assert.True(ModrinthCompatibility.ProjectTypeMatches(datapack, "mod"));
        var modpack = Json(Project("[\"client_only\"]", "[\"modpack\"]"));
        Assert.False(ModrinthCompatibility.ProjectTypeMatches(modpack, "mod"));
        Assert.Throws<InvalidDataException>(() => ModrinthCompatibility.ValidateProject(modpack, "fabulously-optimized", "mod"));
    }

    [Fact]
    public void Modpack_uses_mrpack_loaders_not_generic_mrpack_loader()
    {
        var version = Json(Version("[\"mrpack\"]", "[\"fabric\"]", "\"client_or_server\""));
        ModrinthCompatibility.ValidateVersion(version, "fabulously-optimized", "modpack", "1.20.1", "fabric");
        Assert.Throws<InvalidDataException>(() =>
            ModrinthCompatibility.ValidateVersion(version, "fabulously-optimized", "modpack", "1.20.1", "neoforge"));
    }

    [Fact]
    public void Datapack_ignores_server_loader_but_checks_game_version()
    {
        var version = Json(Version("[\"datapack\"]", "null", "\"server_only\"", "[\"1.20.1\"]"));
        ModrinthCompatibility.ValidateVersion(version, "terralith", "datapack", "1.20.1", "paper");
        Assert.Throws<InvalidDataException>(() =>
            ModrinthCompatibility.ValidateVersion(version, "terralith", "datapack", "1.21.1", "paper"));
    }

    [Fact]
    public void Datapack_type_rejects_a_mod_version_from_a_multi_type_project()
    {
        var modVersion = Json(Version("[\"fabric\"]", "null", "\"server_only\"", "[\"1.20.1\"]"));
        Assert.Throws<InvalidDataException>(() =>
            ModrinthCompatibility.ValidateVersion(modVersion, "terralith", "datapack", "1.20.1", "paper"));
    }

    [Fact]
    public void Paper_accepts_plugins_declared_for_spigot_or_bukkit()
    {
        var version = Json(Version("[\"spigot\",\"bukkit\"]", "null", "\"server_only\""));
        ModrinthCompatibility.ValidateVersion(version, "some-plugin", "plugin", "1.20.1", "paper");
        Assert.Throws<InvalidDataException>(() =>
            ModrinthCompatibility.ValidateVersion(version, "some-plugin", "plugin", "1.20.1", "fabric"));
    }

    [Fact]
    public void Mod_loader_must_match_version()
    {
        var version = Json(Version("[\"fabric\"]"));
        ModrinthCompatibility.ValidateVersion(version, "sodium", "mod", "1.20.1", "fabric");
        Assert.Throws<InvalidDataException>(() =>
            ModrinthCompatibility.ValidateVersion(version, "sodium", "mod", "1.20.1", "paper"));
    }
}
