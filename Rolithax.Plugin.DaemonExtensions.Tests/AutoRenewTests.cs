using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Pairing;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

/// <summary>配对设备租约的自动续签策略。</summary>
public class AutoRenewTests
{
    [Fact]
    public void Regular_use_renews_the_lease_before_expiry()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 8);
        var initialExpiry = PairingFixture.Record(device).ExpiresAt;

        // 第 1 天：使用过一次，活跃天数还不够，不续签。
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        Assert.Equal(initialExpiry, PairingFixture.Record(device).ExpiresAt);

        // 第 2 天：最近 2 天都在使用，活跃天数达到 2，且剩余 6 天 < 7 天，自动续签 7 天。
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        var renewed = PairingFixture.Record(device);
        Assert.Equal(initialExpiry + 7 * 86400, renewed.ExpiresAt);
        Assert.True(renewed.LastRenewedAt > 0);
        Assert.True(renewed.LastSeenAt >= renewed.LastRenewedAt - 60);
    }

    [Fact]
    public void One_activity_after_a_long_gap_does_not_renew()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 12);
        var initialExpiry = PairingFixture.Record(device).ExpiresAt;

        // 设备闲置 10 天后再出现一次：活跃天数只有 1，且最近活动已超出 2 天，不续签。
        f.Advance(TimeSpan.FromDays(10));
        f.Service.RecordActivity(device.UserId);

        var record = PairingFixture.Record(device);
        Assert.Equal(initialExpiry, record.ExpiresAt);
        Assert.Equal(0, record.LastRenewedAt);
        Assert.Equal(1, record.ActiveDayCount);
    }

    [Fact]
    public void Renovated_after_cooldown_but_not_on_every_request()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 8);

        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        var afterFirstRenew = PairingFixture.Record(device).ExpiresAt;

        // 同一天内继续请求：仍在 12 小时冷却内，不应当再次延长。
        f.Advance(TimeSpan.FromHours(2));
        f.Service.RecordActivity(device.UserId);
        Assert.Equal(afterFirstRenew, PairingFixture.Record(device).ExpiresAt);
    }

    [Fact]
    public void Returning_after_a_three_day_gap_does_not_renew_on_the_second_request()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 12);
        var initialExpiry = PairingFixture.Record(device).ExpiresAt;

        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        // 闲置 4 天后恢复使用：中断前有活跃日记录，但这是一次新的使用段，不应续签。
        f.Advance(TimeSpan.FromDays(4));
        f.Service.RecordActivity(device.UserId);
        Assert.Equal(initialExpiry, PairingFixture.Record(device).ExpiresAt);

        // 61 秒后的第二次请求仍属于同一恢复日，活跃天数只有 1，不应被误判为规律使用。
        f.Advance(TimeSpan.FromSeconds(61));
        f.Service.RecordActivity(device.UserId);
        var record = PairingFixture.Record(device);
        Assert.Equal(initialExpiry, record.ExpiresAt);
        Assert.Equal(1, record.ActiveDayCount);
    }

    [Fact]
    public void Revoked_device_never_renews()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 8);
        var initialExpiry = PairingFixture.Record(device).ExpiresAt;

        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        Assert.True(f.Service.Revoke(device.DeviceId).Code == 200);
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);

        var record = PairingFixture.Record(device);
        Assert.True(record.Revoked);
        Assert.Equal(initialExpiry, record.ExpiresAt);
    }

    [Fact]
    public void Lease_is_not_renewed_while_far_from_expiry()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, ttlDays: 30);
        var initialExpiry = PairingFixture.Record(device).ExpiresAt;

        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);
        f.Advance(TimeSpan.FromDays(1));
        f.Service.RecordActivity(device.UserId);

        // 剩余约 28 天，未进入到期前 7 天窗口，不续签。
        Assert.Equal(initialExpiry, PairingFixture.Record(device).ExpiresAt);
    }

    [Fact]
    public void Child_lease_never_outlives_its_issuer()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var parent = f.Pair(admin, ttlDays: 30);
        var parentUser = f.UserOf(parent);
        var payload = f.NewPayload(parentUser, ttlDays: 30);
        var (code, message, data) = f.RedeemPayload(payload, "child-fp");
        Assert.True(code == 200, message);

        var parentExpiry = PairingFixture.Record(parent).ExpiresAt;
        var childRecord = PairingFixture.Records().Single(d => d.DeviceId == data.GetProperty("deviceId").GetString());
        Assert.True(childRecord.ExpiresAt <= parentExpiry);
    }
}
