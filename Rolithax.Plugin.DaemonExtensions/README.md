# Rolithax Launcher 扩展插件

由 **WLudy1012** 开发的 MSLX Daemon 第三方插件，为 **Rolithax Launcher** 提供统一的服务端扩展能力，集中承载客户端所需的整合与增强功能。
提供扫码配对、设备授权管理、服务端图标、资源中心远端直装，以及 Schema 能力发现和实例版本探测。插件以单个 DLL 分发；启用宿主机任务时单独部署低权限 Worker。
统一入口为 `RolithaxPlugin`，ID 为 `mslx-plugin-rolithax`，前端包名与此一致。
插件版本从 **1.0.0** 起，发布 tag 构建时自动同步 tag 版本；声明的最低 **MSLX Daemon 版本为 1.7.3**。
插件图标使用 `https://cdnjson.com/images/2026/10/10/ic_launcher_foreground.png`。

「Rolithax 中心」提供配对码生成、设备列表和扩展 API 设置。宽屏下配对操作与扩展设置并列显示，窄屏下顺序排列，设备列表可横向滚动。配对、实例图标和资源安装默认启用，宿主机任务默认关闭。已认证用户可读取状态，只有管理员可以修改。关闭资源安装后不再接受新任务，已创建任务仍可查询和取消。设备租约校验不受配对开关影响。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/plugin/mslx-plugin-rolithax/features` | 获取各项扩展 API 的启用状态 |
| PUT | `/api/plugin/mslx-plugin-rolithax/features/{feature}` | 管理员设置 `pairing`、`serverIcon`、`resourceInstall` 或 `hostTasks`，请求体为 `{ "enabled": true }` 或 `{ "enabled": false }` |

> Daemon 的 PluginManager 对每个程序集只识别第一个 `IPlugin` 实现，因此合并采用单一入口，
> 规范端点前缀为 `/api/plugin/mslx-plugin-rolithax/pair`、`/api/plugin/mslx-plugin-rolithax/icon` 和 `/api/plugin/mslx-plugin-rolithax/resources`。

## 安装

1. 运行 `pack.ps1`（需 .NET 10 SDK；`MSLX.SDK` 自动探测：仓库内 `MSLX-dev`、
   平级 `MSLX-dev`、平级 `RolithaxLauncher/MSLX-dev`；兼容本地旧目录 `MSLX-Android/MSLX-dev`，也可用 `-SdkDir` 或
   `-p:MSLX_SDK_DIR=<SDK 目录>` 指定）得到 `dist/Rolithax.Plugin.DaemonExtensions.dll`；
2. 将 `Rolithax.Plugin.DaemonExtensions.dll` 复制到 Daemon 数据目录的 `Plugins/` 子目录：
   - Windows：`%APPDATA%\MSLX\MSLXData\DaemonData\Plugins\`
   - macOS：`~/Library/Application Support/MSLX/MSLXData/DaemonData/Plugins/`
3. 重启 Daemon，或在面板插件管理中热加载；
4. 日志确认 Rolithax 扩展接口已挂载，再确认面板出现「Rolithax 中心」。

### 从旧版本升级

1. 停止 Daemon，移除旧 `MSLX.Plugin.AndroidThirdpartyAddons.dll`（旧 ID `mslx-plugin-android-thirdparty-addons`）、`MSLX.Plugin.AndroidExtensions.dll`（旧 ID `mslx-plugin-android-extensions`）、`MSLX.Plugin.Extras.dll` 或 `MSLX.Plugin.PairingServerIcon.dll`，再放入本版 `Rolithax.Plugin.DaemonExtensions.dll`，避免端点重复注册。
2. 保留 `PluginsData/mslx-pair/`、`PluginsData/mslx-icon/` 和 Daemon 用户数据；改名继续读取原数据位置，不要求重新配对。
3. 放入新的 `Rolithax.Plugin.DaemonExtensions.dll`，启动 Daemon 并刷新面板。Android 客户端需要使用新的规范接口前缀。

---

## 一、扫码配对（`/api/plugin/mslx-plugin-rolithax/pair`）

在已授权的客户端（Rolithax Launcher / 面板 / curl）生成**一次性配对二维码**，手机扫码后自动换取一枚
**独立受限**的 API Key，免去手输长 Key。每台配对设备对应一个独立的 Daemon 用户：可撤销、可过期
（默认 30 天，可选 1–365 天）、可审计，服务端只保存 API Key 前缀，完整 Key 仅返回给扫码设备一次。

每张配对码可携带一个可选的**链接名称**（`linkName`，最多 48 字）：它决定设备列表展示的名称和配对用户的显示名，
而不是客户端上报的设备名；留空时回退扫码设备上报的 `deviceName`。管理员可在「已配对设备」中重命名，
或调用 `PATCH /devices/{deviceId}/name`，设备记录与 Daemon 配对用户的显示名会同步更新。

`redeem` 允许匿名兑换；配置地址和设备管理要求 **admin** 角色，生成二维码要求登录用户。

### 授权期限与撤销

- **设备记录原子更新**：设备记录的读取、修改、写回在同一把锁内完成（兑换、撤销、过期清理互不覆盖）；兑换时先落设备记录、再创建用户，任何时刻都不会出现「Key 有效但管理列表里没有」的设备。撤销只有在确认对应用户已删除后才会把记录标成已撤销。
- **配对设备签发的新设备受上级约束**：配对设备也可以生成配对码，但新设备的到期时间不会晚于签发设备，签发设备被撤销、到期或删除时，它签发的下级设备一并失效（状态 `issuer-revoked` / `issuer-removed`）。
- **请求期校验**：本插件的全部接口在每次请求时核对配对设备的撤销、到期和签发链，失效的凭据当场删除并返回 401，不依赖定时清理。定时清理每分钟运行一次，并在插件加载时立即执行，用来收回停用期间到期的设备、已删除签发者名下的设备，以及没有设备记录的孤儿配对账号。
- **插件卸载即撤销**：Daemon 自身的 API Key 鉴权不识别设备到期时间，所以插件停用、移除或在面板中覆盖更新（调用 `OnUnload`）时会撤销全部配对设备（状态 `plugin-unloaded`），需要重新扫码。按下文「从旧版本升级」先停止 Daemon 再替换 DLL 不触发此行为。直接删除 DLL 且 Daemon 未走卸载流程时，插件没有机会收回凭据，请同时在用户管理中删除 `pair_` 开头的配对用户。
- **签发者失效即作废**：兑换时重新核对签发者仍然存在、`scope=full` 的签发者仍是管理员，并把权限收敛到签发者当前拥有的实例；签发者删除后，未兑换的配对码立即不可兑换。
- **替换旧设备需要出示旧 Key**：`redeem` 请求可带 `previousApiKey`。只有它对应一台未撤销、未到期、指纹与本次提交一致的已配对设备时，才会撤销该旧设备（其下级设备改挂到新设备）。仅凭 `deviceFingerprint` 不会撤销任何设备；不带或带错时新设备与现有设备并存，由管理员在设备列表中撤销。
- **链接名称与设备名分离**：`/codes` 接受可选的 `linkName`：去除首尾空白、把连续空白折叠为一个空格、清理控制字符，最多 48 个 Unicode 码点（中文与 emoji 均算 1 个字符）；出码时超长内容按码点截断并在响应中回传实际采用的 `linkName`。旧字段 `deviceNameHint` 保留兼容，仅当 `linkName` 缺省或清洗后为空时作为回退。兑换时链接名称优先取配对码中的自定义名称，否则回退请求里的 `deviceName`；结果写入 `DeviceRecord.Name`（设备列表 `name` 字段值）与配对用户显示名 `配对设备 <链接名称>`（前缀保留）。客户端上报的原始设备名只保存在设备记录 `deviceName` 中供审计，不出现在设备列表响应里；旧记录首次重命名时会把原 `Name` 留存为 `deviceName`。
- **管理员重命名链接名称**：`PATCH /devices/{deviceId}/name`（body `{ "linkName": "..." }`）先校验 1–48 字并拒绝空名称/纯控制字符，再同步更新 `DeviceRecord.Name` 与对应用户的 `Name`（`UpdateUser`），保留其 API Key、密码哈希、角色与实例资源。空名称或超长返回 400，设备不存在返回 404，设备已撤销/已过期或配对用户不存在返回 409，同步用户或保存记录失败返回 500（保存失败会尝试回滚用户显示名），成功返回 `{ deviceId, linkName }`；日志记录旧名 → 新名、设备 ID 与操作者。重命名不会改变设备到期时间、权限或凭据。

首次安装时需要管理员在面板中保存 Daemon 对外地址；未配置地址时，`/codes` 会返回 400，避免二维码携带不可访问的请求地址。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/config` | 读取已保存的 Daemon 地址和当前用户可执行的操作 |
| PUT | `/config` | 管理员保存 Daemon 对外地址 |
| POST | `/codes` | 生成一次性配对码（TTL 120s，仅内存保存）。管理员可选择 `scope=full\|limited` 和 `resources[]`；普通用户强制使用自己的资源权限。可选 `linkName` 设置链接名称（最多 48 字），留空则兑换时回退 `deviceName`；响应回传实际采用的 `linkName`（未指定时省略） |
| POST | `/redeem` | 兑换配对码（匿名端点，插件内部强校验：HMAC 签名 / 时效 / 一次性 / IP 限速与失败锁定 / 签发者仍有效）。链接名称优先取配对码中的自定义名称，否则回退 `deviceName`；响应回传 `linkName`。可选 `previousApiKey` 用于换发同一设备的旧凭据 |
| GET | `/devices` | 已配对设备列表（脱敏：`name` 即链接名称，另含 Key 前缀、指纹前缀、状态、有效期） |
| POST | `/devices/{deviceId}/revoke` | 撤销设备（删除配对用户，Key 立即失效） |
| PATCH | `/devices/{deviceId}/name` | 管理员重命名链接名称（body `{ "linkName": "..." }`，1–48 字），同步设备记录与配对用户显示名，成功返回 `{ deviceId, linkName }` |

二维码载荷为 `mslxp1:` + Base64Url(JSON)，`payload` 字段即二维码原文；面板与 App 只负责显示/回传，
**不自行拼装或验签**（客户端无安装密钥）。配对码 120 秒过期、单次使用、仅内存保存；同 IP 每分钟
最多 10 次兑换、连续失败 5 次临时锁定 15 分钟。

## 二、服务端图标（`/api/plugin/mslx-plugin-rolithax/icon`）

为实例统一提供图标，供 App / 面板实例卡片展示。**来源优先级**（结果带 24 小时磁盘缓存）：
实例目录 `server-icon.png` → 插件磁盘缓存 → 第三方状态 API（`mcsrvstat.us` → `mcstatus.io`，
仅当 `server.properties` 显式配置了**公网** `server-ip` 才外发）。无可用来源返回 `404 + message`。

逐实例校验 `server:{id}` 资源权限（admin / system-admin 直通）。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/server/{id}` | 返回图标 PNG 字节流（`image/png`）；无图标时返回 `{code,message}` JSON |
| POST | `/server/{id}/refresh` | 清除该实例的第三方图标磁盘缓存，下次请求重新拉取 |

## 三、资源中心远端直装（`/api/plugin/mslx-plugin-rolithax/resources`）

客户端提交 Modrinth v3 或 CurseForge 项目与版本清单后，插件在 Daemon 所在机直接下载到实例目录，资源包不会经过客户端中转。每次任务都会重新读取对应来源的元数据并校验项目与版本对应关系、游戏版本、加载器、服务端兼容性、摘要、依赖和冲突。写入前按实例加锁，检查文件大小和安全路径，在实例目录内暂存后原子替换；失败时回滚并保留无法恢复的备份。

插件按当前 Daemon 用户逐个检查 `server:{id}` 实例权限。任务查询和取消仅允许发起任务的用户操作。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/install` | 启动远端安装任务。请求包含 `instanceId`、`gameVersion`、`loader` 和 `items[]`（`provider`、`projectId`、`versionId`、`type`）；`provider` 支持 `modrinth` 与 `curseforge`（CurseForge 仅 `mod`，编号须为正整数，分别对应 projectId 与 fileId） |
| GET | `/install/{id}` | 查询任务进度与安装文件清单 |
| POST | `/install/{id}/cancel` | 请求取消尚未结束的任务 |

支持 `mod`、`plugin`、`datapack`、`modpack` 四种类型（CurseForge 仅支持 `mod`）。整合包只安装服务端可用的文件。按 [Modrinth 格式说明](https://support.modrinth.com/en/articles/8802351-modrinth-modpack-format-mrpack) 先合并 `overrides/`，再用 `server-overrides/` 替换包内同名文件。实例中已有的配置会保留。安装时会拒绝超出大小上限、缺少可信摘要、越过实例目录或经过符号链接的目标。数据包世界名读取实例 `server.properties` 的 `level-name`：忽略注释、键值两侧空白，兼容 `=` 与 `:` 分隔符；值为空或缺失时回退实例目录 `instance.json` 的 `levelName`，最后回退 `world`。

### 来源与元数据校验

- **Modrinth**：优先使用官方 v3 `project` / `version` 接口读取元数据；官方 API 不可达或失败时回退 MCIM 的 Modrinth v2 镜像（`https://mod.mcimirror.top/modrinth/v2/`，与客户端搜索/解析一致），两处都失败时返回可读错误。无论来源均重新校验 `project_types`/`project_type`、加载器、`game_versions`、服务端环境、依赖（required / incompatible / 固定版本）与 SHA-512（兼容 SHA-256/SHA-1），并支持整合包展开。
- **CurseForge**：仅接受 `type=mod`（其它类型在 `POST /install` 时直接返回 400）。使用 MSLAPI 公共令牌 `GET https://api.mslmc.cn/v4/software/cf_token`，将其 `data` Base64 解码后作为 `x-api-key`（仅内存缓存约 12 小时；401/403 时失效并刷新一次）；优先经 MCIM 镜像 `https://mod.mcimirror.top/curseforge/v1/` 读取 mod 与单文件元数据，失败时回退官方 API `https://api.curseforge.com/v1/`。**不需要个人 CurseForge API Key**，令牌只放在请求头中，不写日志、不进错误信息。
- CurseForge 文件必须 `isAvailable != false`，`gameVersions` 包含请求的 Minecraft 版本与对应加载器（Forge / NeoForge / Fabric / Quilt / LiteLoader / Cauldron），非纯客户端（含 `Client` 时必须同时含 `Server`），带 `algo=1` 的 40 位十六进制 SHA-1 摘要，且文件名为安全的 `.jar`。依赖中 `relationType=3`（必需）必须出现在同一请求批次的 CurseForge 模组中（带固定版本要求时版本必须一致），`relationType=5`（不兼容）不得与批次中共存；embedded（1/6）与 optional 等其它关系忽略。
- **跨来源依赖等价复用**：与共享解析器一致，按 `slug` 与规范化名称（去首尾空白、小写、连续空白折叠为单空格）识别 Modrinth / CurseForge 的同一模组。同来源未选中的必需依赖会再查询对应来源的依赖项目元数据：若身份与另一来源已选项重叠且没有固定版本要求，则视为已满足；固定版本要求不会由另一来源放宽，不兼容依赖命中另一来源已选项同样阻断。依赖元数据查询结果不加入已选身份集合。

### 下载与镜像

下载按候选顺序逐个尝试，每个候选都重新校验 HTTPS、默认端口、无凭据和主机白名单，并校验摘要与声明长度；失败会清理暂存文件后尝试下一候选，全部失败时返回包含文件名、尝试来源数和最后原因的清晰错误。

- CurseForge：`downloadUrl` 存在时必须为白名单内的 HTTPS 地址，按 `/files/{a}/{b}/{name}`（或 `mediafilez.forgecdn.net` 同形路径）生成 `mod.mcimirror.top` → `v2.mirrors.mslmc.cn/resources/curseforge` → 原始地址；缺省时按 `fileId` 构造（`a = fileId / 1000`，`b = fileId % 1000`，**余数不补零**），候选依次为 MCIM → MSLMC → 官方 `edge.forgecdn.net`。目标路径沿用实例布局的模组目录（默认 `mods/<file>`），同名文件沿用现有备份与回滚逻辑。
- Modrinth：`cdn.modrinth.com` / `cdn.modrinth.net` 的 `/data/...` 文件优先 `mod.mcimirror.top/data/...` → `v2.mirrors.mslmc.cn/resources/modrinth/...` → 原始 URL（保留查询串）。整合包 manifest 的 `downloads[]` 中所有 URL 及其镜像候选按声明顺序逐个尝试，不再只取第一项；相对或非法 URL 仍会被拒绝。
- 允许的下载主机：`cdn.modrinth.com`、`cdn.modrinth.net`、`edge.forgecdn.net`、`mediafilez.forgecdn.net`、`mod.mcimirror.top`、`v2.mirrors.mslmc.cn`。

安装限额（每个任务）：

- 暂存区总量上限 4 GB，下载的资源文件、整合包内清单列出的下载文件、解压出的覆盖文件共用同一份配额；以实际写入的字节计量，压缩条目或清单里声明的大小只用于提前拒绝，整合包本体展开后立即释放配额。
- 单个文件 1 GB；任务内文件数量上限 20000，整合包条目数上限 40000，清单 4 MB。
- 暂存期间持续检查实例所在磁盘，剩余空间低于 1 GB 时中止并回滚。

---

普通用户生成二维码时，服务端忽略请求中的 `scope` 和 `resources`，直接复制当前登录用户的 `Resources`，新设备角色固定为 `user`。管理员可生成完整权限设备，也可生成指定实例的受限设备。任何登录用户生成二维码时都可以填写可选的链接名称；重命名设备仅管理员可操作。

## 数据位置

- 扩展 API 开关：插件 `mslx-plugin-rolithax` 的配置项 `enabledApis`。
- 配对配置：`<AppData>/PluginsData/mslx-pair/Config.json`（安装密钥 + Daemon 地址 + 设备记录；`Name` 为链接名称，设备记录另含签发者 `issuedBy` 与仅作审计的原始设备名 `deviceName`）
- 图标缓存：`<AppData>/PluginsData/mslx-icon/IconCache/<实例 id>.png`（TTL 24 小时）
- 配对设备对应的用户：Daemon `UserList.json` 中用户名形如 `pair_dxxxxxxxxxx`，显示名形如 `配对设备 <链接名称>`；管理员重命名链接名称时会同步更新该显示名

## Rolithax Schema 接口

下表相对于 `/api/plugin/mslx-plugin-rolithax/schema`。接口使用普通 Daemon 凭据，实例相关请求逐次检查资源权限和设备租约。配对兑换返回的 `pluginVersion`、`protocolVersion` 是新增字段，原二维码格式保持兼容。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/capabilities` | 扩展版本、协议号、MCDR 布局、版本探测和宿主机任务可用状态 |
| GET | `/instances/{id}/layout` | 获取当前实例下的 Minecraft 工作目录、MCDR 插件目录、游戏插件目录和模组目录 |
| POST | `/instances/{id}/preflight` | 读取指定插件或模组的归档元数据。传入 `kind`（`mcdrPlugin`、`minecraftPlugin` 或 `mod`）和 `target`，得到 `found`、`missing` 或 `unknown` |
| GET | `/instances/{id}/tasks` | 获取当前账户获准使用的宿主机任务 |
| POST | `/instances/{id}/tasks/{taskId}/run` | 运行已授权的预设任务，请求体留空或传入空对象 |

布局适配 MSLX 管理的 MCDR 实例，读取实例内的简单 `working_directory` 和 `plugin_directories` 配置。元数据探测支持 MCDR 打包或目录插件、Paper/Bukkit 描述文件、Fabric/Quilt JSON 以及 Forge/NeoForge TOML。Forge 的 `${file.jarVersion}` 从归档主清单的 `Implementation-Version` 读取。其他运行时表达式、单文件插件或无法可靠读取的内容返回未知。结果表示检测到的文件版本，无法判断对应模组是否已在进程中加载。

宿主机预设和权限由独立进程管理，部署与授权见 [Worker 说明](../Rolithax.Schema.Worker/README.md)。

## Rolithax Schema Web（Web 面板）

独立菜单 **「Rolithax Schema」**（路由 `/mslx-plugin-rolithax-schema`）提供 Web 端完整的 Rolithax Schema 使用体验，接口约定见 [docs/schema-web-api.md](../docs/schema-web-api.md)：

- **插件中心**：管理插件源（默认官方 GitHub 源，可增删 HTTPS 源）；按源浏览目录、搜索、安装/更新、上传 ZIP 导入、卸载；普通用户可浏览，安装/导入/卸载与源变更仅管理员可操作。
- **控制台面板**：选择有权限的实例后，未绑定显示内置 Paper 面板；绑定向导先做版本预检（不兼容禁止绑定、未知需确认），逐项勾选命令/动作授权；绑定后实时回放日志并轮询快照，支持解绑、重置、标记 stale、查看日志证据。渲染 SDK 1–3 快照的全部控件（section/row/expander/tabs/tab/text/status/badge/metric/progress/list/field/toggle/select/option/button/divider/image/video）。
- **命令与动作**：命令分两步（准备得到精确命令 → 用户确认 → 发送），后端重新用原生 `command` 校验 grants/参数/revision 并要求结果与确认字符串全等后再 `SendCommand`；`host-task` 走管理员启用的 Worker 任务；`file` 动作在实例目录沙箱内实现 list/read/write/upload/download/rename/delete/mkdir，逐次用原生 `prepareAction` 校验授权并回调 Lua `action` 事件。
- **媒体**：图片/视频经带降权凭据的 `/media/{digest}/{assetId}` 提供（`AllowTokenScope(Media, Download)`）；前端使用节点上下文 `resourceUrl` 或降权 token，不把主凭据放 URL。
- **安全边界**：新接口位于 `/api/plugin/mslx-plugin-rolithax/schema/web`，实例接口逐次校验 `server:{id}` 资源权限，绑定按 `userId+instanceId` 隔离；插件库/源/安装变更 admin-only；文件路径防穿越/符号链接；日志只交给原生引擎，不作为 HTML。

### 原生运行时与平台边界

- 插件 DLL 内嵌 **Windows x64** 原生运行时 `SchemaAssets/win-x64/rolithax_schema.dll`（来自 Rolithax Launcher `native/schema`，SHA-256 `d7c54260…2da219e4`）；首次需要时提取到插件数据目录并校验 SHA-256 后加载。该原生库仅加载系统依赖（KERNEL32），不执行未声明的插件包文件；插件定义/规则仍由同一引擎校验后运行。
- **Linux/macOS**：可将与当前 Rolithax Schema 0.1.0 协议匹配的 `librolithax_schema.so`（macOS 为 `.dylib`）放到插件数据目录的 `schema/`、`schema/runtime/` 或插件目录下（Windows 也支持在 `schema/runtime/`、`schema/` 或插件目录放置同名 DLL 覆盖内嵌版本）；缺失时 `/capabilities.schemaRuntime=false`，面板页显示可读降级，浏览插件源/目录、查看已安装、卸载与媒体仍可用；**安装/导入/绑定面板/命令与动作需要原生引擎**，会返回 501 可读说明。
- 原生引擎不可用时，运行时相关接口返回 501 与中文说明；不会用简化解析器冒充完整引擎。
- 测试：`SchemaWebPureTests`/`SchemaWebNativeTests`/`SchemaWebHttpTests` 覆盖库/源验证、原生会话、绑定/命令/文件沙箱/媒体/鉴权等；Linux CI 上依赖原生 DLL 的测试会按能力跳过，运行完整套件时需提供匹配的原生引擎。

```powershell
# 全量回归（Windows 含原生集成）
dotnet test ./Rolithax.Plugin.DaemonExtensions.Tests -c Release -p:MSLX_SDK_DIR=<MSLX.SDK 目录>
# 前端
cd Frontend; pnpm typecheck; pnpm test; pnpm build
# 插件合规审计（在仓库根运行）
npx @mslteam/mslx-plugin-dev-skill audit
```

## 回归测试

```powershell
dotnet test ./Rolithax.Plugin.DaemonExtensions.Tests -p:MSLX_SDK_DIR=<MSLX.SDK 目录>
```

测试用内存实现替身替换 Daemon 的用户与插件配置，覆盖并发更新、派生凭据、设备替换、期限与卸载、签发者失效、安装限额，自定义链接名称（出码清洗/兼容回退/码点截断、兑换优先级、列表字段、管理员重命名校验/同步/错误语义/HTTP 鉴权），以及 CurseForge 元数据/依赖/摘要/文件名校验、镜像候选顺序与主机白名单、Modrinth 官方元数据失败→MCIM v2 镜像回退、Modrinth 文件及整合包 manifest 候选回退。
