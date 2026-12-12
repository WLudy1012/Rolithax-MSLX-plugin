extern alias SchemaWorker;

using SchemaWorker::Rolithax.Schema.HostTasks;
using SchemaWorker::Rolithax.Schema.Worker;
using System.Net.Sockets;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class SchemaWorkerTests
{
    [Theory]
    [InlineData("windows", "diagnose.exe")]
    [InlineData("linux", "diagnose-linux")]
    [InlineData("macos", "diagnose-macos")]
    public async Task HostSelectsPresetBeforeListingAndAuthorizing(string platform, string expected)
    {
        var common = new Preset("portable", "Status", "Read status", "portable", [], ["owner"], [7]);
        var variants = new[] { common,
            common with { Id = "diagnose", Program = "diagnose.exe", Platform = "windows" },
            common with { Id = "diagnose", Program = "diagnose-linux", Platform = "linux" },
            common with { Id = "diagnose", Program = "diagnose-macos", Platform = "macos" },
            common with { Id = "apple-only", Platform = "macos" } };
        var selected = Program.SelectHostTasks(variants, platform);
        Assert.Equal(expected, Assert.Single(selected, task => task.Id == "diagnose").Program);
        var config = new WorkerConfig("", "", "", selected);
        var token = TestContext.Current.CancellationToken;
        var list = await Program.DispatchAsync(config, new("list", "owner", 7), token);
        Assert.Contains(list.Tasks!, task => task.Id == "portable");
        Assert.Equal(platform == "macos", list.Tasks!.Any(task => task.Id == "apple-only"));
        Assert.Equal(403, (await Program.DispatchAsync(config, new("run", "other", 7, "diagnose"), token)).Code);
        Assert.Equal(403, (await Program.DispatchAsync(config, new("run", "owner", 8, "diagnose"), token)).Code);
        if (platform != "macos")
            Assert.Equal(403, (await Program.DispatchAsync(config, new("run", "owner", 7, "apple-only"), token)).Code);
    }

    [Fact]
    public void AmbiguousOrUnknownPlatformsFailConfiguration()
    {
        var task = new Preset("status", "Status", "Read status", "status", [], ["owner"], [7]);
        Assert.Throws<InvalidDataException>(() => Program.SelectHostTasks([task, task with { Platform = "linux" }], "windows"));
        Assert.Throws<InvalidDataException>(() => Program.SelectHostTasks([task with { Platform = "macos" }, task with { Platform = "macos" }], "linux"));
        Assert.Throws<InvalidDataException>(() => Program.SelectHostTasks([task with { Platform = "other" }], "linux"));
    }

    [Theory]
    [InlineData("windows", "4D5A9000", true)]
    [InlineData("linux", "7F454C46", true)]
    [InlineData("macos", "CFFAEDFE", true)]
    [InlineData("macos", "CAFEBABE", true)]
    [InlineData("macos", "7F454C46", false)]
    [InlineData("linux", "CFFAEDFE", false)]
    [InlineData("macos", "23212F62", false)]
    public void RequiresNativeExecutableFormat(string platform, string magic, bool accepted) =>
        Assert.Equal(accepted, Program.HasNativeHeader(Convert.FromHexString(magic), platform));

    [Fact]
    public async Task AuthorizedPresetRunsLocalReadOnlyExecutable()
    {
        var source = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "whoami.exe")
            : "/usr/bin/id";
        var parent = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        var directory = Directory.CreateDirectory(Path.Combine(parent, $"rolithax-{Guid.NewGuid():N}"));
        var binary = Path.Combine(directory.FullName, Path.GetFileName(source));
        try
        {
            File.Copy(source, binary);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var task = new Preset("identity.read", "Identity", "Read worker identity", Path.GetFileName(binary),
                [], ["owner"], [7], Platform: WorkerProtocol.HostPlatform);
            var config = new WorkerConfig("", directory.FullName, directory.FullName,
                Program.SelectHostTasks([task], WorkerProtocol.HostPlatform));
            var reply = await Program.DispatchAsync(config, new("run", "owner", 7, task.Id), TestContext.Current.CancellationToken);
            Assert.Equal(200, reply.Code);
            Assert.NotNull(reply.Result);
            Assert.Equal("completed", reply.Result.Status);
            Assert.False(string.IsNullOrWhiteSpace(reply.Result.Output));
        }
        finally
        {
            File.Delete(binary);
            directory.Delete();
        }
    }

    [Fact]
    public async Task UnixPeerCredentialsMatchOnlyCurrentUid()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var path = Path.Combine("/tmp", $"rx-{Guid.NewGuid():N}.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            listener.Listen(1);
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            var token = TestContext.Current.CancellationToken;
            await client.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
            using var peer = await listener.AcceptAsync(token);
            var uid = Program.EffectiveUid();
            Assert.True(Program.PeerMatches(peer.SafeHandle, uid));
            Assert.False(Program.PeerMatches(peer.SafeHandle, uid ^ 1U));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("2.1.0", "2.1.0")]
    [InlineData("2.1.0-beta+1\r\n", "2.1.0-beta+1")]
    [InlineData("2.1.0\n", "2.1.0")]
    [InlineData("2.1.0\n\n", null)]
    [InlineData("version 2.1.0", null)]
    [InlineData("2.1.0\u001B", null)]
    public void ProbeVersionRequiresOneExactStdoutValue(string output, string? expected) =>
        Assert.Equal(expected, WorkerProtocol.ParseProbeVersion(output));

    [Fact]
    public async Task VersionProbeRequiresMatchingConfirmationAndIsNotListedAsGenericTask()
    {
        var preset = new Preset("version", "Check version", "A read-only check", "version.exe", [], ["allowed"], [7],
            VersionProbe: new("mod", "example"));
        var config = new WorkerConfig("", "", "", [preset]);
        var describe = new WorkerRequest("describeVersionProbe", "allowed", 7, Kind: "mod", Target: "example");
        var descriptor = await Program.DispatchAsync(config, describe, TestContext.Current.CancellationToken);
        Assert.Equal(200, descriptor.Code);
        Assert.NotNull(descriptor.CommandProbe);
        Assert.True(WorkerProtocol.IsProbeConfirmation(descriptor.CommandProbe.Id));
        Assert.Equal("Check version", descriptor.CommandProbe.Title);
        Assert.Empty((await Program.DispatchAsync(config, new("list", "allowed", 7), TestContext.Current.CancellationToken)).Tasks!);
        var confirm = describe with { Op = "runVersionProbe", TaskId = descriptor.CommandProbe.Id };
        foreach (var request in new[]
        {
            describe with { TaskId = descriptor.CommandProbe.Id },
            confirm with { TaskId = "version" },
            confirm with { UserId = "other" },
            confirm with { InstanceId = 8 },
            confirm with { Kind = "mcdrPlugin" },
            confirm with { Target = "other" },
            new WorkerRequest("run", "allowed", 7, "version"),
        })
            Assert.Equal(403, (await Program.DispatchAsync(config, request, TestContext.Current.CancellationToken)).Code);
    }
}
