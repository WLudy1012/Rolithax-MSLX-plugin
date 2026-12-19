using System.Text.Json.Serialization;

namespace Rolithax.Plugin.DaemonExtensions.Pairing;

/// <summary>扫码配对载荷（二维码内容，前缀 mslxp1: + Base64Url(JSON)）。</summary>
public sealed class PairingPayload
{
    [JsonPropertyName("v")] public int Version { get; set; } = 1;

    /// <summary>Daemon 对外地址（生成配对码时记录）。</summary>
    [JsonPropertyName("u")] public string Url { get; set; } = string.Empty;

    /// <summary>一次性配对码（Crockford Base32，8 位）。</summary>
    [JsonPropertyName("c")] public string Code { get; set; } = string.Empty;

    /// <summary>配对码过期时间（Unix 秒）。</summary>
    [JsonPropertyName("e")] public long ExpiresAt { get; set; }

    /// <summary>HMAC-SHA256(installSecret, "url|code|exp") 的 Base64Url 签名。</summary>
    [JsonPropertyName("s")] public string Signature { get; set; } = string.Empty;
}

/// <summary>生成配对码请求。</summary>
public sealed class CreateCodeRequest
{
    public string Scope { get; set; } = "full";
    public List<string> Resources { get; set; } = new();
    public int? DeviceTtlDays { get; set; }

    /// <summary>
    /// 自定义链接名称（可选，最多 48 字）。会去除首尾空白、折叠连续空白并清理控制字符；
    /// 留空时在兑换阶段回退扫码设备上报的设备名。
    /// </summary>
    public string? LinkName { get; set; }

    /// <summary>
    /// 旧版设备名提示字段，仅作为 <see cref="LinkName"/> 缺省或清洗后为空时的兼容回退；
    /// 新客户端应发送 <see cref="LinkName"/>。
    /// </summary>
    public string? DeviceNameHint { get; set; }
}

/// <summary>管理员重命名设备链接名称请求。</summary>
public sealed class RenameDeviceRequest
{
    /// <summary>新的链接名称（必填，1–48 字；去除首尾空白、折叠空白并清理控制字符）。</summary>
    public string? LinkName { get; set; }
}

public sealed class DaemonAddressRequest
{
    public string? PublicUrl { get; set; }
}

/// <summary>兑换配对码请求。</summary>
public sealed class RedeemRequest
{
    public string? Payload { get; set; }
    public string? DeviceName { get; set; }
    public string? DeviceFingerprint { get; set; }

    /// <summary>
    /// 原设备当前仍有效的 API Key。仅当它能证明属于同指纹的已配对设备时，才会替换旧设备记录；
    /// 不提供或不匹配时，新设备与现有设备并存，绝不依据指纹单独撤销他人设备。
    /// </summary>
    public string? PreviousApiKey { get; set; }
}

/// <summary>一台已配对设备的持久化记录（不含明文 API Key）。</summary>
public sealed class DeviceRecord
{
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>链接名称：设备列表展示的 <c>name</c> 与管理端重命名的对象。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>客户端兑换时上报的原始设备名，仅作审计保留，不用于列表展示；旧记录可能为空。</summary>
    public string? DeviceName { get; set; }

    public string Fingerprint { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;

    /// <summary>签发该设备配对码的用户 ID；签发者被删除、撤销或到期时，本设备授权随之失效。</summary>
    public string IssuedBy { get; set; } = string.Empty;

    public string Role { get; set; } = "user";
    public List<string> Resources { get; set; } = new();

    /// <summary>API Key 前缀（仅用于管理页展示识别，绝不存完整 Key）。</summary>
    public string ApiKeyPrefix { get; set; } = string.Empty;

    public long CreatedAt { get; set; }
    public long ExpiresAt { get; set; }
    public bool Revoked { get; set; }

    /// <summary>最近一次通过插件 API 认证的时间（Unix 秒）；用于判断使用是否规律。</summary>
    public long LastSeenAt { get; set; }

    /// <summary>最近一次自动续签时间（Unix 秒）；用于限制续签频率。</summary>
    public long LastRenewedAt { get; set; }

    /// <summary>活跃天数计数（滚动窗口内，见 ActiveDayWindowStart）。</summary>
    public int ActiveDayCount { get; set; }

    /// <summary>活跃天数统计窗口起点（Unix 秒）。</summary>
    public long ActiveDayWindowStart { get; set; }

    /// <summary>最近一个活跃自然日（Unix 天序号 = Unix 秒 / 86400），避免同一天重复计数。</summary>
    public long LastActiveDay { get; set; }

    /// <summary>撤销/过期原因：revoked / expired / replaced / issuer-removed / issuer-revoked / user-removed / plugin-unloaded。</summary>
    public string? RevokeReason { get; set; }

    public string? CreatedIp { get; set; }
}
