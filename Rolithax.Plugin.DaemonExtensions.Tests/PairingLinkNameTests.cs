using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MSLX.SDK.Models;
using Newtonsoft.Json.Linq;
using Rolithax.Plugin.DaemonExtensions.Pairing;

namespace Rolithax.Plugin.DaemonExtensions.Tests;

internal static class LinkNameTestHelpers
{
    public static (string Payload, JsonElement Data) CreatePayload(
        PairingFixture fixture, UserInfo creator, string? linkName = null, string? deviceNameHint = null)
    {
        var (code, message, data) = fixture.Service.CreateCode(new CreateCodeRequest
        {
            Scope = "full",
            LinkName = linkName,
            DeviceNameHint = deviceNameHint,
        }, creator);
        Assert.True(code == 200, message);
        var json = PairingFixture.Json(data);
        return (json.GetProperty("payload").GetString()!, json);
    }

    public static PairedDevice Redeem(PairingFixture fixture, string payload, string fingerprint, string deviceName = "phone")
    {
        var (code, message, data) = fixture.RedeemPayload(payload, fingerprint, deviceName: deviceName);
        Assert.True(code == 200, message);
        return new PairedDevice(
            data.GetProperty("apiKey").GetString()!,
            data.GetProperty("deviceId").GetString()!,
            data.GetProperty("userId").GetString()!);
    }
}

/// <summary>自定义链接名称：出码保存、兑换优先级与回退、设备列表字段。</summary>
public class LinkNameCreateAndRedeemTests
{
    [Fact]
    public void Create_code_sanitizes_saves_and_returns_link_name()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");

        var (payload, data) = LinkNameTestHelpers.CreatePayload(f, admin, "  我的 客厅\t电脑 \u0007");
        Assert.Equal("我的 客厅 电脑", data.GetProperty("linkName").GetString());
        Assert.NotEmpty(payload);

        var (code, message, redeemData) = f.RedeemPayload(payload, "fp-1", deviceName: "Pixel 9 Pro");
        Assert.True(code == 200, message);
        Assert.Equal("我的 客厅 电脑", redeemData.GetProperty("linkName").GetString());

        var device = new PairedDevice(
            redeemData.GetProperty("apiKey").GetString()!,
            redeemData.GetProperty("deviceId").GetString()!,
            redeemData.GetProperty("userId").GetString()!);
        var record = PairingFixture.Record(device);
        Assert.Equal("我的 客厅 电脑", record.Name);
        Assert.Equal("Pixel 9 Pro", record.DeviceName);
        var user = f.UserOf(device);
        Assert.Equal("配对设备 我的 客厅 电脑", user.Name);
        Assert.Matches("^pair_d[0-9a-z]{10}$", user.Username);
        Assert.True(f.Service.IsCredentialActive(device.UserId));

        var (listCode, _, listData) = f.Service.ListDevices();
        Assert.Equal(200, listCode);
        var item = PairingFixture.Json(listData).EnumerateArray().Single();
        // 字段仍名 name，值为链接名称；原始设备名不对外展示。
        Assert.Equal("我的 客厅 电脑", item.GetProperty("name").GetString());
        Assert.False(item.TryGetProperty("deviceName", out _));
    }

    [Fact]
    public void Redeem_falls_back_to_device_name_when_code_has_no_link_name()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");

        var (payload, data) = LinkNameTestHelpers.CreatePayload(f, admin);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("linkName").ValueKind);

        var (code, message, redeemData) = f.RedeemPayload(payload, "fp-fallback", deviceName: "  Pixel 9  ");
        Assert.True(code == 200, message);
        Assert.Equal("Pixel 9", redeemData.GetProperty("linkName").GetString());

        var device = new PairedDevice(
            redeemData.GetProperty("apiKey").GetString()!,
            redeemData.GetProperty("deviceId").GetString()!,
            redeemData.GetProperty("userId").GetString()!);
        var record = PairingFixture.Record(device);
        Assert.Equal("Pixel 9", record.Name);
        Assert.Equal("Pixel 9", record.DeviceName);
        Assert.Equal("配对设备 Pixel 9", f.UserOf(device).Name);

        var (_, _, listData) = f.Service.ListDevices();
        var item = PairingFixture.Json(listData).EnumerateArray().Single();
        Assert.Equal("Pixel 9", item.GetProperty("name").GetString());
    }

    [Fact]
    public void Legacy_device_name_hint_is_used_only_when_link_name_is_missing_or_blank()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");

        var (legacyPayload, legacyData) = LinkNameTestHelpers.CreatePayload(f, admin, deviceNameHint: "旧客户端设备");
        Assert.Equal("旧客户端设备", legacyData.GetProperty("linkName").GetString());
        var legacy = LinkNameTestHelpers.Redeem(f, legacyPayload, "fp-legacy", "Pixel");
        Assert.Equal("旧客户端设备", PairingFixture.Record(legacy).Name);

        var (bothPayload, bothData) = LinkNameTestHelpers.CreatePayload(f, admin, "新链接名", "旧提示");
        Assert.Equal("新链接名", bothData.GetProperty("linkName").GetString());
        var both = LinkNameTestHelpers.Redeem(f, bothPayload, "fp-both", "Pixel");
        Assert.Equal("新链接名", PairingFixture.Record(both).Name);

        var (blankPayload, blankData) = LinkNameTestHelpers.CreatePayload(f, admin, " \t\u0007 ", "旧提示回退");
        Assert.Equal("旧提示回退", blankData.GetProperty("linkName").GetString());
        var blank = LinkNameTestHelpers.Redeem(f, blankPayload, "fp-blank", "Pixel");
        Assert.Equal("旧提示回退", PairingFixture.Record(blank).Name);
    }

    [Fact]
    public void Overlong_link_name_is_truncated_by_code_point_on_create()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");

        var chinese = new string('长', 60);
        var (payload, data) = LinkNameTestHelpers.CreatePayload(f, admin, chinese);
        var stored = data.GetProperty("linkName").GetString()!;
        Assert.Equal(48, PairingService.RuneCount(stored));
        Assert.Equal(new string('长', 48), stored);
        var device = LinkNameTestHelpers.Redeem(f, payload, "fp-long", "Pixel");
        Assert.Equal(new string('长', 48), PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 " + new string('长', 48), f.UserOf(device).Name);

        // emoji 按码点截断，不能把代理对截成半个字符。
        var emojis = string.Concat(Enumerable.Repeat("😀", 50));
        var (emojiPayload, emojiData) = LinkNameTestHelpers.CreatePayload(f, admin, emojis);
        var emojiStored = emojiData.GetProperty("linkName").GetString()!;
        Assert.Equal(string.Concat(Enumerable.Repeat("😀", 48)), emojiStored);
        Assert.Equal(48, PairingService.RuneCount(emojiStored));
        var emojiDevice = LinkNameTestHelpers.Redeem(f, emojiPayload, "fp-emoji", "Pixel");
        Assert.Equal(emojiStored, PairingFixture.Record(emojiDevice).Name);
        Assert.Equal("配对设备 " + emojiStored, f.UserOf(emojiDevice).Name);
    }

    [Fact]
    public void Empty_or_control_only_link_name_is_treated_as_unspecified()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");

        var (payload, data) = LinkNameTestHelpers.CreatePayload(f, admin, " \t\r\n\u0000\u0007\u009f ");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("linkName").ValueKind);

        var device = LinkNameTestHelpers.Redeem(f, payload, "fp-empty", "Pixel 9");
        Assert.Equal("Pixel 9", PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 Pixel 9", f.UserOf(device).Name);
    }

    [Fact]
    public void Ordinary_user_can_also_name_a_limited_code_link()
    {
        using var f = new PairingFixture();
        var bob = TestHost.AddUser("bob", "user", "server:1", "server:2");

        var (code, message, data) = f.Service.CreateCode(new CreateCodeRequest
        {
            Scope = "full", // 普通用户强制 limited，链接名称仍应生效
            Resources = new List<string> { "server:2" },
            LinkName = "访客手机",
        }, bob);
        Assert.True(code == 200, message);
        var created = PairingFixture.Json(data);
        Assert.Equal("limited", created.GetProperty("scope").GetString());
        Assert.Equal("访客手机", created.GetProperty("linkName").GetString());

        var payload = created.GetProperty("payload").GetString()!;
        var (redeemCode, redeemMessage, redeemData) = f.RedeemPayload(payload, "fp-guest", deviceName: "Unknown Phone");
        Assert.True(redeemCode == 200, redeemMessage);
        var device = new PairedDevice(
            redeemData.GetProperty("apiKey").GetString()!,
            redeemData.GetProperty("deviceId").GetString()!,
            redeemData.GetProperty("userId").GetString()!);
        Assert.Equal("user", redeemData.GetProperty("role").GetString());
        Assert.Equal("访客手机", PairingFixture.Record(device).Name);
        Assert.Equal("访客手机", redeemData.GetProperty("linkName").GetString());
        Assert.Equal("配对设备 访客手机", f.UserOf(device).Name);
        Assert.Equal(new[] { "server:1", "server:2" }, f.UserOf(device).Resources);
    }
}

/// <summary>管理员重命名：同步设备记录与配对用户显示名、校验、错误语义与审计原名保留。</summary>
public class LinkNameRenameServiceTests
{
    [Fact]
    public void Rename_updates_record_and_paired_user_and_keeps_credentials()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin, fingerprint: "fp-rename");
        var before = f.UserOf(device);
        var beforeUsername = before.Username;
        var beforePassword = before.PasswordHash;
        var beforeRole = before.Role;
        var beforeResources = before.Resources.ToList();
        var beforeApiKey = before.ApiKey;

        var (code, message, data) = f.Service.RenameDevice(device.DeviceId, "  书房\t电脑 \u0007", "admin-1");
        Assert.True(code == 200, message);
        var json = PairingFixture.Json(data);
        Assert.Equal(device.DeviceId, json.GetProperty("deviceId").GetString());
        Assert.Equal("书房 电脑", json.GetProperty("linkName").GetString());

        var record = PairingFixture.Record(device);
        Assert.Equal("书房 电脑", record.Name);
        Assert.Equal("phone", record.DeviceName);
        var after = f.UserOf(device);
        Assert.Equal("配对设备 书房 电脑", after.Name);
        Assert.Equal(beforeUsername, after.Username);
        Assert.Equal(beforePassword, after.PasswordHash);
        Assert.Equal(beforeRole, after.Role);
        Assert.Equal(beforeResources, after.Resources);
        Assert.Equal(beforeApiKey, after.ApiKey);
        Assert.NotNull(TestHost.Users.GetUserByApiKey(device.ApiKey));
        Assert.True(f.Service.IsCredentialActive(device.UserId));

        var (listCode, _, listData) = f.Service.ListDevices();
        Assert.Equal(200, listCode);
        var item = PairingFixture.Json(listData).EnumerateArray()
            .Single(x => x.GetProperty("deviceId").GetString() == device.DeviceId);
        Assert.Equal("书房 电脑", item.GetProperty("name").GetString());
        Assert.False(item.TryGetProperty("deviceName", out _));

        // 支持 Unicode 码点边界：48 个 emoji 可保存。
        var emojis = string.Concat(Enumerable.Repeat("😀", 48));
        Assert.Equal(200, f.Service.RenameDevice(device.DeviceId, emojis).Code);
        Assert.Equal(emojis, PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 " + emojis, f.UserOf(device).Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    [InlineData("\u0000\u0007\u009f")]
    public void Rename_rejects_empty_or_control_only_names(string? badName)
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin);

        var (code, message, data) = f.Service.RenameDevice(device.DeviceId, badName);
        Assert.Equal(400, code);
        Assert.Contains("不能为空", message);
        Assert.Null(data);
        Assert.Equal("phone", PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 phone", f.UserOf(device).Name);
    }

    [Fact]
    public void Rename_enforces_length_limit_without_mutating_on_failure()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin);

        var (code, message, data) = f.Service.RenameDevice(device.DeviceId, new string('长', 49));
        Assert.Equal(400, code);
        Assert.Contains("48", message);
        Assert.Null(data);
        Assert.Equal("phone", PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 phone", f.UserOf(device).Name);

        Assert.Equal(400, f.Service.RenameDevice(device.DeviceId, string.Concat(Enumerable.Repeat("😀", 49))).Code);
        Assert.Equal("phone", PairingFixture.Record(device).Name);

        // 48 字恰好允许，且前后空白不占字数。
        var exact = "  " + new string('长', 48) + "  ";
        var (okCode, okMessage, okData) = f.Service.RenameDevice(device.DeviceId, exact);
        Assert.True(okCode == 200, okMessage);
        Assert.Equal(new string('长', 48), PairingFixture.Json(okData).GetProperty("linkName").GetString());
        Assert.Equal(new string('长', 48), PairingFixture.Record(device).Name);
        Assert.Equal("配对设备 " + new string('长', 48), f.UserOf(device).Name);
    }

    [Fact]
    public void Rename_returns_404_for_unknown_device()
    {
        using var f = new PairingFixture();

        var (code, message, data) = f.Service.RenameDevice("dmissingdev", "新名称");
        Assert.Equal(404, code);
        Assert.Contains("未找到", message);
        Assert.Null(data);
    }

    [Fact]
    public void Rename_rejects_revoked_and_expired_devices()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var revoked = f.Pair(admin);
        Assert.Equal(200, f.Service.Revoke(revoked.DeviceId).Code);

        var (revokedCode, revokedMessage, _) = f.Service.RenameDevice(revoked.DeviceId, "改名");
        Assert.Equal(409, revokedCode);
        Assert.Contains("已撤销", revokedMessage);
        Assert.Equal("phone", PairingFixture.Record(revoked).Name);

        var expiring = f.Pair(admin, ttlDays: 2);
        f.Advance(TimeSpan.FromDays(2) + TimeSpan.FromSeconds(1));
        var (expiredCode, expiredMessage, _) = f.Service.RenameDevice(expiring.DeviceId, "改名");
        Assert.Equal(409, expiredCode);
        Assert.Contains("过期", expiredMessage);
        var record = PairingFixture.Record(expiring);
        Assert.True(record.Revoked);
        Assert.Equal("expired", record.RevokeReason);
        Assert.Equal("phone", record.Name);
        Assert.Null(TestHost.Users.GetUserById(expiring.UserId));
    }

    [Fact]
    public void Rename_returns_409_when_paired_user_is_missing()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var device = f.Pair(admin);
        Assert.True(TestHost.Users.DeleteUser(device.UserId));

        var (code, message, _) = f.Service.RenameDevice(device.DeviceId, "新名称");
        Assert.Equal(409, code);
        Assert.Contains("配对用户不存在", message);
        Assert.Equal("phone", PairingFixture.Record(device).Name);
        Assert.Null(TestHost.Users.GetUserById(device.UserId));
    }

    [Fact]
    public void Rename_only_touches_target_and_backfills_legacy_device_name()
    {
        using var f = new PairingFixture();
        var admin = TestHost.AddUser("root", "admin");
        var first = f.Pair(admin, fingerprint: "fp-a");
        var second = f.Pair(admin, fingerprint: "fp-b");

        // 模拟旧版本记录：没有单独的 deviceName，Name 与配对用户显示名都来自设备名。
        var records = PairingFixture.Records();
        var legacy = records.Single(d => d.DeviceId == first.DeviceId);
        legacy.DeviceName = null;
        legacy.Name = "旧设备名";
        var user = f.UserOf(first);
        user.Name = "配对设备 旧设备名";
        Assert.True(TestHost.Users.UpdateUser(user));
        TestHost.PluginConfig.WriteConfigKey("devices", JArray.FromObject(records));

        var (code, message, _) = f.Service.RenameDevice(first.DeviceId, "新链接名");
        Assert.True(code == 200, message);
        var updated = PairingFixture.Record(first);
        Assert.Equal("新链接名", updated.Name);
        Assert.Equal("旧设备名", updated.DeviceName);
        Assert.Equal("配对设备 新链接名", f.UserOf(first).Name);

        // 其他设备及其用户不受影响。
        var other = PairingFixture.Record(second);
        Assert.Equal("phone", other.Name);
        Assert.Equal("配对设备 phone", f.UserOf(second).Name);
    }
}

/// <summary>HTTP 层：PATCH 重命名端点的鉴权、校验、错误语义与完整配对流程。</summary>
public class LinkNameHttpTests
{
    private static async Task<(WebApplication App, string BaseUrl)> StartAppAsync(PairingFixture fixture)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, LinkNameTestAuth>("test", _ => { });
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var api = app.MapGroup(RolithaxPlugin.ApiPrefix);
        PairingEndpoints.Map(api.MapGroup("/pair"), fixture.Service, "");
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, address);
    }

    private static HttpRequestMessage PatchJson(string url, object body) =>
        new(HttpMethod.Patch, url) { Content = JsonContent.Create(body) };

    private static async Task<JsonElement> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    [Fact]
    public async Task Patch_device_name_requires_admin_and_reports_errors()
    {
        using var f = new PairingFixture();
        var root = TestHost.AddUser("root", "admin");
        var device = f.Pair(root);
        var (app, baseUrl) = await StartAppAsync(f);
        var ct = TestContext.Current.CancellationToken;
        await using (app)
        {
            var path = $"{RolithaxPlugin.ApiPrefix}/pair/devices/{device.DeviceId}/name";

            using var anon = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var anonResponse = await anon.SendAsync(PatchJson(path, new { linkName = "新名称" }), ct);
            Assert.Equal(HttpStatusCode.Unauthorized, anonResponse.StatusCode);

            using var userClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
            userClient.DefaultRequestHeaders.Add("X-Test-Role", "user");
            userClient.DefaultRequestHeaders.Add("X-Test-User", device.UserId);
            var userResponse = await userClient.SendAsync(PatchJson(path, new { linkName = "新名称" }), ct);
            Assert.Equal(HttpStatusCode.Forbidden, userResponse.StatusCode);
            Assert.Equal("phone", PairingFixture.Record(device).Name);

            using var admin = new HttpClient { BaseAddress = new Uri(baseUrl) };
            admin.DefaultRequestHeaders.Add("X-Test-Role", "admin");
            admin.DefaultRequestHeaders.Add("X-Test-User", root.Id);

            // 非法 JSON / 空名称 / 超长名称。
            var badJson = new HttpRequestMessage(HttpMethod.Patch, path)
            {
                Content = new StringContent("{bad", Encoding.UTF8, "application/json"),
            };
            var badJsonResponse = await admin.SendAsync(badJson, ct);
            Assert.Equal(HttpStatusCode.BadRequest, badJsonResponse.StatusCode);
            Assert.Equal(400, (await ReadBodyAsync(badJsonResponse, ct)).GetProperty("code").GetInt32());

            var emptyResponse = await admin.SendAsync(PatchJson(path, new { linkName = " \t\u0007 " }), ct);
            Assert.Equal(HttpStatusCode.BadRequest, emptyResponse.StatusCode);
            Assert.Contains("不能为空", (await ReadBodyAsync(emptyResponse, ct)).GetProperty("message").GetString()!);

            var longResponse = await admin.SendAsync(PatchJson(path, new { linkName = new string('长', 49) }), ct);
            Assert.Equal(HttpStatusCode.BadRequest, longResponse.StatusCode);
            Assert.Contains("48", (await ReadBodyAsync(longResponse, ct)).GetProperty("message").GetString()!);

            // 不存在的设备。
            var missingResponse = await admin.SendAsync(
                PatchJson($"{RolithaxPlugin.ApiPrefix}/pair/devices/dmissingdev/name", new { linkName = "新名称" }), ct);
            Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
            var missingBody = await ReadBodyAsync(missingResponse, ct);
            Assert.Equal(404, missingBody.GetProperty("code").GetInt32());
            Assert.Contains("未找到", missingBody.GetProperty("message").GetString()!);

            // 合法重命名。
            var okResponse = await admin.SendAsync(PatchJson(path, new { linkName = "  新 名称 " }), ct);
            Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
            var okBody = await ReadBodyAsync(okResponse, ct);
            Assert.Equal(200, okBody.GetProperty("code").GetInt32());
            Assert.Equal("新 名称", okBody.GetProperty("data").GetProperty("linkName").GetString());
            Assert.Equal(device.DeviceId, okBody.GetProperty("data").GetProperty("deviceId").GetString());
            Assert.Equal("新 名称", PairingFixture.Record(device).Name);
            Assert.Equal("配对设备 新 名称", f.UserOf(device).Name);

            // 撤销后重命名返回 409，且记录不被改写。
            Assert.Equal(200, f.Service.Revoke(device.DeviceId).Code);
            var revokedResponse = await admin.SendAsync(PatchJson(path, new { linkName = "撤销后" }), ct);
            Assert.Equal(HttpStatusCode.Conflict, revokedResponse.StatusCode);
            var revokedBody = await ReadBodyAsync(revokedResponse, ct);
            Assert.Equal(409, revokedBody.GetProperty("code").GetInt32());
            Assert.Contains("撤销", revokedBody.GetProperty("message").GetString()!);
            Assert.Equal("新 名称", PairingFixture.Record(device).Name);

            await app.StopAsync(ct);
        }
    }

    [Fact]
    public async Task Http_flow_carries_link_name_from_code_through_redeem_rename_and_list()
    {
        using var f = new PairingFixture();
        var root = TestHost.AddUser("root", "admin");
        var (app, baseUrl) = await StartAppAsync(f);
        var ct = TestContext.Current.CancellationToken;
        await using (app)
        {
            using var admin = new HttpClient { BaseAddress = new Uri(baseUrl) };
            admin.DefaultRequestHeaders.Add("X-Test-Role", "admin");
            admin.DefaultRequestHeaders.Add("X-Test-User", root.Id);

            var createResponse = await admin.PostAsJsonAsync(
                $"{RolithaxPlugin.ApiPrefix}/pair/codes",
                new { scope = "full", deviceTtlDays = 30, linkName = "  客厅\t主机  " }, ct);
            Assert.Equal(HttpStatusCode.OK, createResponse.StatusCode);
            var createBody = await ReadBodyAsync(createResponse, ct);
            Assert.Equal(200, createBody.GetProperty("code").GetInt32());
            Assert.Equal("客厅 主机", createBody.GetProperty("data").GetProperty("linkName").GetString());
            var payload = createBody.GetProperty("data").GetProperty("payload").GetString()!;

            using var anon = new HttpClient { BaseAddress = new Uri(baseUrl) };
            var redeemResponse = await anon.PostAsJsonAsync(
                $"{RolithaxPlugin.ApiPrefix}/pair/redeem",
                new { payload, deviceName = "Pixel 9 Pro", deviceFingerprint = "fp-http-flow" }, ct);
            Assert.Equal(HttpStatusCode.OK, redeemResponse.StatusCode);
            var redeemBody = await ReadBodyAsync(redeemResponse, ct);
            var deviceId = redeemBody.GetProperty("data").GetProperty("deviceId").GetString()!;
            var userId = redeemBody.GetProperty("data").GetProperty("userId").GetString()!;
            Assert.Equal("客厅 主机", redeemBody.GetProperty("data").GetProperty("linkName").GetString());
            Assert.Equal("配对设备 客厅 主机", TestHost.Users.GetUserById(userId)!.Name);

            var listBefore = await admin.GetFromJsonAsync<JsonElement>(
                $"{RolithaxPlugin.ApiPrefix}/pair/devices", ct);
            var itemBefore = listBefore.GetProperty("data").EnumerateArray()
                .Single(d => d.GetProperty("deviceId").GetString() == deviceId);
            Assert.Equal("客厅 主机", itemBefore.GetProperty("name").GetString());

            var patchResponse = await admin.SendAsync(
                PatchJson($"{RolithaxPlugin.ApiPrefix}/pair/devices/{deviceId}/name", new { linkName = "书房链接" }), ct);
            Assert.Equal(HttpStatusCode.OK, patchResponse.StatusCode);
            var patchBody = await ReadBodyAsync(patchResponse, ct);
            Assert.Equal("书房链接", patchBody.GetProperty("data").GetProperty("linkName").GetString());
            Assert.Equal("配对设备 书房链接", TestHost.Users.GetUserById(userId)!.Name);

            var listAfter = await admin.GetFromJsonAsync<JsonElement>(
                $"{RolithaxPlugin.ApiPrefix}/pair/devices", ct);
            var itemAfter = listAfter.GetProperty("data").EnumerateArray()
                .Single(d => d.GetProperty("deviceId").GetString() == deviceId);
            Assert.Equal("书房链接", itemAfter.GetProperty("name").GetString());
            Assert.False(itemAfter.TryGetProperty("deviceName", out _));

            await app.StopAsync(ct);
        }
    }

    private sealed class LinkNameTestAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var role = Request.Headers["X-Test-Role"].ToString();
            if (role is not ("admin" or "user")) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, "test"),
                new(ClaimTypes.Role, role),
            };
            var userId = Request.Headers["X-Test-User"].ToString();
            if (!string.IsNullOrEmpty(userId)) claims.Add(new Claim("UserId", userId));
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
