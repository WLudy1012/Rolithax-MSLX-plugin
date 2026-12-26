using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using MSLX.SDK.Attributes;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Pairing;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>
/// Schema Web 端点：前缀 /api/plugin/mslx-plugin-rolithax/schema/web。统一 {code,message,data} 信封；
/// 普通登录凭据鉴权，实例接口逐次校验 server:{id} 资源权限，库/源/安装变更仅 admin。
/// </summary>
internal static class SchemaWebEndpoints
{
    private const int JsonBodyLimit = 64 * 1024;
    // 文件写入/上传的内容放在 JSON 字符串中：256 KiB 文本最坏约 1.5 MiB 转义、二进制 base64 约 350 KiB；留足余量。
    private const int FileActionJsonBodyLimit = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 16,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
    private static readonly JsonSerializerOptions EnvelopeJson = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 64,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void Map(RouteGroupBuilder group, SchemaWebRuntime runtime, FeatureSettings? features = null)
    {
        group.RequireAuthorization();
        group.AddEndpointFilter(async (context, next) =>
        {
            var principal = context.HttpContext.User;
            var id = principal.FindFirst("UserId")?.Value;
            if (string.IsNullOrWhiteSpace(id)) return Fail(403, "需要普通 Daemon 凭据");
            if (principal.HasClaim(claim => claim.Type == "Scope") &&
                context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<AllowTokenScopeAttribute>() is null)
                return Fail(403, "需要普通 Daemon 凭据");
            return await next(context);
        });

        // ---- 能力 ----
        group.MapGet("/capabilities", Wrap(context => Ok(runtime.Capabilities())));

        // ---- 插件中心 ----
        group.MapGet("/sources", Wrap(context => Ok(runtime.Sources())));
        group.MapPut("/sources", Wrap(async context =>
        {
            var request = await ReadJsonAsync<SchemaWebSourcesRequest>(context);
            return Ok(runtime.SetSources(request.Sources));
        })).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapGet("/catalog", Wrap(async context =>
        {
            var source = context.Request.Query["source"].ToString();
            return Ok(await runtime.CatalogAsync(source, context.RequestAborted));
        }));

        group.MapGet("/installed", Wrap(context => Ok(new { installed = runtime.Installed() })));

        group.MapPost("/install", Wrap(async context =>
        {
            var request = await ReadJsonAsync<SchemaWebInstallRequest>(context);
            var installed = await runtime.InstallAsync(request.Source, request.Id, context.RequestAborted);
            return Ok(new SchemaWebInstalledResponse(installed));
        })).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapPost("/import", Wrap(async context =>
        {
            var temp = await SaveMultipartFileAsync(context, runtime);
            try
            {
                var installed = await runtime.ImportAsync(temp, context.RequestAborted);
                return Ok(new SchemaWebInstalledResponse(installed));
            }
            finally { TryDelete(temp); }
        })).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        group.MapDelete("/installed/{id}", Wrap((HttpContext context) =>
        {
            var id = context.Request.RouteValues["id"]?.ToString() ?? "";
            var result = runtime.Uninstall(id);
            return Ok(new SchemaWebOkResponse(result.Ok));
        })).RequireAuthorization(new AuthorizeAttribute { Roles = "admin" });

        // ---- 实例与面板 ----
        group.MapGet("/instances", Wrap(context =>
        {
            var userId = context.User.FindFirst("UserId")!.Value;
            return Ok(runtime.Instances(userId));
        }));

        group.MapGet("/instances/{id:int}/panel", Wrap((HttpContext context) =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            return error ?? Ok(runtime.Panel(userId, id, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/preflight", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebPreflightRequest>(context);
            if (string.IsNullOrWhiteSpace(request.PluginId)) throw new SchemaWebException(400, "缺少 pluginId。");
            return Ok(runtime.Preflight(userId, id, request.PluginId, request.Digest, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/bind", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebBindRequest>(context);
            if (string.IsNullOrWhiteSpace(request.PluginId)) throw new SchemaWebException(400, "缺少 pluginId。");
            return Ok(runtime.Bind(userId, id, request.PluginId, request.Grants, request.AcceptUnknown ?? false, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/unbind", Wrap((HttpContext context) =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            return error ?? Ok(runtime.Unbind(userId, id, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/reset", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebResetRequest>(context, optional: true);
            return Ok(runtime.Reset(userId, id, request?.ExpectedRevision, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/gap", Wrap((HttpContext context) =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            return error ?? Ok(runtime.Gap(userId, id, context.RequestAborted));
        }));

        // ---- 命令（两步确认） ----
        group.MapPost("/instances/{id:int}/prepare-command", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebPrepareCommandRequest>(context);
            return Ok(runtime.PrepareCommand(userId, id, request.ActionId, request.Arguments, request.ExpectedRevision, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/command", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebCommandRequest>(context);
            return Ok(runtime.Command(userId, id, request.ActionId, request.Arguments, request.ExpectedRevision, request.ConfirmedCommand,
                context.RequestAborted));
        }));

        // ---- 动作 ----
        group.MapPost("/instances/{id:int}/actions/prepare", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebPrepareActionRequest>(context);
            return Ok(runtime.PrepareAction(userId, id, request.ActionId, request.ExpectedRevision, context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/actions/host-task", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebHostTaskRequest>(context);
            return Ok(await runtime.HostTaskAsync(userId, id, request.ActionId, request.ExpectedRevision, request.TaskId,
                context.RequestAborted));
        }));

        group.MapPost("/instances/{id:int}/actions/file", Wrap(async context =>
        {
            var id = RouteId(context);
            var error = Instance(context, id, out var userId);
            if (error is not null) return error;
            var request = await ReadJsonAsync<SchemaWebFileActionRequest>(context, limit: FileActionJsonBodyLimit);
            return Ok(runtime.FileAction(userId, id, request, context.RequestAborted));
        }));

        // ---- 媒体（GET/HEAD；允许 media/download 降权凭据） ----
        group.MapMethods("/media/{digest}/{assetId}", ["GET", "HEAD"], Wrap((HttpContext context) =>
        {
            var digest = context.Request.RouteValues["digest"]?.ToString() ?? "";
            var assetId = context.Request.RouteValues["assetId"]?.ToString() ?? "";
            var media = runtime.ResolveMedia(digest, assetId);
            if (media is null) return Fail(404, "媒体资源不存在。");
            context.Response.Headers.CacheControl = "private, max-age=300";
            return Results.File(media.Path, media.Asset.MediaType, enableRangeProcessing: true);
        })).WithMetadata(new AllowTokenScopeAttribute(TokenScopes.Media, TokenScopes.Download));
    }

    // ------------------------------------------------------------------ 通用

    private static int RouteId(HttpContext context) =>
        int.TryParse(context.Request.RouteValues["id"]?.ToString(), out var id) ? id : 0;

    private static IResult? Instance(HttpContext context, int id, out string userId)
    {
        userId = context.User.FindFirst("UserId")?.Value ?? "";
        if (string.IsNullOrWhiteSpace(userId)) return Fail(403, "需要普通 Daemon 凭据");
        if (id <= 0) return Fail(400, "实例编号无效");
        var config = global::MSLX.SDK.MSLX.Config;
        if (!config.Users.HasResourcePermission(userId, "server", id)) return Fail(403, "没有该实例的访问权限");
        return config.Servers.GetServer((uint)id) is null ? Fail(404, "实例不存在") : null;
    }

    private static async Task<T> ReadJsonAsync<T>(HttpContext context, bool optional = false, int limit = JsonBodyLimit) where T : class
    {
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            if (memory.Length + read > limit) throw new SchemaWebException(413, "请求体超过大小限制。");
            memory.Write(buffer, 0, read);
        }
        if (memory.Length == 0)
        {
            if (optional) return null!;
            throw new SchemaWebException(400, "请求体不能为空。");
        }
        try
        {
            return JsonSerializer.Deserialize<T>(memory.ToArray(), RequestJson) ?? throw new SchemaWebException(400, "请求体无效。");
        }
        catch (JsonException)
        {
            throw new SchemaWebException(400, "请求体 JSON 无效。");
        }
    }

    private static async Task<string> SaveMultipartFileAsync(HttpContext context, SchemaWebRuntime runtime)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType ?? "", out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new SchemaWebException(400, "导入请求必须使用 multipart/form-data。");
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value ?? "";
        if (boundary.Length == 0) throw new SchemaWebException(400, "multipart boundary 无效。");

        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false })
            sizeFeature.MaxRequestBodySize = SchemaPackageReader.BundleLimit + 2L * 1024 * 1024;

        var directory = SchemaFileSandbox.Resolve(runtime.StorageRoot, ["imports"], allowRoot: false);
        Directory.CreateDirectory(directory);
        var temp = SchemaFileSandbox.Resolve(directory, [Guid.NewGuid().ToString("N") + ".zip"], allowRoot: false);
        var keep = false;
        try
        {
            var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = SchemaPackageReader.BundleLimit };
            var found = false;
            long total = 0;
            long otherFields = 0;
            var sections = 0;
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(context.RequestAborted)) is not null)
            {
                if (++sections > 32) throw new SchemaWebException(400, "表单字段过多。");
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                    throw new SchemaWebException(400, "导入表单字段无效。");
                if (!disposition.DispositionType.Equals("form-data") ||
                    !string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, "file", StringComparison.Ordinal))
                {
                    var ignored = new byte[8192];
                    int length;
                    while ((length = await section.Body.ReadAsync(ignored, context.RequestAborted)) > 0)
                    {
                        otherFields += length;
                        if (otherFields > 2L * 1024 * 1024)
                            throw new SchemaWebException(413, "导入请求过大。");
                    }
                    continue;
                }
                if (found) throw new SchemaWebException(400, "只允许一个 file 字段。");
                await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, true);
                var buffer = new byte[65_536];
                int read;
                while ((read = await section.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
                {
                    total += read;
                    if (total > SchemaPackageReader.BundleLimit) throw new SchemaWebException(413, "导入文件不能超过 128 MiB。");
                    await output.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                }
                found = true;
            }
            if (!found) throw new SchemaWebException(400, "缺少 multipart 字段 file。");
            if (total == 0) throw new SchemaWebException(400, "导入文件为空。");
            keep = true;
            return temp;
        }
        catch (InvalidDataException)
        {
            throw new SchemaWebException(413, "导入文件不能超过 128 MiB，或 multipart 格式无效。");
        }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            throw new SchemaWebException(413, "导入文件不能超过 128 MiB。");
        }
        finally
        {
            if (!keep) TryDelete(temp);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static Func<HttpContext, Task<IResult>> Wrap(Func<HttpContext, Task<IResult>> handler) => async context =>
    {
        try
        {
            return await handler(context);
        }
        catch (SchemaWebException error)
        {
            return Fail(error.Status, error.Message);
        }
        catch (SchemaRuntimeUnavailableException error)
        {
            return Fail(501, error.Message);
        }
        catch (NativeSchemaException error)
        {
            return Fail(409, Readable(error.Message, "Schema 引擎拒绝了请求。"));
        }
        catch (OperationCanceledException)
        {
            return context.RequestAborted.IsCancellationRequested ? Results.Empty : Fail(502, "上游请求超时，请稍后重试。");
        }
        catch (InvalidDataException error)
        {
            return Fail(422, Readable(error.Message, "请求数据校验失败。"));
        }
        catch (ArgumentException error)
        {
            return Fail(400, Readable(error.Message, "请求参数无效。"));
        }
        catch (JsonException)
        {
            return Fail(400, "请求体 JSON 无效。");
        }
        catch (HttpRequestException error)
        {
            return Fail(502, "插件源或下载失败：" + Readable(error.Message, "上游不可用"));
        }
        catch (TimeoutException)
        {
            return Fail(502, "插件源或下载超时，请稍后重试。");
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return Fail(502, "下载内容或签名校验失败。");
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(403, "没有访问该资源的权限。");
        }
        catch (IOException error)
        {
            return Fail(502, "文件读写或下载失败：" + Readable(error.Message, "IO 错误"));
        }
        catch (Exception error)
        {
            LogError(error);
            return Fail(500, "服务器内部错误。");
        }
    };

    private static Func<HttpContext, Task<IResult>> Wrap(Func<HttpContext, IResult> handler) =>
        Wrap(context => Task.FromResult(handler(context)));

    private static string Readable(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message)) return fallback;
        var cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length <= 300 ? cleaned : cleaned[..300] + "…";
    }

    private static void LogError(Exception error)
    {
        try
        {
            global::MSLX.SDK.MSLX.Logger.Error($"[SchemaWeb] 未处理异常：{error.GetType().Name}: {error.Message}");
        }
        catch { /* 日志不可用不影响响应 */ }
    }

    private static IResult Ok(object data) => Results.Json(new { code = 200, message = "ok", data }, EnvelopeJson);

    private static IResult Fail(int code, string message) => Results.Json(new { code, message }, EnvelopeJson, statusCode: code);
}
