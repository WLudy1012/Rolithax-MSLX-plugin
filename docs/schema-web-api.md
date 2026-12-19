# Rolithax Schema Web（MSLX 插件）接口约定

所有接口以 `/api/plugin/mslx-plugin-rolithax/schema/web` 为前缀，使用普通 MSLX 登录凭据（WebPanel token），统一返回
`{ "code": 200, "message": "ok", "data": ... }`；错误返回同样结构的 `{code, message}` 并带对应 HTTP 状态码
（mslx-request / node.request 会自动解包 `data`）。实例接口必须逐次校验 `server:{id}` 资源权限，并且绑定按
`userId + instanceId` 隔离。变更插件库/源/安装的接口仅管理员可调用（`RequireAuthorization(Roles="admin")`）。

## 能力与错误

`GET /capabilities` →
```json
{ "schemaRuntime": true, "engineVersion": "0.1.0", "platform": "windows-x64", "maxLogBatch": 128,
  "features": ["yaml.exclude","yaml.boolean","logs.extended-headers"], "nativeAvailable": true,
  "message": null }
```
原生运行时不可用时 `schemaRuntime=false`，其余运行时接口返回 501 与可读说明（前端显示降级提示，不崩溃）。

## 插件中心

- `GET /sources` → `{ "sources": ["https://github.com/WLudy1012/rolithax-schema-plugins", ...] }`
- `PUT /sources`（admin）body `{ "sources": ["https://..."] }` → 同 GET。使用与原生客户端一致的 NormalizeSource 规则（GitHub/GitLab 仓库地址或 HTTPS README.md）。
- `GET /catalog?source=<url>` → `{ "source": "...", "revision": "...", "name": "...", "description": "...",
  "entries": [ { "id","name","version","description","engine","sdkVersion","authors":[],"license","homepage",
  "compatibility","installed": false, "installedDigest": null, "iconAssetId": null } ] }`。source 省略时用第一个源；若显式传入，必须命中 `/sources` 当前已配置来源（未命中返回 400，避免非管理员借 catalog 拉取任意 URL；管理员先通过 `PUT /sources` 配置来源）。错误返回 4xx/502 可读 message。
- `GET /installed` → `{ "installed": [ { "id","name","version","description","engine","sdkVersion","authors":[],
  "license","homepage","digest","source","revision","iconAssetId": null, "iconUrl": null } ] }`；`iconUrl` 若提供，
  是需再经 `node.resourceUrl(path,"media")` 拼凭据的媒体路径（见“媒体”）。
- `POST /install`（admin）body `{ "source": "<url>", "id": "<plugin-id>" }` → `{ "installed": <installed 项> }`。
  下载/校验/落盘失败返回 4xx/502 与 message。
- `POST /import`（admin）multipart/form-data 字段 `file`（ZIP，≤128MiB）→ `{ "installed": <installed 项> }`。
- `DELETE /installed/{id}`（admin）→ `{ "ok": true }`；移除所有绑定。

## 实例与面板

- `GET /instances` → `{ "instances": [ { "id": 1, "name": "...", "core": "...", "running": false } ] }`（仅返回当前用户有权限的实例）。
- `GET /instances/{id}/panel` → 若无绑定则返回内置 Paper 面板（原生 `restore`），否则载入绑定插件并按历史日志回放。响应：
```json
{
  "bound": { "pluginId": "rolithax.paper-overview", "name": "...", "version": "1.1.0", "digest": "...",
             "grants": ["refresh-players"], "commands": { "refresh-players": "list" },
             "actions": { "list-config": { "kind": "file", "operation": "list", "root": "mcdr-config" } } } | null,
  "builtin": false,
  "snapshot": { "revision": 1, "packageRevision": 1, "pluginId": "...", "title": "...", "stale": false,
                "nodes": [...], "values": {...}, "evidence": {...} },
  "preflight": [ { "kind": "minecraftPlugin", "id": "LuckPerms", "version": "5.4.x", "status": "unknown" } ],
  "compatibility": "可选说明，如绑定失效/未知版本提示",
  "runtime": { "available": true, "engineVersion": "0.1.0", "maxLogBatch": 128 }
}
```
- `POST /instances/{id}/preflight` body `{ "pluginId": "<id>", "digest": "<可选>" }` →
  `{ "plugin": { "id","name","version","digest" }, "commands": { "actionId": "template" },
  "actions": { "actionId": { "kind": "file|host-task", ... } },
  "checks": [ { "kind","id","version","status":"compatible|incompatible|unknown","detected": "版本或 null", "label": "..." } ] }`。
  `commands`/`actions` 用于前端在绑定前展示授权勾选；值为该已安装包 manifest 声明的原始动作/命令描述。
  仅依据已安装包声明探测（元数据 + 可选宿主机 Worker 只读版本探测；实现可先元数据）。incompatible 阻断绑定。
- `POST /instances/{id}/bind` body `{ "pluginId": "...", "grants": ["actionId", ...], "acceptUnknown": false }` →
  与 `GET /instances/{id}/panel` 同结构。未安装/未授权操作/版本不兼容 → 4xx 可读消息；unknown 且 `acceptUnknown=false` → 409。
  后端要把当前控制台历史日志（`IInstanceConsoleService.GetLogs`，按 ≤128 行分批）回放给新会话。
- `POST /instances/{id}/unbind` → 回到内置面板（同 panel 响应，`bound:null,builtin:true`）。
- `POST /instances/{id}/reset` body `{ "expectedRevision": <number|null> }` → 重新载入当前绑定/内置面板（清空历史、恢复 initial；`packageRevision` 递增）；返回 panel 响应。
- `POST /instances/{id}/gap` → 标记 stale，返回 panel 响应。
- `GET /instances/{id}/panel` 是轮询入口：前端在面板页每 ~1 秒重新拉取即可；后端在 `OnServerLogReceived` 事件中把日志喂给该实例所有会话（`Task.Run`/后台队列，不阻塞宿主线程）。日志超过 8192 B 或会话 history 溢出时调用原生 `gap`。

### 命令与动作（均由后端按当前 binding/grants/revision 再次校验）

- `POST /instances/{id}/prepare-command` body `{ "actionId": "...", "arguments": {"param":"value"}, "expectedRevision": 1 }`
  → `{ "command": "list" }`；未授权/参数不合法/revision 不匹配 → 409 可读消息。
- `POST /instances/{id}/command` body `{ "actionId","arguments","expectedRevision","confirmedCommand" }` →
  `{ "sent": true, "command": "list" }`。后端重新调用原生 `command`，要求结果与 `confirmedCommand` 完全相等，再通过
  `IInstanceConsoleService.SendCommand(instanceId, command, true)` 发送；发送失败 → 409。前端必须在发送前向用户展示确认命令。
- `POST /instances/{id}/actions/prepare` body `{ "actionId","expectedRevision" }` →
  `{ "kind": "file", "operation": "list", "root": "mcdr-config", "path": "" }` 或 `{ "kind": "host-task", "taskId": "server-status" }`。
- `POST /instances/{id}/actions/host-task` body `{ "actionId","expectedRevision","taskId" }` → 校验 action、任务对当前用户/实例的授权后运行
  宿主机 Worker 任务；成功后调用原生 `event`（`eventType:"action"`, `result:{actionId,status,summary}`），返回
  `{ "status": "completed|failed|timedOut", "summary": "...", "exitCode": "...", "output": "...", "truncated": false, "snapshot": <snapshot> }`。
- 文件动作统一入口 `POST /instances/{id}/actions/file` body：
  `{ "actionId":"...", "expectedRevision":1, "operation":"list|read|write|upload|download|rename|delete|mkdir",
     "root":"instance|minecraft|mods|plugins|mcdr-config|mcdr-plugins", "path":"相对路径", "name":"单一名称",
     "content":"写/上传文本", "contentBase64":"上传二进制(可选)", "targetPath":"rename 新相对路径" }`
  → 完成后调用原生 `event`（`action`）并返回 `{ "snapshot": <snapshot>, "result": <任意列表/文本等> }`。
  后端必须逐次用原生 `prepareAction` 校验授权与 revision，再按 manifest 声明的 `operation`/`root` 执行；严格限制在对应实例目录内
  （解析后不得穿越、不跟随符号链接、拒绝 `..`/绝对路径/控制字符）。返回的 `result`：`list` 为 `{ "entries": [ { "name","isDirectory" } ] }`，
  `read` 为 `{ "content": "..." }`，`download` 为 `{ "contentBase64": "...", "name": "...", "size": 123 }`（≤256 KiB，前端可保存为文件），其余为 `{}`。
  该端点的 JSON 请求体上限为 **4 MiB**（文本 `content` 的 JSON 转义最坏约 6×；二进制用 `contentBase64`）；`content` / `contentBase64` 解码后的文件内容本身仍 ≤256 KiB（超过返回 413）。其他 JSON 端点请求体上限仍为 64 KiB。
- 媒体资源：`GET /media/{digest}/{assetId}`（允许 `?media_token=`，`AllowTokenScope(TokenScopes.Media, TokenScopes.Download)`；GET/HEAD only）。
  返回已安装包内声明的图片/视频字节；digest/assetId 必须来自库中对应安装，否则 404。前端用 `node.resourceUrl(path, 'media'|'download')`
  生成带令牌 URL（图片用 media；视频用 download）。

## 安全与边界

- 原生动作只返回声明/校验结果；命令发送、文件写入、宿主机任务均由后端再次核对 grants + expectedRevision（`prepareAction`/`command` 原生返回 null 即拒绝）。
- 绑定按 `userId+instanceId` 隔离；实例权限用 `Users.HasResourcePermission(userId, "server", id)`；管理操作 admin-only。
- 日志只进入原生引擎，不当作 HTML 渲染；前端 Vue 文本插值，不 `v-html`。
- 不把原生 session 暴露给前端；前端只拿到 snapshot/描述。
- 多节点：当前 MSLX.SDK 1.7.3 无 `PluginMultiNodeSupport`，尚不能声明；升级到含该成员的 SDK 后应声明 `SupportsMultiNode => PluginMultiNodeSupport.Unsupported`（仅主节点界面）。前端已按 skill 使用 `(window as any).MSLX_NodeContext?.use()`（缺失时回退宿主请求），不硬拼主节点地址；未适配时宿主会在子节点跳过本插件。

## 实现备注（当前主分支）

- 当前工作区 MSLX.SDK 为 1.7.3，尚无 `PluginMultiNodeSupport`，入口暂无法声明 `SupportsMultiNode`；升级 SDK 后应补 `Unsupported`（见上文多节点条目）。
- `host-task` 的 `exitCode` 以字符串返回；任务输出截断与状态语义沿用现有 Worker；`hostTasks` 默认关闭，需管理员启用并部署 Worker。
- 原生运行时：Windows x64 内嵌 `rolithax_schema.dll`（SHA-256 校验、提取到插件数据目录 `schema/runtime/win-x64`）；Linux/macOS 将匹配的 `librolithax_schema.so`/`.dylib` 放在插件数据目录的 `schema/`、`schema/runtime/` 或插件目录；缺失时安装/导入/绑定/面板/命令/动作等需要原生引擎的接口返回 501 可读说明（capabilities/sources/catalog/installed/uninstall/media 仍可用）。
- `reset` 的 `expectedRevision` 取 `snapshot.packageRevision`；绑定/重置会重建或递增当前用户+实例的会话版本，旧确认失效。前端轮询 `GET /instances/{id}/panel` 获取最新快照。
