using Rolithax.Plugin.DaemonExtensions.Resources;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ResourceLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rolithax-layout-" + Guid.NewGuid().ToString("N"));

    public ResourceLayoutTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Default_layout_keeps_legacy_destinations()
    {
        var layout = new InstanceLayout("minecraft", "", [], "plugins", "mods", "server.properties");
        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name=myworld\n");
        Assert.Equal("mods/example.jar", ResourceInstallService.Destination("mod", "example.jar", _root, layout));
        Assert.Equal("plugins/example.jar", ResourceInstallService.Destination("plugin", "example.jar", _root, layout));
        Assert.Equal("myworld/datapacks/example.zip", ResourceInstallService.Destination("datapack", "example.zip", _root, layout));
    }

    [Fact]
    public void Custom_server_properties_path_resolves_datapack_world()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "server.properties"), "level-name=level-x\n");
        var layout = new InstanceLayout("minecraft", "config", [], "plugins", "mods", "config/server.properties");
        Assert.Equal("config/level-x/datapacks/pack.zip",
            ResourceInstallService.Destination("datapack", "pack.zip", _root, layout));
    }

    [Fact]
    public void Mcdr_layout_uses_working_directory_and_custom_directories()
    {
        Directory.CreateDirectory(Path.Combine(_root, "server"));
        File.WriteAllText(Path.Combine(_root, "server", "server.properties"), "level-name=myworld\n");
        var layout = new InstanceLayout("mcdr", "server", ["server/plugins", "plugins"], "server/plugins", "server/mods",
            "server/server.properties");
        Assert.Equal("server/myworld/datapacks/pack.zip",
            ResourceInstallService.Destination("datapack", "pack.zip", _root, layout));
        Assert.Equal("server/mods/example.jar", ResourceInstallService.Destination("mod", "example.jar", _root, layout));
        Assert.Equal("server/plugins/example.jar", ResourceInstallService.Destination("plugin", "example.jar", _root, layout));
    }

    [Fact]
    public void Missing_properties_falls_back_to_world_and_rejects_unsafe_level_name()
    {
        var layout = new InstanceLayout("minecraft", "", [], "plugins", "mods", "server.properties");
        Assert.Equal("world/datapacks/pack.zip", ResourceInstallService.Destination("datapack", "pack.zip", _root, layout));
        File.WriteAllText(Path.Combine(_root, "server.properties"), "level-name=../escape\n");
        Assert.Throws<InvalidDataException>(() =>
            ResourceInstallService.Destination("datapack", "pack.zip", _root, layout));
    }
}
