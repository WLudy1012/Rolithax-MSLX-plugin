using System.Security.Cryptography;
using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

internal sealed record SchemaInstallation(SchemaPluginMetadata Metadata, string Digest, string? Source, string Revision,
    SchemaAsset? CatalogIcon = null, string? IconAssetId = null);

/// <summary>Web 端绑定：按 userId + instanceId 隔离（不再使用 Launcher 的 ConnectionId）。</summary>
internal sealed record SchemaBinding(string UserId, string InstanceId, string PluginId, string Digest, string[] Grants,
    bool AcceptUnknown = false);

internal sealed record SchemaMediaFile(SchemaInstallation Installation, SchemaAsset Asset, string Path);

/// <summary>
/// Schema 插件库（自 RolithaxLauncher/windows/SchemaLibrary.cs 适配）：packages/、media/、library.json 位于
/// 插件数据目录的 schema 根下。保留安装/导入校验、摘要复核、来源冲突、128 个上限、卸载清理绑定等语义；
/// 绑定改为 userId+instanceId。所有读写经同一把锁串行。
/// </summary>
internal sealed class SchemaLibrary
{
    private const int IndexLimit = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();
    private readonly string _root;
    private readonly string _packages;
    private readonly string _media;
    private readonly string _index;
    private LibraryState? _state;
    private readonly Dictionary<string, SchemaPackage> _loaded = new(StringComparer.OrdinalIgnoreCase);

    private sealed record LibraryState(SchemaInstallation[] Installations, SchemaBinding[] Bindings);

    public SchemaLibrary(string storage)
    {
        _root = Path.GetFullPath(storage);
        _packages = Path.Combine(_root, "packages");
        _media = Path.Combine(_root, "media");
        _index = Path.Combine(_root, "library.json");
    }

    public string Root => _root;

    public SchemaInstallation[] Installed()
    {
        lock (_sync) return [.. Current().Installations];
    }

    public SchemaInstallation? Find(string pluginId)
    {
        lock (_sync) return Current().Installations.FirstOrDefault(item => item.Metadata.Id == pluginId);
    }

    public (SchemaInstallation Installation, SchemaBinding Binding)? Binding(string userId, string instanceId)
    {
        lock (_sync)
        {
            var current = Current();
            var binding = current.Bindings.FirstOrDefault(item => item.UserId == userId && item.InstanceId == instanceId);
            var install = current.Installations.FirstOrDefault(item => item.Metadata.Id == binding?.PluginId && item.Digest == binding.Digest);
            return install is not null && binding is not null ? (install, binding) : null;
        }
    }

    /// <summary>该插件是否仍被其他（用户+实例）绑定（用于卸载后清理会话）。</summary>
    public SchemaBinding[] BindingsForPlugin(string pluginId)
    {
        lock (_sync) return Current().Bindings.Where(binding => binding.PluginId == pluginId).ToArray();
    }

    public void Bind(string userId, string instanceId, SchemaInstallation installation, IEnumerable<string> grants, bool acceptUnknown = false)
    {
        lock (_sync)
        {
            var current = Current();
            if (!current.Installations.Any(item => item.Metadata.Id == installation.Metadata.Id && item.Digest == installation.Digest))
                throw new InvalidDataException("Schema 插件已更新或卸载，请重新选择。");
            var next = current.Bindings.Where(item => item.UserId != userId || item.InstanceId != instanceId)
                .Append(new SchemaBinding(userId, instanceId, installation.Metadata.Id, installation.Digest,
                    grants.Distinct(StringComparer.Ordinal).ToArray(), acceptUnknown)).ToArray();
            Save(current with { Bindings = next });
        }
    }

    public void ClearBinding(string userId, string instanceId)
    {
        lock (_sync)
        {
            var current = Current();
            var bindings = current.Bindings.Where(item => item.UserId != userId || item.InstanceId != instanceId).ToArray();
            if (bindings.Length != current.Bindings.Length) Save(current with { Bindings = bindings });
        }
    }

    public void Uninstall(SchemaInstallation installation)
    {
        lock (_sync)
        {
            var current = Current();
            if (!current.Installations.Any(item => item.Metadata.Id == installation.Metadata.Id && item.Digest == installation.Digest))
                return;
            Save(new LibraryState(current.Installations.Where(item => item.Metadata.Id != installation.Metadata.Id).ToArray(),
                current.Bindings.Where(item => item.PluginId != installation.Metadata.Id).ToArray()));
            _loaded.Remove(installation.Digest);
            TryDelete(PackagePath(installation.Digest));
        }
    }

    public SchemaPackage Load(SchemaInstallation installation)
    {
        var path = PackagePath(installation.Digest);
        lock (_sync)
        {
            if (_loaded.TryGetValue(installation.Digest, out var cached))
            {
                if (cached.Metadata.Id == installation.Metadata.Id && cached.Metadata.Version == installation.Metadata.Version)
                    return cached;
                _loaded.Remove(installation.Digest);
            }
        }
        using (var input = File.OpenRead(path))
        {
            if (input.Length > SchemaPackageReader.BundleLimit ||
                Convert.ToHexStringLower(SHA256.HashData(input)) != installation.Digest)
                throw new InvalidDataException("已安装插件的完整性校验失败，请重新下载。");
        }
        var package = SchemaPackageReader.Read(path, Runtime);
        if (package.Metadata.Id != installation.Metadata.Id || package.Metadata.Version != installation.Metadata.Version)
            throw new InvalidDataException("已安装插件的元数据与索引不符。");
        lock (_sync) _loaded[installation.Digest] = package;
        return package;
    }

    private NativeSchemaRuntime? _runtime;

    /// <summary>读取安装包需要原生 inspect；由 Web 运行时注入同一个原生运行时实例。</summary>
    public void AttachRuntime(NativeSchemaRuntime runtime) => _runtime = runtime;

    private NativeSchemaRuntime Runtime => _runtime ?? throw new SchemaRuntimeUnavailableException("原生 Schema 运行时尚未接入。");

    public async Task<SchemaInstallation> InstallAsync(SchemaRepositoryCatalog catalog, SchemaRepositoryEntry entry,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_packages);
        var staging = Path.Combine(_packages, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await SchemaRepositoryClient.DownloadPackageAsync(catalog, entry, staging, cancellationToken).ConfigureAwait(false);
            return await FinishInstallAsync(staging, catalog, entry, cancellationToken).ConfigureAwait(false);
        }
        finally { TryDelete(staging); }
    }

    public async Task<SchemaInstallation> ImportAsync(string path, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_packages);
        var staging = Path.Combine(_packages, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var input = File.OpenRead(path))
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, true))
            {
                if (input.Length > SchemaPackageReader.BundleLimit) throw new InvalidDataException("Schema 包超过大小限制。");
                var buffer = new byte[65536];
                long size = 0;
                int length;
                while ((length = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    size += length;
                    if (size > SchemaPackageReader.BundleLimit) throw new InvalidDataException("Schema 包超过大小限制。");
                    await output.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                }
            }
            return await FinishInstallAsync(staging, null, null, cancellationToken).ConfigureAwait(false);
        }
        finally { TryDelete(staging); }
    }

    private async Task<SchemaInstallation> FinishInstallAsync(string staging, SchemaRepositoryCatalog? catalog,
        SchemaRepositoryEntry? entry, CancellationToken cancellationToken)
    {
        var runtime = Runtime;
        var package = await Task.Run(() => SchemaPackageReader.Read(staging, runtime, (asset, stream) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            StoreAsset(asset, stream);
        }), cancellationToken).ConfigureAwait(false);
        var metadata = package.Metadata;
        if (entry is not null && (entry.Id != metadata.Id || entry.Version != metadata.Version || entry.Engine != metadata.Engine ||
            (entry.SdkVersion != 0 && entry.SdkVersion != metadata.SdkVersion)))
            throw new InvalidDataException("Schema 包元数据与插件源声明不符。");
        foreach (var asset in package.Assets.Values.Where(asset => asset.Url is not null))
            await CacheMediaAsync(asset, asset.Url!, cancellationToken).ConfigureAwait(false);
        if (catalog is not null && entry?.Icon is { } icon)
            await CacheMediaAsync(icon, IconUri(catalog, icon), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await using var input = File.OpenRead(staging);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
        await input.DisposeAsync();
        var iconAssetId = metadata.Icon is { Length: > 0 } iconId && package.Assets.TryGetValue(iconId, out var iconAsset) &&
            iconAsset.MediaType.StartsWith("image/", StringComparison.Ordinal) ? iconAsset.Id : null;
        var installation = new SchemaInstallation(metadata, digest, catalog?.Url, catalog?.Revision ?? "本地", entry?.Icon, iconAssetId);
        lock (_sync)
        {
            var current = Current();
            var previous = current.Installations.FirstOrDefault(item => item.Metadata.Id == metadata.Id);
            if (previous is not null && previous.Source != installation.Source)
                throw new InvalidDataException("已安装同 ID 的其他来源插件。请先移除旧插件。");
            if (previous is null && current.Installations.Length >= 128)
                throw new InvalidDataException("最多安装 128 个 Schema 插件。");
            if (!File.Exists(PackagePath(digest))) File.Move(staging, PackagePath(digest));
            Save(new LibraryState(current.Installations.Where(item => item.Metadata.Id != metadata.Id).Append(installation).ToArray(),
                current.Bindings.Where(binding => binding.PluginId != metadata.Id || binding.Digest == digest).ToArray()));
            if (previous is not null && previous.Digest != digest)
            {
                _loaded.Remove(previous.Digest);
                TryDelete(PackagePath(previous.Digest));
            }
        }
        return installation;
    }

    public async Task<string> CacheIndexIconAsync(SchemaRepositoryCatalog catalog, SchemaAsset asset, CancellationToken cancellationToken) =>
        await CacheMediaAsync(asset, IconUri(catalog, asset), cancellationToken).ConfigureAwait(false);

    private static Uri IconUri(SchemaRepositoryCatalog catalog, SchemaAsset asset) =>
        asset.Url ?? new Uri(catalog.FilesBase, asset.Path!);

    public string? AssetPath(SchemaAsset asset)
    {
        var path = MediaPath(asset);
        return File.Exists(path) && new FileInfo(path).Length == asset.Size ? path : null;
    }

    /// <summary>按已安装 digest + 资产 ID 解析媒体文件：digest 与资产必须属于库中安装，且文件存在、大小一致。</summary>
    public SchemaMediaFile? ResolveMedia(string digest, string assetId)
    {
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit) || assetId.Length is < 1 or > 128) return null;
        SchemaInstallation? installation;
        lock (_sync) installation = Current().Installations.FirstOrDefault(item => item.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase));
        if (installation is null) return null;
        SchemaPackage package;
        try { package = Load(installation); }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        if (!package.Assets.TryGetValue(assetId, out var asset)) return null;
        var path = AssetPath(asset);
        return path is null ? null : new SchemaMediaFile(installation, asset, path);
    }

    private async Task<string> CacheMediaAsync(SchemaAsset asset, Uri uri, CancellationToken cancellationToken)
    {
        if (AssetPath(asset) is { } existing)
        {
            try
            {
                await Task.Run(() =>
                {
                    using var input = File.OpenRead(existing);
                    SchemaPackageReader.VerifyAsset(asset, input, Stream.Null);
                }, cancellationToken).ConfigureAwait(false);
                return existing;
            }
            catch (Exception error) when (error is InvalidDataException or FileNotFoundException) { }
        }
        Directory.CreateDirectory(_media);
        var staging = Path.Combine(_media, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, true))
                await SchemaRepositoryClient.DownloadVerifiedAsync(uri, asset.Sha256, asset.Size, output, cancellationToken).ConfigureAwait(false);
            await Task.Run(() =>
            {
                using var input = File.OpenRead(staging);
                SchemaPackageReader.VerifyAsset(asset, input, Stream.Null);
            }, cancellationToken).ConfigureAwait(false);
            var path = MediaPath(asset);
            File.Move(staging, path, overwrite: true);
            return path;
        }
        finally { TryDelete(staging); }
    }

    private void StoreAsset(SchemaAsset asset, Stream input)
    {
        Directory.CreateDirectory(_media);
        var staging = Path.Combine(_media, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = File.Open(staging, FileMode.CreateNew, FileAccess.Write))
                SchemaPackageReader.VerifyAsset(asset, input, output);
            File.Move(staging, MediaPath(asset), overwrite: true);
        }
        finally { TryDelete(staging); }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string PackagePath(string digest) => Path.Combine(_packages, CheckedDigest(digest) + ".zip");

    private string MediaPath(SchemaAsset asset) => Path.Combine(_media, CheckedDigest(asset.Sha256) + (asset.MediaType switch
    {
        "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp", "video/mp4" => ".mp4",
        _ => throw new InvalidDataException("未知媒体类型。"),
    }));

    private static string CheckedDigest(string digest) => digest.Length == 64 && digest.All(Uri.IsHexDigit)
        ? digest.ToLowerInvariant() : throw new InvalidDataException("Schema 安装目录索引无效。");

    private LibraryState Current()
    {
        if (_state is not null) return _state;
        if (!File.Exists(_index)) return _state = new LibraryState([], []);
        using var input = File.OpenRead(_index);
        if (input.Length > IndexLimit) throw new InvalidDataException("Schema 安装索引过大。");
        var loaded = JsonSerializer.Deserialize<LibraryState>(input, Json);
        if (loaded?.Installations is null || loaded.Bindings is null)
            throw new InvalidDataException("Schema 安装索引无效。");
        _state = loaded;
        return _state;
    }

    private void Save(LibraryState next)
    {
        Directory.CreateDirectory(_root);
        var data = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (data.Length > IndexLimit) throw new InvalidDataException("Schema 安装索引过大。");
        var staging = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(staging, data);
            File.Move(staging, _index, overwrite: true);
            _state = next;
        }
        finally { TryDelete(staging); }
    }
}
