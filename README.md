# Rolithax Launcher Daemon 扩展

为 **Rolithax Launcher** 提供配套服务端能力的 MSLX Daemon 插件。当前包含设备扫码配对、实例图标和资源中心远端直装；后续客户端增强功能统一扩展在此插件中。

| 项目 | 值 |
| --- | --- |
| 插件 ID | `mslx-plugin-rolithax` |
| 程序集与目录 | `Rolithax.Plugin.DaemonExtensions` |
| 当前发布 | [v1.5.0](release-notes/v1.5.0.md)（发布构建使用 tag 版本） |
| 最低 MSLX Daemon 版本 | `1.7.3` |
| Android 包名 | `com.wludy.rolithax.launcher` |

插件按单个 DLL 分发，WebPanel 前端构建物嵌入 DLL。插件 ID 与前端包名一致；API 路由遵循 MSLX Daemon 插件规范，保留 `mslx-plugin-rolithax` 前缀。

## 功能

- **扫码配对**：生成一次性二维码，为设备签发独立、可过期和可撤销的受限 API Key。支持自定义链接名称（可选，最多 48 字，留空回退扫码设备名），设备列表显示链接名称而非设备名，管理员可随时重命名并同步配对用户显示名。设备规律使用插件 API 时会自动续签：最近 2 天内有活动、且最近 7 天至少 2 个活跃日，才在到期前 7 天延长 7 天（12 小时冷却；签发设备到期仍是上限）。初始 TTL 是首次租期而非硬上限，规律使用可以继续滚动，单次最多延长到当前时间 + 365 天；长期闲置或中断后仅恢复一次的设备不会续签。
- **实例图标**：读取实例图标并按需查询公网状态服务，使用本地磁盘缓存。
- **资源中心远端直装**：Daemon 所在机器直接从 Modrinth 或 CurseForge 下载资源到目标实例，不经客户端中转；支持模组、插件、数据包与整合包（CurseForge 仅模组），国内下载走 MCIM/MSLMC 镜像并回退官方 CDN。按实例权限、兼容性、依赖和摘要校验后在暂存区提交文件；Modrinth 元数据官方不可达时回退 MCIM v2 镜像，CurseForge 使用 MSLAPI 公共令牌经 MCIM/官方读取元数据。
- **Rolithax Schema Web（全功能面板）**：在独立菜单「Rolithax Schema」中浏览/管理插件源与已安装 Schema 插件（安装、ZIP 导入、卸载、多源），为实例绑定面板并授权命令/动作，实时回放控制台日志；支持 SDK 1–3 快照的全部控件、命令两步确认、文件动作、宿主机任务、版本预检与媒体资源。后端复用 Rolithax Schema 原生 C++ 引擎（Windows x64 已内嵌；其他平台放置 `librolithax_schema.so`/`.dylib` 后可用，否则返回可读降级），详见 [Schema Web 接口约定](docs/schema-web-api.md)。
- **Rolithax 中心**：在独立菜单生成配对码（可设置链接名称）、管理已配对设备（可重命名链接名称），并查看和配置扩展 API 的启用状态；页面支持桌面和移动端布局。

详细路由、权限和迁移说明见 [`Rolithax.Plugin.DaemonExtensions/README.md`](Rolithax.Plugin.DaemonExtensions/README.md)。

## 构建

需要 .NET 10 SDK、Node.js 与 pnpm。MSLX SDK 可通过 `-SdkDir` 指定；未指定时脚本会从当前工作区的 `MSLX-dev` 目录自动探测。

```powershell
./Rolithax.Plugin.DaemonExtensions/pack.ps1 -BuildFrontend -SdkDir D:/MSLX/MSLX-dev/MSLX.SDK
```

产物位于 `Rolithax.Plugin.DaemonExtensions/dist/`：

- `Rolithax.Plugin.DaemonExtensions.dll`：Daemon 插件本体。
- `Rolithax.Plugin.DaemonExtensions.zip`：DLL 和安装说明。

单独检查前端：

```powershell
cd Rolithax.Plugin.DaemonExtensions/Frontend
pnpm install --frozen-lockfile
pnpm typecheck
pnpm build
```

前端包名为 `mslx-plugin-rolithax`，输出入口为 `Frontend/dist/mslx-plugin-entry.js`。该固定入口随 DLL 内嵌；修改前端后应先重新构建，再执行插件打包。插件图标使用指定的 CDN 链接，CNB 构建使用仓库内的前端构建产物。

构建与回归测试可分别执行：

```powershell
dotnet build ./Rolithax.Plugin.DaemonExtensions/Rolithax.Plugin.DaemonExtensions.csproj -c Release -p:MSLX_SDK_DIR=<MSLX.SDK 目录>
dotnet test ./Rolithax.Plugin.DaemonExtensions.Tests/Rolithax.Plugin.DaemonExtensions.Tests.csproj -c Release -p:MSLX_SDK_DIR=<MSLX.SDK 目录>
```

前端开发壳仅显示说明页，实际插件页面由 Daemon WebPanel 加载；界面联调需要在宿主加载插件。

## 安装与升级

把 `Rolithax.Plugin.DaemonExtensions.dll` 放到 Daemon 数据目录下的 `Plugins/`，随后重启 Daemon 或从插件管理页热加载。Daemon 运行版本低于 `1.7.3` 时不满足本插件要求。

更换旧插件时先停掉 Daemon，再移除旧版程序集，避免重复注册路由。请保留 `PluginsData/mslx-pair/`、`PluginsData/mslx-icon/` 和 Daemon 用户数据；新版仍读取现有配对配置与图标缓存。

宿主机任务和命令版本检查依赖独立 Worker。插件包内已内嵌 Windows x64、Linux x64、macOS 四个平台的 Worker 归档，管理员可在「Rolithax 中心」的「宿主机 Worker」卡片一键部署（兼容模式：以 Daemon 当前账户运行，可能是管理员/SYSTEM，隔离性低于独立账户部署）；生产环境仍建议按 [Worker 部署说明](Rolithax.Schema.Worker/README.md) 用独立低权限账户手动安装。手动部署时 Daemon 的 `ROLITHAX_SCHEMA_WORKER_LINK` 优先于插件配置。

## 自动构建

- GitHub Actions 普通分支推送及 PR 执行前端类型检查、前端构建、.NET 构建和回归测试。`main` 推送还会运行打包与 CNB 同步。推送 `v*` tag 时将插件 DLL、插件 ZIP 和各平台的 Worker ZIP 发布到 GitHub Release；发布构建固定检出 MSLX v1.7.3 源码。
- 日常开发推送 `dev`，检查成功后可从 `rolithax-plugin-dev` 工件下载开发版 DLL；它不替代正式发布版本。
- CNB：`main` 推送执行前端类型检查与构建、插件构建、回归测试、Worker 编译和内嵌前端校验；`v*` tag 用固定的 MSLX v1.7.3 源码构建 DLL/ZIP 与四个平台的 Worker ZIP，发布 CNB Release 后逐个校验附件可下载。Beta tag 在 CNB 只标为预发布，不占用 latest。
- 两个渠道对同一 tag 各自构建，同名产物字节与 SHA-256 不同；安装与校验请以所选渠道 Release 公布的摘要为准。

## 致谢

本项目基于 MSLX Daemon SDK 开发，接口设计遵循 [MSLX 插件开发规范](https://mslx.mslmc.cn/plugin-dev/init/start/)。
