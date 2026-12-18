using Rolithax.Plugin.DaemonExtensions.Resources;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ResourceWorldNameTests : IDisposable
{
    private static readonly InstanceLayout Layout = new("minecraft", "", [], "plugins", "mods", "server.properties");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rolithax-world-" + Guid.NewGuid().ToString("N"));

    public ResourceWorldNameTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Level_name_parser_trims_key_and_supports_equals_or_colon_separators()
    {
        Assert.Equal("my world", ResourceInstallService.ReadLevelNameFromProperties([
            "motd=Hello",
            "  level-name = my world  ",
        ]));
        Assert.Equal("custom-world", ResourceInstallService.ReadLevelNameFromProperties(["level-name:custom-world"]));
        Assert.Equal("spaced world", ResourceInstallService.ReadLevelNameFromProperties(["level-name :   spaced world  "]));
        Assert.Null(ResourceInstallService.ReadLevelNameFromProperties(["level-name =   "]));
        Assert.Null(ResourceInstallService.ReadLevelNameFromProperties([]));
    }

    [Fact]
    public void Level_name_parser_ignores_comments_and_unrelated_keys()
    {
        Assert.Equal("real-world", ResourceInstallService.ReadLevelNameFromProperties([
            "# level-name=commented-equalsep",
            "  # level-name = commented",
            "! level-name:commented-bang",
            "motd=level-name=not-the-key",
            "level-name = real-world",
            "level-name=later-entry-ignored",
        ]));
        Assert.Null(ResourceInstallService.ReadLevelNameFromProperties([
            "# level-name=ignored",
            "! level-name:ignored",
            "motd=Hello",
        ]));
    }

    [Fact]
    public void Destination_uses_spaced_and_colon_level_name_from_server_properties()
    {
        File.WriteAllText(Path.Combine(_root, "server.properties"), "#Minecraft server properties\n  level-name = my world  \n");
        Assert.Equal("my world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name:colon-world\n");
        Assert.Equal("colon-world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));
    }

    [Fact]
    public void Server_properties_wins_over_instance_metadata_and_blank_value_falls_back()
    {
        File.WriteAllText(Path.Combine(_root, "instance.json"), """{"name":"QA","levelName":"meta-world"}""");
        Assert.Equal("meta-world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name=\nmotd=No world\n");
        Assert.Equal("meta-world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name = my-custom-world\n");
        Assert.Equal("my-custom-world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));
    }

    [Fact]
    public void Missing_or_broken_instance_metadata_falls_back_to_world()
    {
        Assert.Equal("world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "instance.json"), "{broken");
        Assert.Equal("world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "instance.json"), """{"levelName":"   "}""");
        Assert.Equal("world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "instance.json"), """{"levelName":123}""");
        Assert.Equal("world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));
    }

    [Fact]
    public void Unsafe_level_name_is_still_rejected()
    {
        File.WriteAllText(Path.Combine(_root, "server.properties"), "  level-name = ../escape  \n");
        Assert.Throws<InvalidDataException>(() =>
            ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));

        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name=\n");
        File.WriteAllText(Path.Combine(_root, "instance.json"), """{"levelName":"../escape"}""");
        Assert.Throws<InvalidDataException>(() =>
            ResourceInstallService.Destination("datapack", "pack.zip", _root, Layout));
    }
}
