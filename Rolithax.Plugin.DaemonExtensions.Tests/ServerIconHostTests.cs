using System.Net;
using Rolithax.Plugin.DaemonExtensions.ServerIcon;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

public sealed class ServerIconHostTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("0:0:0:0:0:0:0:1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12::1")]
    public async Task Private_or_local_literal_hosts_are_rejected(string host)
    {
        Assert.False(await ServerIconService.IsPublicHostAsync(host));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    public async Task Public_literal_hosts_are_accepted(string host)
    {
        Assert.True(await ServerIconService.IsPublicHostAsync(host));
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("mcserver")]
    [InlineData("status.local")]
    [InlineData("daemon.internal")]
    [InlineData("")]
    public async Task Local_names_are_rejected_without_dns(string host)
    {
        Assert.False(await ServerIconService.IsPublicHostAsync(host));
    }

    [Fact]
    public void Mapped_ipv6_private_is_detected_as_private_when_mapped()
    {
        Assert.False(ServerIconService.IsPublicAddress(IPAddress.Parse("::ffff:192.168.0.1")));
        Assert.True(ServerIconService.IsPublicAddress(IPAddress.Parse("::ffff:8.8.8.8")));
    }
}
