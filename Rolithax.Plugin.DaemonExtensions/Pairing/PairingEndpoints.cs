using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Pairing;

/// <summary>
/// 配对 API：规范前缀由插件入口传入，自动经过 Daemon 的 AuthMiddleware。
/// - GET  /config              读取已保存的 Daemon 地址和当前权限
/// - PUT  /config              保存 Daemon 地址（admin）
/// - POST /codes               按当前用户权限生成一次性配对码
/// - POST /redeem              兑换配对码（AllowAnonymous + 签名/时效/一次性/IP 限速）
/// - GET  /devices             已配对设备列表（admin，脱敏）
/// - POST /devices/{id}/revoke  撤销设备（admin，删除配对用户使 Key 立即失效）
/// - PATCH /devices/{id}/name  重命名链接名称（admin，同步设备记录与配对用户显示名）
/// </summary>
public static class PairingEndpoints
{
    private static readonly JsonSerializerOptions ResponseJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void Map(IEndpointRouteBuilder endpoints, PairingService service, string prefix,
        Schema.WorkerDeployment? workerDeployment = null)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapGet("/config", async (HttpContext ctx) =>
        {
            var user = GetCurrentUser(ctx);
            if (user == null)
            {
                await WriteAsync(ctx, 401, "用户不存在或登录已过期");
                return;
            }

            await WriteAsync(ctx, 200, "ok", service.GetConfig(IsAdmin(user), user.Id).Data);
        }).RequireAuthorization();

        group.MapPut("/config", async (HttpContext ctx) =>
        {
            var request = await ReadBodyAsync<DaemonAddressRequest>(ctx);
            if (request == null)
            {
                await WriteAsync(ctx, 400, "请求体不合法");
                return;
            }

            var result = service.SetPublicUrl(request.PublicUrl);
            await WriteAsync(ctx, result.Code, result.Message, result.Data);
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/codes", async (HttpContext ctx) =>
        {
            var request = await ReadBodyAsync<CreateCodeRequest>(ctx) ?? new CreateCodeRequest();
            var user = GetCurrentUser(ctx);
            if (user == null)
            {
                await WriteAsync(ctx, 401, "用户不存在或登录已过期");
                return;
            }

            var (code, message, data) = service.CreateCode(request, user);
            await WriteAsync(ctx, code, message, data);
        }).RequireAuthorization();

        group.MapPost("/redeem", async (HttpContext ctx) =>
        {
            var request = await ReadBodyAsync<RedeemRequest>(ctx);
            if (request == null)
            {
                await WriteAsync(ctx, 400, "请求体不合法");
                return;
            }
            var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var (code, message, data) = service.Redeem(request, clientIp);
            await WriteAsync(ctx, code, message, data);
        }).AllowAnonymous();

        group.MapGet("/devices", async (HttpContext ctx) =>
        {
            var (code, message, data) = service.ListDevices();
            await WriteAsync(ctx, code, message, data);
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/devices/{deviceId}/revoke", async (HttpContext ctx) =>
        {
            var deviceId = (string?)ctx.Request.RouteValues["deviceId"] ?? string.Empty;
            var (code, message, data) = service.Revoke(deviceId);
            await WriteAsync(ctx, code, message, data);
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPatch("/devices/{deviceId}/name", async (HttpContext ctx) =>
        {
            var request = await ReadBodyAsync<RenameDeviceRequest>(ctx);
            if (request == null)
            {
                await WriteAsync(ctx, 400, "请求体不合法");
                return;
            }
            var deviceId = (string?)ctx.Request.RouteValues["deviceId"] ?? string.Empty;
            var actorId = ctx.User?.FindFirst("UserId")?.Value;
            var (code, message, data) = service.RenameDevice(deviceId, request.LinkName, actorId);
            await WriteAsync(ctx, code, message, data);
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });
    }

    /// <summary>
    /// Worker 管理不依赖配对功能开关：配对完成后关闭 pairing 不应让管理员无法查看、更新或停止宿主机 Worker。
    /// 仍挂在插件 API 分组下，受全局设备租约过滤与管理员授权保护。
    /// </summary>
    public static void MapWorker(IEndpointRouteBuilder endpoints, WorkerDeployment workerDeployment, string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapGet("/worker", async (HttpContext ctx) =>
        {
            await WriteAsync(ctx, 200, "ok", workerDeployment.GetStatus());
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/worker/deploy", async (HttpContext ctx) =>
        {
            var (ok, message, status) = await Task.Run(workerDeployment.Deploy);
            await WriteAsync(ctx, ok ? 200 : 500, message, status);
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/worker/start", async (HttpContext ctx) =>
        {
            var (ok, message) = await Task.Run(workerDeployment.Start);
            await WriteAsync(ctx, ok ? 200 : 500, message, workerDeployment.GetStatus());
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/worker/stop", async (HttpContext ctx) =>
        {
            var (ok, message) = await Task.Run(workerDeployment.Stop);
            await WriteAsync(ctx, ok ? 200 : 500, message, workerDeployment.GetStatus());
        }).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });
    }

    private static UserInfo? GetCurrentUser(HttpContext ctx)
    {
        var userId = ctx.User?.FindFirst("UserId")?.Value;
        return string.IsNullOrWhiteSpace(userId)
            ? null
            : global::MSLX.SDK.MSLX.Config.Users.GetUserById(userId);
    }

    private static bool IsAdmin(UserInfo user) =>
        string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase);

    private static async Task<T?> ReadBodyAsync<T>(HttpContext ctx) where T : class
    {
        try
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var json = await reader.ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<T>(json, RequestJson);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteAsync(HttpContext ctx, int code, string message, object? data = null)
    {
        ctx.Response.StatusCode = code is >= 200 and < 600 ? code : 500;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var body = JsonSerializer.Serialize(new { code, message, data }, ResponseJson);
        await ctx.Response.WriteAsync(body);
    }
}
