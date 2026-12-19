using System.Text.Json;

namespace Rolithax.Plugin.DaemonExtensions.Schema;

/// <summary>Web 端点的可预期业务错误：携带 HTTP 状态码与可直接展示的中文说明。</summary>
internal sealed class SchemaWebException : Exception
{
    public int Status { get; }

    public SchemaWebException(int status, string message) : base(message)
    {
        Status = status;
    }
}

internal sealed record SchemaRuntimeInfo(bool Available, string? EngineVersion, int MaxLogBatch);

internal sealed record SchemaWebPreflightCheckView(string Kind, string Id, string Version, string Status, string? Detected, string Label);

internal sealed record SchemaWebPanelBound(string PluginId, string Name, string Version, string Digest, string[] Grants,
    IReadOnlyDictionary<string, string> Commands, IReadOnlyDictionary<string, JsonElement> Actions);

internal sealed record SchemaWebPanelResponse(SchemaWebPanelBound? Bound, bool Builtin, JsonElement Snapshot,
    SchemaWebPreflightCheckView[] Preflight, string? Compatibility, SchemaRuntimeInfo Runtime);

internal sealed record SchemaWebPreflightPluginView(string Id, string Name, string Version, string Digest);

internal sealed record SchemaWebPreflightView(SchemaWebPreflightPluginView Plugin,
    IReadOnlyDictionary<string, string> Commands, IReadOnlyDictionary<string, JsonElement> Actions, SchemaWebPreflightCheckView[] Checks);

internal sealed record SchemaWebSourcesView(string[] Sources);

internal sealed record SchemaWebInstalledView(string Id, string Name, string Version, string Description, string Engine,
    int SdkVersion, string[] Authors, string License, string Homepage, string Digest, string? Source, string Revision,
    string? IconAssetId, string? IconUrl);

internal sealed record SchemaWebCatalogEntryView(string Id, string Name, string Version, string Description, string Engine,
    int SdkVersion, string[] Authors, string License, string Homepage, string Compatibility, bool Installed,
    string? InstalledDigest, string? IconAssetId);

internal sealed record SchemaWebCatalogView(string Source, string Revision, string Name, string Description,
    SchemaWebCatalogEntryView[] Entries);

internal sealed record SchemaWebInstalledResponse(SchemaWebInstalledView Installed);

internal sealed record SchemaWebOkResponse(bool Ok);

internal sealed record SchemaWebPrepareCommandView(string Command);

internal sealed record SchemaWebCommandSentView(bool Sent, string Command);

internal sealed record SchemaWebHostTaskView(string Status, string Summary, string ExitCode, string Output, bool Truncated, JsonElement Snapshot);

internal sealed record SchemaWebFileActionView(JsonElement Snapshot, object Result);

internal sealed record SchemaWebFileEntry(string Name, bool IsDirectory);
internal sealed record SchemaWebFileListResult(SchemaWebFileEntry[] Entries);
internal sealed record SchemaWebReadResult(string Content);
internal sealed record SchemaWebDownloadResult(string ContentBase64, string Name, long Size);
internal sealed record SchemaWebEmptyResult;

internal sealed record SchemaWebInstanceView(int Id, string Name, string Core, bool Running);
internal sealed record SchemaWebInstancesView(SchemaWebInstanceView[] Instances);

internal sealed record SchemaWebCapabilitiesView(bool SchemaRuntime, string? EngineVersion, string Platform, int MaxLogBatch,
    string[] Features, bool NativeAvailable, string? Message);

// ---- 请求体（宽松解析：未知字段忽略，字段缺失由端点/运行时按 4xx 报错） ----

internal sealed record SchemaWebSourcesRequest(string[]? Sources);
internal sealed record SchemaWebPreflightRequest(string? PluginId, string? Digest);
internal sealed record SchemaWebBindRequest(string? PluginId, string[]? Grants, bool? AcceptUnknown);
internal sealed record SchemaWebResetRequest(long? ExpectedRevision);
internal sealed record SchemaWebPrepareCommandRequest(string? ActionId, Dictionary<string, string?>? Arguments, long? ExpectedRevision);
internal sealed record SchemaWebCommandRequest(string? ActionId, Dictionary<string, string?>? Arguments, long? ExpectedRevision, string? ConfirmedCommand);
internal sealed record SchemaWebPrepareActionRequest(string? ActionId, long? ExpectedRevision);
internal sealed record SchemaWebHostTaskRequest(string? ActionId, long? ExpectedRevision, string? TaskId);
internal sealed record SchemaWebFileActionRequest(string? ActionId, long? ExpectedRevision, string? Operation, string? Root,
    string? Path, string? Name, string? Content, string? ContentBase64, string? TargetPath);
internal sealed record SchemaWebInstallRequest(string? Source, string? Id);
