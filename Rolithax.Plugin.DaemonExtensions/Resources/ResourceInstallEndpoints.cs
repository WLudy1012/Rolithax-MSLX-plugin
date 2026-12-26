using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MSLX.SDK.Models;
using Rolithax.Plugin.DaemonExtensions.Schema;

namespace Rolithax.Plugin.DaemonExtensions.Resources;

public sealed record ResourceInstallItem(string ProjectId, string VersionId, string Type, string Provider = "modrinth");
public sealed record ResourceInstallRequest(long InstanceId, string GameVersion, string Loader, List<ResourceInstallItem> Items);
public sealed record ResourceInstallTaskData(string Id, string Status, int Progress, string Message, List<string> InstalledFiles);

public sealed class ResourceInstallService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly ConcurrentDictionary<string, InstallJob> _jobs = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _instanceLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _jobGate = new();
    private readonly HttpClient _http;
    private readonly CurseForgeClient _curseForge;

    public ResourceInstallService() : this(Http.Client)
    {
    }

    internal ResourceInstallService(HttpClient http, Func<DateTimeOffset>? clock = null)
    {
        _http = http;
        _curseForge = new CurseForgeClient(http, new CurseForgePublicTokenProvider(http, clock));
    }

    public ResourceInstallTaskData Start(string userId, McServerInfo.ServerInfo server, ResourceInstallRequest request)
    {
        if (request.InstanceId <= 0 || request.Items is null || request.Items.Count is 0 or > 100)
            throw new ArgumentException("实例编号或资源数量无效");
        if (request.Items.Any(item => item is null || string.IsNullOrWhiteSpace(item.ProjectId) || string.IsNullOrWhiteSpace(item.VersionId)))
            throw new ArgumentException("资源项目或版本编号为空");
        if (string.IsNullOrWhiteSpace(request.GameVersion))
            throw new ArgumentException("缺少目标 Minecraft 版本，无法校验资源兼容性");
        if (string.IsNullOrWhiteSpace(request.Loader) &&
            request.Items.Any(item => item.Type is "mod" or "plugin" or "modpack"))
            throw new ArgumentException("缺少目标加载器，无法校验模组/插件/整合包兼容性");
        foreach (var item in request.Items)
        {
            var provider = NormalizeProvider(item.Provider);
            if (provider == "curseforge")
            {
                if (!string.Equals(item.Type, "mod", StringComparison.Ordinal))
                    throw new ArgumentException("CurseForge 来源仅支持安装模组（type=mod）");
                if (!CurseForgeCompatibility.TryParseId(item.ProjectId, out _) || !CurseForgeCompatibility.TryParseId(item.VersionId, out _))
                    throw new ArgumentException("CurseForge 项目编号与文件编号必须为正整数");
            }
            else if (provider != "modrinth")
            {
                throw new ArgumentException("仅支持 Modrinth 或 CurseForge 来源");
            }
        }
        if (string.IsNullOrWhiteSpace(server.Base) || !Directory.Exists(server.Base))
            throw new DirectoryNotFoundException("实例目录不存在");
        var layout = InstanceMetadata.Layout(server);
        var id = Guid.NewGuid().ToString("N");
        var job = new InstallJob(id, userId, Path.GetFullPath(server.Base), layout);
        lock (_jobGate)
        {
            PruneJobs();
            var active = _jobs.Values.Select(value => value.Snapshot()).Where(value => value.Status == "running").ToList();
            if (active.Count >= 8 || active.Count(value => _jobs.TryGetValue(value.Id, out var activeJob) && activeJob.UserId == userId) >= 2)
                throw new InvalidOperationException("安装任务过多，请等待当前任务完成");
            while (_jobs.Count >= 256)
            {
                var oldest = _jobs.Values.Where(value => value.CanPrune).OrderBy(value => value.CreatedAt).FirstOrDefault();
                if (oldest == null) throw new InvalidOperationException("安装任务记录已满，请稍后重试");
                _jobs.TryRemove(oldest.Id, out _);
            }
            _jobs[id] = job;
        }
        _ = Task.Run(() => InstallAsync(job, request));
        return job.Snapshot();
    }

    internal static string NormalizeProvider(string? provider) =>
        provider?.Trim().ToLowerInvariant() ?? string.Empty;

    private void PruneJobs()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        foreach (var (id, job) in _jobs)
            if (job.CanPrune && job.FinishedAt < cutoff) _jobs.TryRemove(id, out _);
    }

    public ResourceInstallTaskData? Get(string id, string userId, bool canManageAll = false) =>
        _jobs.TryGetValue(id, out var job) && (canManageAll || job.UserId == userId) ? job.Snapshot() : null;

    public bool Cancel(string id, string userId, bool canManageAll = false) =>
        _jobs.TryGetValue(id, out var job) && (canManageAll || job.UserId == userId) && job.Cancel();

    /// <summary>凭据撤销/失效时取消该用户所有仍在运行的安装任务，避免继续下载并提交文件。</summary>
    public bool CancelForUser(string userId)
    {
        var cancelled = false;
        foreach (var job in _jobs.Values)
        {
            if (job.UserId == userId && job.Cancel()) cancelled = true;
        }
        return cancelled;
    }

    public void Shutdown()
    {
        foreach (var job in _jobs.Values) job.Cancel();
    }

    private async Task InstallAsync(InstallJob job, ResourceInstallRequest request)
    {
        var stage = Path.Combine(job.Root, $".rolithax-install-{job.Id}");
        var pending = new List<PendingFile>();
        var committed = new List<FileChange>();
        var versions = new Dictionary<string, JsonDocument>(StringComparer.OrdinalIgnoreCase);
        var projects = new Dictionary<string, JsonDocument>(StringComparer.OrdinalIgnoreCase);
        var curseForgeFiles = new Dictionary<string, CurseForgeFileInfo>(StringComparer.Ordinal);
        var modrinthIdentities = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var curseForgeIdentities = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var modrinthSelected = new Dictionary<string, ResourceInstallItem>(StringComparer.OrdinalIgnoreCase);
        var curseForgeSelected = new Dictionary<string, string>(StringComparer.Ordinal);
        var instanceLock = _instanceLocks.GetOrAdd(job.Root, _ => new SemaphoreSlim(1, 1));
        var lockHeld = false;
        var preserveStage = false;
        var budget = new InstallBudget(freeSpace: () => GetFreeSpace(stage));
        try
        {
            await instanceLock.WaitAsync(job.Token);
            lockHeld = true;
            Directory.CreateDirectory(stage);
            var modrinthItems = request.Items.Where(item => NormalizeProvider(item.Provider) != "curseforge").ToList();
            var curseForgeItems = request.Items.Where(item => NormalizeProvider(item.Provider) == "curseforge").ToList();

            if (modrinthItems.Count > 0)
            {
                foreach (var item in modrinthItems) modrinthSelected.Add(item.ProjectId, item);
                foreach (var item in modrinthItems)
                {
                    job.Token.ThrowIfCancellationRequested();
                    ValidateType(item.Type);
                    var version = await GetModrinthJsonAsync($"version/{Uri.EscapeDataString(item.VersionId)}", job.Token);
                    var projectId = version.RootElement.TryGetProperty("project_id", out var projectIdValue) ? projectIdValue.GetString() : null;
                    if (!string.Equals(projectId, item.ProjectId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"资源版本与项目不匹配：{item.ProjectId}");
                    versions[item.ProjectId] = version;
                    var project = await GetModrinthJsonAsync($"project/{Uri.EscapeDataString(item.ProjectId)}", job.Token);
                    projects[item.ProjectId] = project;
                    modrinthIdentities[item.ProjectId] = ResourceIdentity.FromProject(project.RootElement);
                }
            }

            if (curseForgeItems.Count > 0)
            {
                foreach (var item in curseForgeItems)
                {
                    if (!string.Equals(item.Type, "mod", StringComparison.Ordinal))
                        throw new InvalidDataException("CurseForge 来源仅支持安装模组（type=mod）");
                    if (!CurseForgeCompatibility.TryParseId(item.ProjectId, out var projectId) ||
                        !CurseForgeCompatibility.TryParseId(item.VersionId, out var fileId))
                        throw new InvalidDataException("CurseForge 项目编号与文件编号必须为正整数");
                    if (!curseForgeSelected.TryAdd(projectId.ToString(CultureInfo.InvariantCulture), fileId.ToString(CultureInfo.InvariantCulture)))
                        throw new InvalidDataException($"CurseForge 资源 {projectId} 在安装批次中重复出现");
                }
                foreach (var item in curseForgeItems)
                {
                    job.Token.ThrowIfCancellationRequested();
                    _ = CurseForgeCompatibility.TryParseId(item.ProjectId, out var projectId);
                    _ = CurseForgeCompatibility.TryParseId(item.VersionId, out var fileId);
                    using var projectDocument = await _curseForge.GetModAsync(projectId, job.Token);
                    var projectRoot = CurseForgeCompatibility.UnwrapData(projectDocument.RootElement);
                    CurseForgeCompatibility.ValidateProject(projectRoot, projectId);
                    curseForgeIdentities[projectId.ToString(CultureInfo.InvariantCulture)] = ResourceIdentity.FromProject(projectRoot);
                    using var fileDocument = await _curseForge.GetFileAsync(projectId, fileId, job.Token);
                    var fileRoot = CurseForgeCompatibility.UnwrapData(fileDocument.RootElement);
                    curseForgeFiles[projectId.ToString(CultureInfo.InvariantCulture)] =
                        CurseForgeCompatibility.ParseFile(fileRoot, projectId, fileId, request.GameVersion, request.Loader);
                }
            }

            // 跨来源等价复用只在“已选请求项”之间进行；依赖元数据查询结果不加入已选身份集合。
            var modrinthSelectedIdentities = ResourceIdentity.Union(modrinthIdentities.Values);
            var curseForgeSelectedIdentities = ResourceIdentity.Union(curseForgeIdentities.Values);

            if (modrinthItems.Count > 0)
            {
                await ValidateModrinthDependenciesAsync(modrinthItems, modrinthSelected, versions, projects,
                    modrinthIdentities, curseForgeSelectedIdentities, request.GameVersion, request.Loader, job.Token);
            }

            if (curseForgeItems.Count > 0)
            {
                async Task<IReadOnlySet<string>> LoadCurseForgeDependencyIdentityAsync(long modId, CancellationToken token)
                {
                    var key = modId.ToString(CultureInfo.InvariantCulture);
                    if (curseForgeIdentities.TryGetValue(key, out var cached)) return cached;
                    using var document = await _curseForge.GetModAsync(modId, token);
                    var root = CurseForgeCompatibility.UnwrapData(document.RootElement);
                    CurseForgeCompatibility.ValidateDependencyProject(root, modId);
                    var tokens = ResourceIdentity.FromProject(root);
                    curseForgeIdentities[key] = tokens;
                    return tokens;
                }

                foreach (var item in curseForgeItems)
                {
                    job.Token.ThrowIfCancellationRequested();
                    _ = CurseForgeCompatibility.TryParseId(item.ProjectId, out var projectId);
                    var key = projectId.ToString(CultureInfo.InvariantCulture);
                    await CurseForgeCompatibility.ValidateDependenciesAsync(curseForgeFiles[key], curseForgeSelected,
                        modrinthSelectedIdentities, LoadCurseForgeDependencyIdentityAsync, job.Token);
                }
            }

            var index = 0;
            foreach (var item in request.Items)
            {
                job.Token.ThrowIfCancellationRequested();
                if (NormalizeProvider(item.Provider) == "curseforge")
                {
                    _ = CurseForgeCompatibility.TryParseId(item.ProjectId, out var projectId);
                    var info = curseForgeFiles[projectId.ToString(CultureInfo.InvariantCulture)];
                    var destination = Destination("mod", info.FileName, job.Root, job.Layout);
                    var archive = Path.Combine(stage, $"package-{index++}.jar");
                    budget.AddFile();
                    await DownloadWithFallbackAsync(
                        ResourceMirrors.CurseForgeDownloadCandidates(info.DownloadUrl, info.FileId, info.FileName),
                        archive,
                        ExpectedHash.Sha1(info.Sha1),
                        info.FileLength,
                        budget,
                        job.Token,
                        progress => job.SetProgress(Math.Min(80, 5 + (int)(progress / (float)Math.Max(1, request.Items.Count) * 70))),
                        info.FileName);
                    pending.Add(new PendingFile(archive, destination));
                }
                else
                {
                    var project = projects[item.ProjectId].RootElement;
                    ModrinthCompatibility.ValidateProject(project, item.ProjectId, item.Type);

                    var version = versions[item.ProjectId].RootElement;
                    ModrinthCompatibility.ValidateVersion(version, item.ProjectId, item.Type, request.GameVersion, request.Loader);
                    var files = version.GetProperty("files").EnumerateArray().ToList();
                    var file = files.FirstOrDefault(candidate => candidate.TryGetProperty("primary", out var primary) && primary.GetBoolean());
                    if (file.ValueKind == JsonValueKind.Undefined) file = files.FirstOrDefault();
                    if (file.ValueKind == JsonValueKind.Undefined) throw new InvalidDataException($"{item.ProjectId} 没有可下载文件");
                    var name = SafeLeaf(file.GetProperty("filename").GetString() ?? "resource.jar");
                    var url = file.GetProperty("url").GetString() ?? throw new InvalidDataException("下载地址为空");
                    var destination = Destination(item.Type, name, job.Root, job.Layout);
                    var archive = Path.Combine(stage, $"package-{index++}.mrpack");
                    budget.AddFile();
                    await DownloadWithFallbackAsync(
                        ResourceMirrors.ModrinthDownloadCandidates(url),
                        archive,
                        ExpectedHash.Parse(file.GetProperty("hashes")),
                        ReadOptionalSize(file),
                        budget,
                        job.Token,
                        progress => job.SetProgress(Math.Min(80, 5 + (int)(progress / (float)Math.Max(1, request.Items.Count) * 70))),
                        name);
                    if (item.Type == "modpack")
                    {
                        await ExpandModpackAsync(archive, stage, pending, budget, DownloadManifestFileAsync, job.Token);
                        // 展开后整合包本体不再需要，立即释放磁盘和配额。
                        var archiveSize = new FileInfo(archive).Length;
                        File.Delete(archive);
                        budget.Release(archiveSize);
                    }
                    else
                        pending.Add(new PendingFile(archive, destination));
                }
                job.SetProgress(Math.Min(85, 5 + index * 80 / request.Items.Count));
            }

            EnsureNoDuplicateTargets(pending);
            Commit(job.Root, stage, pending, committed, job.Token);
            job.Finish("completed", "资源已直接安装到 Daemon 实例", committed.Select(row => Path.GetRelativePath(job.Root, row.Target)).ToList());
        }
        catch (OperationCanceledException)
        {
            preserveStage = !Rollback(committed);
            job.Finish("cancelled", preserveStage ? "安装已取消，但部分文件未能恢复；备份保留在实例临时目录" : "安装已取消", []);
        }
        catch (Exception error)
        {
            preserveStage = !Rollback(committed);
            job.Finish("failed", preserveStage ? "安装失败且未能完整恢复；备份保留在实例临时目录" : error.Message, []);
        }
        finally
        {
            foreach (var document in versions.Values) document.Dispose();
            foreach (var document in projects.Values) document.Dispose();
            if (lockHeld) instanceLock.Release();
            if (!preserveStage) try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            job.Dispose();
        }
    }

    internal delegate Task DownloadFileAsync(string address, string path, JsonElement hashes, long expectedSize,
        InstallBudget budget, CancellationToken token, Action<int> onProgress);

    internal delegate Task DownloadManifestCandidatesAsync(IReadOnlyList<string> addresses, string path, JsonElement hashes, long expectedSize,
        InstallBudget budget, CancellationToken token, Action<int> onProgress, string label);

    private const int MaxManifestBytes = 4 * 1024 * 1024;

    internal static Task ExpandModpackAsync(string archive, string stage, List<PendingFile> pending, InstallBudget budget,
        DownloadFileAsync download, CancellationToken token)
    {
        return ExpandModpackAsync(archive, stage, pending, budget,
            (addresses, path, hashes, expectedSize, targetBudget, downloadToken, onProgress, label) =>
                DownloadManifestCandidatesWithDelegateAsync(download, addresses, path, hashes, expectedSize, targetBudget,
                    downloadToken, onProgress, label),
            token);
    }

    internal static async Task ExpandModpackAsync(string archive, string stage, List<PendingFile> pending, InstallBudget budget,
        DownloadManifestCandidatesAsync download, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > InstallBudget.MaxFiles * 2) throw new InvalidDataException("整合包条目数量过多");
        var manifestEntry = zip.GetEntry("modrinth.index.json") ?? throw new InvalidDataException("整合包缺少 modrinth.index.json");
        if (manifestEntry.Length > MaxManifestBytes) throw new InvalidDataException("整合包清单过大");
        using var manifestBuffer = new MemoryStream();
        await using (var manifestStream = manifestEntry.Open())
            await CopyLimitedAsync(manifestStream, manifestBuffer, MaxManifestBytes, null, token);
        manifestBuffer.Position = 0;
        using var manifest = await JsonDocument.ParseAsync(manifestBuffer, cancellationToken: token);
        var root = manifest.RootElement;
        var contents = Directory.CreateDirectory(Path.Combine(stage, $"contents-{Guid.NewGuid():N}")).FullName;
        var fileIndex = 0;
        foreach (var item in root.GetProperty("files").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (item.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Object &&
                env.TryGetProperty("server", out var server) && server.ValueKind == JsonValueKind.String &&
                server.GetString() == "unsupported") continue;
            var size = item.TryGetProperty("fileSize", out var length) ? length.GetInt64() : 0;
            if (!item.TryGetProperty("downloads", out var downloadsElement) || downloadsElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("整合包文件没有下载地址");
            var downloads = new List<string>();
            foreach (var value in downloadsElement.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String) continue;
                var url = value.GetString();
                if (!string.IsNullOrWhiteSpace(url)) downloads.Add(url);
            }
            if (downloads.Count == 0) throw new InvalidDataException("整合包文件没有下载地址");
            var candidates = ResourceMirrors.ModrinthManifestDownloadCandidates(downloads);
            if (!item.TryGetProperty("hashes", out var hashes)) throw new InvalidDataException("整合包文件缺少可信摘要");
            var relative = SafeRelative(item.GetProperty("path").GetString() ?? string.Empty);
            var staged = Path.Combine(contents, $"file-{fileIndex++}.bin");
            budget.AddFile();
            // 按声明大小提前拒绝；实际下载字节仍会在 download 内逐块计入总量。
            budget.EnsureFits(Math.Max(0, size));
            await download(candidates, staged, hashes, size, budget, token, _ => { }, relative);
            pending.Add(new PendingFile(staged, relative));
        }

        var overrides = new Dictionary<string, (string Relative, ZipArchiveEntry Entry)>(StringComparer.OrdinalIgnoreCase);
        foreach (var prefix in new[] { "overrides/", "server-overrides/" })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/')) continue;
                var relative = SafeRelative(entry.FullName[prefix.Length..]);
                if (!seen.Add(relative)) throw new InvalidDataException($"整合包中有重复的配置文件：{relative}");
                overrides[relative] = (relative, entry);
            }
        }
        foreach (var (relative, entry) in overrides.Values)
        {
            token.ThrowIfCancellationRequested();
            var staged = Path.Combine(contents, $"override-{fileIndex++}.bin");
            budget.AddFile();
            budget.EnsureFits(entry.Length);
            await using (var input = entry.Open())
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await CopyLimitedAsync(input, output, InstallBudget.SingleFileLimit, budget, token);
            pending.Add(new PendingFile(staged, relative, PreserveExisting: true));
        }
    }

    private static async Task DownloadManifestCandidatesWithDelegateAsync(DownloadFileAsync download, IReadOnlyList<string> addresses,
        string path, JsonElement hashes, long expectedSize, InstallBudget budget, CancellationToken token, Action<int> onProgress, string label)
    {
        var urls = addresses.Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count == 0) throw new InvalidDataException($"下载失败：{label}（没有可用的下载地址）");
        Exception? lastError = null;
        foreach (var address in urls)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await download(address, path, hashes, expectedSize, budget, token, onProgress);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DiscardPartial(path, budget);
                throw;
            }
            catch (Exception error) when (IsRetryableDownloadFailure(error))
            {
                lastError = error;
                DiscardPartial(path, budget);
            }
        }
        throw new InvalidDataException($"下载失败：{label}（已尝试 {urls.Count} 个来源，最后原因：{lastError?.Message ?? "未知错误"}）", lastError);
    }

    private Task DownloadManifestFileAsync(IReadOnlyList<string> addresses, string path, JsonElement hashes, long expectedSize,
        InstallBudget budget, CancellationToken token, Action<int> onProgress, string label) =>
        DownloadWithFallbackAsync(addresses, path, ExpectedHash.Parse(hashes), expectedSize, budget, token, onProgress, label);

    private async Task ValidateModrinthDependenciesAsync(IReadOnlyList<ResourceInstallItem> items,
        Dictionary<string, ResourceInstallItem> selected,
        Dictionary<string, JsonDocument> versions,
        Dictionary<string, JsonDocument> projects,
        Dictionary<string, HashSet<string>> identities,
        IReadOnlySet<string> otherProviderIdentities,
        string gameVersion, string loader, CancellationToken token)
    {
        foreach (var item in items)
        {
            var root = versions[item.ProjectId].RootElement;
            ModrinthCompatibility.ValidateVersion(root, item.ProjectId, item.Type, gameVersion, loader);
            if (!root.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Array) continue;
            foreach (var dependency in dependencies.EnumerateArray())
            {
                var projectId = dependency.TryGetProperty("project_id", out var project) ? project.GetString() : null;
                var kind = dependency.TryGetProperty("dependency_type", out var type) ? type.GetString() : null;
                if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(kind)) continue;
                if (kind == "required")
                {
                    if (selected.TryGetValue(projectId, out var chosen))
                    {
                        if (TryReadModrinthRequiredVersion(dependency, out var requiredVersion) &&
                            !string.Equals(chosen.VersionId, requiredVersion, StringComparison.Ordinal))
                            throw new InvalidDataException($"依赖 {projectId} 需要指定版本");
                        continue;
                    }
                    if (otherProviderIdentities.Count > 0)
                    {
                        var (tokens, error) = await TryLoadModrinthIdentityAsync(projectId, projects, identities, token);
                        if (tokens is not null && ResourceIdentity.Overlaps(tokens, otherProviderIdentities))
                        {
                            if (TryReadModrinthRequiredVersion(dependency, out _))
                                throw new InvalidDataException($"缺少必需依赖 {projectId}：固定版本不能由其它来源的等价资源满足");
                            continue;
                        }
                        if (error is not null)
                            throw new InvalidDataException($"缺少必需依赖 {projectId}（无法读取依赖元数据：{error.Message}）", error);
                    }
                    throw new InvalidDataException($"缺少必需依赖 {projectId}");
                }
                if (kind == "incompatible")
                {
                    if (selected.ContainsKey(projectId))
                        throw new InvalidDataException($"资源 {item.ProjectId} 与 {projectId} 不兼容");
                    if (otherProviderIdentities.Count > 0)
                    {
                        var (tokens, error) = await TryLoadModrinthIdentityAsync(projectId, projects, identities, token);
                        if (tokens is not null && ResourceIdentity.Overlaps(tokens, otherProviderIdentities))
                            throw new InvalidDataException($"资源 {item.ProjectId} 与 {projectId} 不兼容");
                        if (error is not null)
                            throw new InvalidDataException($"无法检查 {item.ProjectId} 的不兼容依赖 {projectId}（{error.Message}）", error);
                    }
                }
            }
        }
    }

    private async Task<(HashSet<string>? Tokens, Exception? Error)> TryLoadModrinthIdentityAsync(string projectId,
        Dictionary<string, JsonDocument> projects, Dictionary<string, HashSet<string>> identities, CancellationToken token)
    {
        try
        {
            return (await GetModrinthProjectIdentityAsync(projectId, projects, identities, token), null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (ResourceIdentity.IsLookupFailure(error))
        {
            return (null, error);
        }
    }

    private async Task<HashSet<string>> GetModrinthProjectIdentityAsync(string projectId,
        Dictionary<string, JsonDocument> projects, Dictionary<string, HashSet<string>> identities, CancellationToken token)
    {
        if (identities.TryGetValue(projectId, out var cached)) return cached;
        if (!projects.TryGetValue(projectId, out var document))
        {
            document = await GetModrinthJsonAsync($"project/{Uri.EscapeDataString(projectId)}", token);
            projects[projectId] = document;
        }
        var tokens = ResourceIdentity.FromProject(document.RootElement);
        identities[projectId] = tokens;
        return tokens;
    }

    private static bool TryReadModrinthRequiredVersion(JsonElement dependency, out string versionId)
    {
        versionId = string.Empty;
        if (!dependency.TryGetProperty("version_id", out var value) || value.ValueKind == JsonValueKind.Null) return false;
        if (value.ValueKind == JsonValueKind.String)
        {
            versionId = value.GetString() ?? string.Empty;
            return true;
        }
        versionId = value.GetRawText();
        return true;
    }

    private async Task<JsonDocument> GetModrinthJsonAsync(string relativePath, CancellationToken token)
    {
        var failures = new List<string>();
        foreach (var address in ResourceMirrors.ModrinthApiCandidates(relativePath))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ResourceMirrors.ValidateModrinthApiUrl(address));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (!response.IsSuccessStatusCode)
                {
                    failures.Add($"{new Uri(address).IdnHost} HTTP {(int)response.StatusCode}");
                    continue;
                }
                return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                failures.Add($"{new Uri(address).IdnHost}：{error.Message}");
            }
        }
        throw new InvalidDataException(
            $"无法读取 Modrinth 元数据（官方 API 与国内镜像均失败：{string.Join("；", failures)}）");
    }

    internal readonly record struct ExpectedHash(HashAlgorithmName Algorithm, string Value)
    {
        public static ExpectedHash Parse(JsonElement hashes)
        {
            if (hashes.ValueKind != JsonValueKind.Object) throw new InvalidDataException("缺少可信摘要，拒绝安装");
            foreach (var name in new[] { "sha512", "sha256", "sha1" })
            {
                if (hashes.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                {
                    var hash = value.GetString()!.ToLowerInvariant();
                    var expectedLength = name switch { "sha512" => 128, "sha256" => 64, _ => 40 };
                    if (hash.Length != expectedLength || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("资源摘要格式无效");
                    var algorithm = name switch { "sha512" => HashAlgorithmName.SHA512, "sha256" => HashAlgorithmName.SHA256, _ => HashAlgorithmName.SHA1 };
                    return new ExpectedHash(algorithm, hash);
                }
            }
            throw new InvalidDataException("缺少可信摘要，拒绝安装");
        }

        public static ExpectedHash Sha1(string sha1)
        {
            if (sha1 is not { Length: 40 } || !sha1.All(Uri.IsHexDigit)) throw new InvalidDataException("资源摘要格式无效");
            return new ExpectedHash(HashAlgorithmName.SHA1, sha1.ToLowerInvariant());
        }
    }

    private async Task DownloadWithFallbackAsync(IReadOnlyList<string> candidates, string path, ExpectedHash expected, long expectedSize,
        InstallBudget budget, CancellationToken token, Action<int> onProgress, string label)
    {
        var urls = candidates.Where(url => !string.IsNullOrWhiteSpace(url)).Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count == 0) throw new InvalidDataException($"下载失败：{label}（没有可用的下载地址）");
        if (expectedSize < 0 || expectedSize > InstallBudget.SingleFileLimit) throw new InvalidDataException("单个资源大小无效或超过 1 GB");
        budget.EnsureFits(expectedSize);
        Exception? lastError = null;
        foreach (var url in urls)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await DownloadSingleAsync(url, path, expected, expectedSize, budget, token, onProgress);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DiscardPartial(path, budget);
                throw;
            }
            catch (Exception error) when (IsRetryableDownloadFailure(error))
            {
                lastError = error;
                DiscardPartial(path, budget);
            }
        }
        throw new InvalidDataException($"下载失败：{label}（已尝试 {urls.Count} 个来源，最后原因：{lastError?.Message ?? "未知错误"}）", lastError);
    }

    private async Task DownloadSingleAsync(string address, string path, ExpectedHash expected, long expectedSize,
        InstallBudget budget, CancellationToken token, Action<int> onProgress)
    {
        var uri = ResourceMirrors.ValidateDownloadUrl(address);
        using var response = await SendDownloadAsync(uri, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } declared)
        {
            if (declared > InstallBudget.SingleFileLimit) throw new InvalidDataException("下载文件超过 1 GB");
            budget.EnsureFits(declared);
        }
        var stream = await response.Content.ReadAsStreamAsync(token);
        await StreamToFileAsync(stream, path, expected.Algorithm, expected.Value, expectedSize, budget, token, onProgress);
    }

    private static bool IsRetryableDownloadFailure(Exception error) =>
        error is InvalidDataException or HttpRequestException or IOException or OperationCanceledException;

    private static void DiscardPartial(string path, InstallBudget budget)
    {
        try
        {
            if (!File.Exists(path)) return;
            var length = new FileInfo(path).Length;
            File.Delete(path);
            budget.Release(length);
        }
        catch { }
    }

    internal static async Task StreamToFileAsync(Stream stream, string path, HashAlgorithmName algorithm, string expectedHash,
        long expectedSize, InstallBudget budget, CancellationToken token, Action<int> onProgress)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536];
        long count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer, token);
            if (read == 0) break;
            count += read;
            if (count > InstallBudget.SingleFileLimit) throw new InvalidDataException("下载文件超过 1 GB");
            if (expectedSize > 0 && count > expectedSize) throw new InvalidDataException("资源文件长度校验失败");
            budget.Charge(read);
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            if (expectedSize > 0) onProgress((int)Math.Clamp(count * 100 / expectedSize, 0, 100));
        }
        if (expectedSize > 0 && count != expectedSize) throw new InvalidDataException("资源文件长度校验失败");
        var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expectedHash)))
            throw new InvalidDataException($"资源 {algorithm.Name} 校验失败");
    }

    private async Task<HttpResponseMessage> SendDownloadAsync(Uri uri, CancellationToken token)
    {
        for (var attempt = 0; attempt <= 5; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var redirect = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
            if (!redirect) return response;
            if (attempt == 5 || response.Headers.Location == null)
            {
                response.Dispose();
                throw new InvalidDataException("资源下载重定向次数过多或地址无效");
            }
            var next = ResourceMirrors.ValidateDownloadUrl(new Uri(uri, response.Headers.Location).AbsoluteUri);
            response.Dispose();
            uri = next;
        }
        throw new InvalidDataException("资源下载重定向次数过多");
    }

    internal static string Destination(string type, string filename, string root, InstanceLayout layout)
    {
        if (type == "mod") return JoinRelative(layout.ModsDirectory, filename);
        if (type == "plugin") return JoinRelative(layout.MinecraftPluginsDirectory, filename);
        if (type == "datapack") return JoinRelative(layout.GameDirectory, GetWorldName(root, layout), "datapacks", filename);
        return filename;
    }

    private static string JoinRelative(params string[] parts) =>
        string.Join("/", parts.Where(part => !string.IsNullOrEmpty(part)));

    internal static string GetWorldName(string root, InstanceLayout layout)
    {
        var file = Path.Combine(root, layout.ServerPropertiesPath.Replace('/', Path.DirectorySeparatorChar));
        var fromProperties = File.Exists(file) ? ReadPropertyLevelName(file) : null;
        if (!string.IsNullOrWhiteSpace(fromProperties)) return SafeRelative(fromProperties);
        var fromMetadata = ReadInstanceMetadataLevelName(root);
        return !string.IsNullOrWhiteSpace(fromMetadata) ? SafeRelative(fromMetadata) : "world";
    }

    /// <summary>
    /// 解析 server.properties 的 level-name：忽略空行与 #/! 注释，键去首尾空白，支持 '=' 与 ':' 分隔符。
    /// 只取首个 level-name 条目；值为空时返回 null，交由实例元数据或默认 world 兜底。
    /// </summary>
    internal static string? ReadLevelNameFromProperties(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or '!') continue;
            var separator = FindPropertySeparator(line);
            if (separator <= 0) continue;
            var key = line[..separator].Trim();
            if (!key.Equals("level-name", StringComparison.OrdinalIgnoreCase)) continue;
            var value = line[(separator + 1)..].Trim();
            return value.Length == 0 ? null : value;
        }
        return null;
    }

    private static int FindPropertySeparator(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] is not ('=' or ':')) continue;
            var backslashes = 0;
            for (var j = i - 1; j >= 0 && line[j] == '\\'; j--) backslashes++;
            if (backslashes % 2 == 0) return i;
        }
        return -1;
    }

    private static string? ReadPropertyLevelName(string file)
    {
        try
        {
            return ReadLevelNameFromProperties(File.ReadLines(file));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadInstanceMetadataLevelName(string root)
    {
        var file = Path.Combine(root, "instance.json");
        if (!File.Exists(file)) return null;
        try
        {
            if (new FileInfo(file).Length is <= 0 or > 4 * 1024 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("levelName", out var value) ||
                value.ValueKind != JsonValueKind.String) return null;
            var name = value.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string SafeLeaf(string value)
    {
        var name = Path.GetFileName(value.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new InvalidDataException("文件名无效");
        return name;
    }

    private static string SafeRelative(string value)
    {
        var normalized = value.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith('/') || normalized.Contains(':') || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("资源路径包含非法片段");
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    private static void EnsureNoDuplicateTargets(List<PendingFile> files)
    {
        var duplicate = files.GroupBy(file => file.RelativeTarget, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate != null) throw new InvalidDataException($"多个资源将写入同一文件：{duplicate.Key}");
    }

    internal static void Commit(string root, string stage, List<PendingFile> files, List<FileChange> committed, CancellationToken token)
    {
        var rootPath = Path.GetFullPath(root);
        if ((File.GetAttributes(rootPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("实例目录不能是符号链接");
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(Path.Combine(rootPath, SafeRelative(file.RelativeTarget)));
            var relative = Path.GetRelativePath(rootPath, target);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                throw new InvalidDataException("安装目标越过实例目录");
            if (target.StartsWith(Path.GetFullPath(stage) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("不能写入安装临时目录");
            EnsureNoReparsePoints(rootPath, relative);
            if (Directory.Exists(target)) throw new InvalidDataException($"目标是目录：{relative}");
            if (file.PreserveExisting && File.Exists(target)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var backup = File.Exists(target) ? Path.Combine(stage, $"backup-{committed.Count}") : null;
            if (backup != null) File.Move(target, backup);
            var change = new FileChange(target, backup);
            committed.Add(change);
            File.Move(file.StagedPath, target);
            change.Installed = true;
        }
    }

    internal static bool Rollback(List<FileChange> committed)
    {
        var restored = true;
        foreach (var change in committed.AsEnumerable().Reverse())
        {
            try
            {
                if (change.Installed) File.Delete(change.Target);
                if (change.Backup != null) File.Move(change.Backup, change.Target);
            }
            catch { restored = false; }
        }
        return restored;
    }

    internal sealed record FileChange(string Target, string? Backup)
    {
        public bool Installed { get; set; }
    }

    private static void EnsureNoReparsePoints(string root, string relative)
    {
        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("安装目标经过符号链接，已拒绝写入");
        }
    }

    private static long ReadOptionalSize(JsonElement file) =>
        file.TryGetProperty("size", out var size) && size.TryGetInt64(out var value) ? value : 0;

    private static void ValidateType(string type)
    {
        if (type is not ("mod" or "plugin" or "datapack" or "modpack")) throw new ArgumentException("资源类型暂不支持");
    }

    private static long? GetFreeSpace(string path)
    {
        try { return new DriveInfo(path).AvailableFreeSpace; }
        catch { return null; }
    }

    /// <summary>按实际读到的字节复制：超过 <paramref name="maxBytes"/> 或总量配额即中止，不信任压缩条目声明的长度。</summary>
    internal static async Task CopyLimitedAsync(Stream input, Stream output, long maxBytes, InstallBudget? budget, CancellationToken token)
    {
        var buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, token);
            if (read == 0) return;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("整合包文件过大");
            budget?.Charge(read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    internal sealed record PendingFile(string StagedPath, string RelativeTarget, bool PreserveExisting = false);

    private sealed class InstallJob(string id, string userId, string root, InstanceLayout layout) : IDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly object _gate = new();
        private string _status = "running";
        private string _message = "正在解析资源与依赖";
        private int _progress;
        private List<string> _files = [];
        private bool _disposed;

        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset FinishedAt { get; private set; } = DateTimeOffset.MaxValue;
        public string Id => id;
        public string UserId => userId;
        public string Root => root;
        public InstanceLayout Layout => layout;
        public CancellationToken Token => _cancellation.Token;
        public bool CanPrune
        {
            get { lock (_gate) return _status != "running"; }
        }

        public void SetProgress(int progress)
        {
            lock (_gate) _progress = Math.Clamp(progress, 0, 99);
        }

        public void Finish(string status, string message, List<string> files)
        {
            lock (_gate)
            {
                _status = status;
                _message = message;
                _progress = status == "completed" ? 100 : _progress;
                _files = files;
                FinishedAt = DateTimeOffset.UtcNow;
            }
        }

        public bool Cancel()
        {
            lock (_gate)
            {
                if (_status != "running" || _disposed) return false;
                _cancellation.Cancel();
                return true;
            }
        }

        public ResourceInstallTaskData Snapshot()
        {
            lock (_gate) return new ResourceInstallTaskData(id, _status, _progress, _message, [.. _files]);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _cancellation.Dispose();
            }
        }
    }

    private static class Http
    {
        private static readonly SocketsHttpHandler Handler = new() { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All };
        public static readonly HttpClient Client = new(Handler) { Timeout = TimeSpan.FromMinutes(5) };

        static Http()
        {
            Client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Rolithax-Launcher", "1.0"));
            Client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }
}

public static class ResourceInstallEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Map(IEndpointRouteBuilder endpoints, ResourceInstallService service, string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost("/install", (ResourceInstallRequest request, HttpContext context) =>
        {
            if (request is null) return Fail(400, "安装请求为空");
            var user = GetCurrentUser(context);
            if (user == null) return Unauthorized();
            if (!HasPermission(context, request.InstanceId)) return Forbidden();
            try
            {
                var server = global::MSLX.SDK.MSLX.Config.Servers.GetServer(checked((uint)request.InstanceId));
                if (server == null || string.IsNullOrWhiteSpace(server.Base)) return Fail(404, "实例目录不存在");
                var job = service.Start(user.Id, server, request);
                return Results.Json(new { code = 202, message = "已开始在 Daemon 所在机直接下载并安装", data = job }, JsonOptions, statusCode: 202);
            }
            catch (ArgumentException error) { return Fail(400, error.Message); }
            catch (InvalidDataException error) { return Fail(400, error.Message); }
            catch (DirectoryNotFoundException error) { return Fail(404, error.Message); }
            catch (InvalidOperationException error) { return Fail(429, error.Message); }
            catch (Exception error) { return Fail(500, error.Message); }
        }).RequireAuthorization();

        group.MapGet("/install/{id}", (string id, HttpContext context) =>
        {
            var user = GetCurrentUser(context);
            if (user == null) return Unauthorized();
            var job = service.Get(id, user.Id, IsAdmin(user));
            return job == null ? Fail(404, "安装任务不存在") : Results.Json(new { code = 200, message = "ok", data = job }, JsonOptions);
        }).RequireAuthorization();

        group.MapPost("/install/{id}/cancel", (string id, HttpContext context) =>
        {
            var user = GetCurrentUser(context);
            if (user == null) return Unauthorized();
            return service.Cancel(id, user.Id, IsAdmin(user))
                ? Results.Json(new { code = 200, message = "已请求取消" }, JsonOptions)
                : Fail(404, "任务不存在或已结束");
        }).RequireAuthorization();
    }

    private static bool IsAdmin(global::MSLX.SDK.Models.UserInfo user) =>
        string.Equals(user.Role, "admin", StringComparison.OrdinalIgnoreCase);

    private static global::MSLX.SDK.Models.UserInfo? GetCurrentUser(HttpContext context)
    {
        var userId = context.User?.FindFirst("UserId")?.Value;
        return string.IsNullOrWhiteSpace(userId) ? null : global::MSLX.SDK.MSLX.Config.Users.GetUserById(userId);
    }

    private static bool HasPermission(HttpContext context, long instanceId)
    {
        var userId = context.User?.FindFirst("UserId")?.Value ?? string.Empty;
        return instanceId is > 0 and <= int.MaxValue &&
            global::MSLX.SDK.MSLX.Config.Users.HasResourcePermission(userId, "server", checked((int)instanceId));
    }

    private static IResult Unauthorized() => Results.Json(new { code = 401, message = "用户不存在或登录已过期" }, JsonOptions, statusCode: 401);
    private static IResult Forbidden() => Results.Json(new { code = 403, message = "没有该实例的访问权限" }, JsonOptions, statusCode: 403);
    private static IResult Fail(int code, string message) => Results.Json(new { code, message }, JsonOptions, statusCode: code);
}
