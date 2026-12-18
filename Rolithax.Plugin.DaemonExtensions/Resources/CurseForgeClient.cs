using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Resources;

/// <summary>
/// MSLAPI 公共 CurseForge 令牌：GET /v4/software/cf_token 返回 Base64 文本，解码后仅作为 x-api-key 请求头发送。
/// 令牌只在内存中缓存约 12 小时；401/403 时显式失效并重新获取。任何错误信息都不回显令牌或原始响应。
/// </summary>
internal sealed class CurseForgePublicTokenProvider
{
    internal const string TokenEndpoint = "https://api.mslmc.cn/v4/software/cf_token";
    internal static readonly TimeSpan TokenTtl = TimeSpan.FromHours(12);

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateGate = new();
    private string? _token;
    private DateTimeOffset _fetchedAt;

    public CurseForgePublicTokenProvider(HttpClient http, Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<string> GetTokenAsync(CancellationToken token, bool forceRefresh = false)
    {
        if (!forceRefresh && TryGetFreshToken(out var cached)) return cached;
        await _gate.WaitAsync(token);
        try
        {
            if (!forceRefresh && TryGetFreshToken(out cached)) return cached;
            var fetched = await FetchAsync(token);
            lock (_stateGate)
            {
                _token = fetched;
                _fetchedAt = _clock();
            }
            return fetched;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Invalidate(string? used = null)
    {
        lock (_stateGate)
        {
            if (used is null || string.Equals(_token, used, StringComparison.Ordinal))
            {
                _token = null;
                _fetchedAt = default;
            }
        }
    }

    private bool TryGetFreshToken(out string token)
    {
        lock (_stateGate)
        {
            if (_token is { Length: > 0 } cached && _clock() - _fetchedAt < TokenTtl)
            {
                token = cached;
                return true;
            }
        }
        token = string.Empty;
        return false;
    }

    private async Task<string> FetchAsync(CancellationToken token)
    {
        var uri = ResourceMirrors.ValidateMslApiUrl(TokenEndpoint);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new InvalidDataException("获取 CurseForge 公共令牌失败：MSLAPI 令牌服务暂不可用，请稍后重试", error);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"获取 CurseForge 公共令牌失败：MSLAPI 返回 HTTP {(int)response.StatusCode}");
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is JsonException or IOException or HttpRequestException or OperationCanceledException)
            {
                throw new InvalidDataException("获取 CurseForge 公共令牌失败：MSLAPI 响应格式无效", error);
            }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("获取 CurseForge 公共令牌失败：MSLAPI 响应格式无效");
                if (root.TryGetProperty("code", out var code))
                {
                    int? codeValue = code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var parsed) ? parsed : null;
                    if (codeValue != 200)
                    {
                        var suffix = codeValue.HasValue ? $"（code={codeValue}）" : "（响应 code 无效）";
                        throw new InvalidDataException($"获取 CurseForge 公共令牌失败：MSLAPI 返回错误{suffix}");
                    }
                }
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("获取 CurseForge 公共令牌失败：MSLAPI 未返回公共令牌");
                var decoded = DecodeToken(data.GetString());
                if (decoded is null)
                    throw new InvalidDataException("CurseForge 公共令牌无效（解码失败或为空），请稍后重试");
                return decoded;
            }
        }
    }

    internal static string? DecodeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var compact = new string(raw.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
        if (compact.Length == 0) return null;
        var padded = compact + new string('=', (4 - compact.Length % 4) % 4);
        try
        {
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Trim();
            if (value.Length == 0 || value.Any(char.IsControl)) return null;
            return value;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// CurseForge 元数据客户端：MCIM 镜像优先，失败回退官方 API；两者都只使用 MSLAPI 公共令牌（不需要个人 Key）。
/// 401/403 时使当前令牌失效并刷新后重试一次，再进行路由回退；错误只报告路由与状态码，不含令牌。
/// </summary>
internal sealed class CurseForgeClient
{
    internal const string MirrorBase = "https://mod.mcimirror.top/curseforge/v1/";
    internal const string OfficialBase = "https://api.curseforge.com/v1/";

    private readonly HttpClient _http;
    private readonly CurseForgePublicTokenProvider _tokens;

    public CurseForgeClient(HttpClient http, CurseForgePublicTokenProvider tokens)
    {
        _http = http;
        _tokens = tokens;
    }

    public Task<JsonDocument> GetModAsync(long projectId, CancellationToken token) =>
        GetAsync($"mods/{projectId}", token);

    public Task<JsonDocument> GetFileAsync(long projectId, long fileId, CancellationToken token) =>
        GetAsync($"mods/{projectId}/files/{fileId}", token);

    private async Task<JsonDocument> GetAsync(string relativePath, CancellationToken token)
    {
        var failures = new List<string>();
        foreach (var (name, baseUrl) in new[] { ("CurseForge 镜像", MirrorBase), ("CurseForge 官方 API", OfficialBase) })
        {
            var refreshed = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var url = ResourceMirrors.ValidateCurseForgeApiUrl(baseUrl + relativePath);
                var apiKey = await _tokens.GetTokenAsync(token, forceRefresh: refreshed);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                HttpResponseMessage response;
                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
                {
                    failures.Add($"{name}网络连接失败");
                    break;
                }
                using (response)
                {
                    var status = (int)response.StatusCode;
                    if (response.IsSuccessStatusCode)
                    {
                        try
                        {
                            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception error) when (error is JsonException or IOException or HttpRequestException or OperationCanceledException)
                        {
                            failures.Add($"{name}响应格式无效");
                            break;
                        }
                    }
                    if (status is 401 or 403 && !refreshed)
                    {
                        _tokens.Invalidate(apiKey);
                        refreshed = true;
                        continue;
                    }
                    failures.Add($"{name}请求失败（HTTP {status}）");
                    break;
                }
            }
        }
        throw new InvalidDataException($"获取 CurseForge 元数据失败：{string.Join("；", failures)}");
    }
}
