# 🎧 SonicRoute v2.20（Beta 预发布说明）

> **状态**：Beta 分支源码说明（**尚未正式发布 / 未打 `v2.20` tag**）。当前 GitHub 已发布的最新正式版仍为 [v2.10](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.10)，Android 最新已发布正式版仍为 [v1.3](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.3)。正式构建并发布后，将补齐发布日期、资产下载直链与 SHA-256。
>
> **主题** 原生插件系统、自动化扩展（9 种触发 / 42 项动作）、双通道更新统一、UI 与资源生命周期优化、Windows Link 盘符共享与 Android 1.4 联动 · [📥 GitHub 发行页](https://github.com/kunkunkunQoQ/SonicRoute/releases) · [🧩 插件仓库](https://github.com/kunkunkunQoQ/SonicRoute-Plugins) · [📖 插件协议](PLUGIN_PROTOCOL.md) · [🤖 AI 插件速查](AI_PLUGIN_GUIDE.md)

---

## ✨ 更新亮点

- 🧩 **原生插件系统（Full / Lite）**。内置单文件 Native AOT 兼容的原生插件宿主（`api:1`），支持纯声明式 JSON、独立进程/脚本、原生 DSP 与混合包四种运行时，并开放可自定义侧边栏、托盘/右键菜单扩展、批量导入、目录热重载、安全模式及 `.srconfig` 插件设置/视图状态迁移。
- 🤖 **自动化扩展与条件加固（Full / Lite）**。枚举扩展至 **9 种触发方式与 42 项有效动作**（新增外部音源接入/断开触发器 6/7 [仅 Full]、插件事件触发器 8 与插件动作 43；编号 39、40 继续停用），规则编辑器可妥善处理不可用插件条件。
- 🔄 **更新检查通道统一与界面简化（Full / Lite）**。手动检查同时查询 Stable 与 Beta，后台自动检查仅限 Stable（忽略 Beta 通知）。新增主窗口跨显示器/DPI 位置记忆、闲置 **25 秒**释放共享 Direct2D 图形资源与已解码图标；移除冗余的「启动时只显示托盘图标」开关和快速面板「全局播放静音」按钮。
- 💽 **Windows Link 盘符共享（Full）**。文件共享新增本地盘符/驱动器共享开关与目录树/传输链路加固（系统盘操作含提示保护），延续局域网直连优先与可选外网中继边界。
- 📱 **整机传声到手机与 Android 1.4 联动（Full）**。快速面板与路由画布新增「电脑全部声音」（将主音量左侧喇叭拖到手机列表启用双端同时播放）；适配 Android 1.4 预发布版的热点发现（UDP `41077`）、共享请求横幅与授权复用时长、系统整屏远程操控（`display.input` / `input_v1`）、自适应 SRAP 视频流及可选前台纯文本剪贴板，并保留固定应用图标离线显示。
- 🔧 **ADB 配对与传输可靠性（Full）**。采用 Android TLS Exporter 标签与 BoringSSL 配对参数，修复小米手机仅组播 ADB 配对回复、隔离无线连接交接、分离 DNS-SD 角色、保护守护进程切换期间的活动 USB 会话并简化服务序列号地址匹配。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 原生插件系统

- **四种运行时**：`declarative`（纯 JSON 皮肤、页面、托盘/右键菜单、快捷键、低频事件与 `sequence`/`setState` 动作，无子进程或定时器）、`process`（`.exe` / `.ps1` [默认 PS 5.1 自动 `-ExecutionPolicy Bypass`，可选 `pwsh`] / `.py` / `.js` / `.mjs`）、`native_dsp`（与宿主同架构 DLL）以及 `hybrid`（进程界面 + 原生 DSP）。
- **导入、升级与热重载**：支持多选或混合拖放 `.srplugin` / 含清单文件夹（单批最多 64 项，逐项校验）；同 ID 覆盖升级保留 `PluginData`、导航偏好与有效设置（权限扩大或更换 `runtime` 须重新授权）。目录导入后可在详情页手动开启目录热重载（500 ms 防抖）。
- **侧边栏与原生界面**：插件页接入可滚动原生侧边栏，支持分组、自定义图标、排序、显隐与实时徽标；提供 `row`/`column`/`grid`/`stack`/`scroll`/`collapsible`/`slider`/`range_slider`/`knob`/`reorder_list`/`curve`/`meter`/`spectrum`、画布悬停与光标、`ui.resize`/`ui.prompt`、主题强调色同步与宿主别名/图标对齐。
- **音频 DSP、协作与控制**：支持多轨共享环（带丢帧与时间戳、按流切换 `dry`/`wet`）、独立流 DSP 实例、`dsp.reset`/`dsp.presets` 预设桥接、曲线与遥测锁分离、插件间协作（`plugins.connect` / `peer.list` / `peer.describe`），以及结构化 `control.read`/`control.write`（禁止通过插件启用可执行脚本规则）。
- **安全边界与配置恢复**：提供 `--safe-mode --main` 安全模式（已有实例运行则退出码 `6`），跳过启用索引恢复与代码加载但保留浏览/停用/移除。`.srconfig` 可独立确认导出插件设置、DSP 参数/旁路、实例顺序、导航偏好与持久 `ViewState`（恢复超 524,288 字符报错拒绝，写入后默认停用需重新启用）；不迁移包体、私有数据、热重载路径或授权。完整协议见 [PLUGIN_PROTOCOL.md](PLUGIN_PROTOCOL.md) 与 [AI_PLUGIN_GUIDE.md](AI_PLUGIN_GUIDE.md)。

### 2. Full 与 Lite · 自动化、更新与桌面体验

- **自动化**：在 `v2.10` 的 6 种触发 / 41 项有效动作基础上，新增 `ExternalAudioConnected (6)`、`ExternalAudioDisconnected (7)`（仅 Full）、`Plugin (8)` 触发器与 `Plugin (43)` 动作（当前共 9 种触发、42 项有效动作，39/40 继续停用）。不可用插件条件在规则编辑器中会正确提示/保护。
- **更新发现**：统一 Stable 与 Beta 的检查逻辑——手动检查可发现两通道更新，后台自动检查仅限 Stable 且不弹 Beta 通知。
- **窗口与绘制性能**：`MainWindowPlacement` 保存主窗口普通位置与最大化状态，并在恢复时按多显示器/DPI 工作区钳制。共享 Direct2D 上下文复用单一渲染模式以加快主窗口重开；闲置 **25 秒**且确认无活动窗口/保留目标后，统一回收上下文、已解码图标与发布说明布局（保留在途图标请求）。限制页面与导航切换期间的重绘范围，面板边框置于内容之上，节日特效改为构建期显式启用。
- **界面精简**：移除设置页「启动时只显示托盘图标」开关（未开启「启动时显示快速面板」且无 `--main`/`--panel` 参数时默认仅托盘启动）；移除快速面板「全局播放静音」按钮，继续保留全局麦克风静音（`Ctrl+Shift+N`）与应用静音（`Ctrl+Shift+M`）。

### 3. Full · Windows Link 盘符共享

- 文件共享页面增加本地逻辑驱动器（Fixed / Removable / RAM / CDRom）共享开关，配合目录树校验与传输链路调整，延续局域网直连优先、可选自建外网中继与不含屏幕/窗口共享的产品边界。

### 4. Full · 整机传声到手机、Android 1.4 联动与 ADB 加固

- **「电脑全部声音」到手机**：展开快速面板中的手机伴随窗，将主音量左侧的喇叭图标拖入手机列表区，即可开启「双端同时播放」（支持 USB ADB、无线 ADB 与手机 App）。「电脑全部声音」同时进入快速面板与路由画布，支持音量、静音、分组、多路转发、各路增益与自动化；手机 App 单次接收一路音轨，点击展开行可退出停止。
- **热点发现（Android 1.4 预发布）**：电脑连接手机热点后，可在配对卡片查找附近手机或手填 IP:端口并核对 8 位验证码；发现探测仅向当前 Wi-Fi 子网网关单播 UDP `41077`。
- **低打扰授权与整屏操控（Android 1.4 预发布）**：配合 Android 1.4 支持顶部共享请求横幅（直点允许/拒绝）与可配置授权复用时长（本次连接会话 / 停播后 15 分钟 / 停播后 1 分钟）。App 系统投屏新增可选整屏远程操控（`display.input`、`input_v1` 独立二进制输入流，支持 Shizuku/Root 原生输入与零后台事件无障碍双引擎；独立应用虚拟屏 `display.virtual` 仍需 ADB）。
- **自适应视频、耗时与前台剪贴板**：设备流媒体卡片按手机配置 SRAP 投屏（默认 6 Mbit/s 60 fps，协商码率/帧率上限、降帧保码率、断流恢复、旋转合并、分段延迟统计与默认关闭的前台纯文本剪贴板读写，单次 ≤ 4096 UTF-8 字节）。后台自动剪贴板同步与文件传输继续使用 ADB。固定应用图标按设备与包名离线缓存。
- **ADB 配对与传输稳定性**：修复 Android 无线调试配对 TLS Exporter 标签与 BoringSSL 参数互操作，支持小米手机仅组播配对回复；隔离无线连接交接与 DNS-SD 角色，保留配对码显示并允许直接输入连接端口；守护进程切换期间保留活动 USB 附着，跟踪热插拔并清理自有转发与 Wi-Fi 别名。

### 5. 已知限制与验证范围

- **预发布状态**：本说明对应 Beta 分支 `2.20` 源码与尚未发布 tag 的 Android `1.4` 源码；性能基准文档中的实测数据仍来自已发布的 `v2.02 x64`，不改标为 `v2.20`。
- **插件安全**：进程插件拥有当前用户系统权限，原生 DLL 与宿主同进程运行；宿主不提供操作系统级沙箱，仅应启用完全信任的来源。
- **跨端边界**：热点发现、共享横幅与复用时长、整屏远程操控与可选前台剪贴板需要 Android `1.4` 配合；实际热点兼容性、小米/各厂商 ROM 权限、无障碍受限设置、真机延迟与听感仍需在目标硬件验证。
- **发布附件**：`v2.20` 尚未发布，当前不含下载直链与 SHA-256。

---

<details>
<summary>English release notes (Beta prerelease)</summary>

> **Status**: Beta branch notes (**not yet released or tagged `v2.20`**). The latest published Stable release remains [v2.10](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.10), and the latest published Android release remains [v1.3](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.3). Exact release date, download links, and SHA-256 checksums will be added upon publication.

## What’s new

- **Native plugin system (Full / Lite).** Native AOT–compatible plugin host (`api:1`) supporting four runtimes (`declarative`, `process`, `native_dsp`, `hybrid`), multi-select/drag-drop batch import (up to 64 items), opt-in directory hot reload (500 ms debounce), `--safe-mode --main`, customizable scrollable sidebar pages, tray/context menus, native DSP chains/presets/analysis, plugin collaboration (`plugins.connect`), structured `control.read`/`control.write`, and opt-in `.srconfig` plugin settings/`ViewState` backup (524,288-char limit on restore).
- **Automation expansion (Full / Lite).** Expanded to **9 triggers and 42 valid actions** (adding `ExternalAudioConnected (6)` and `ExternalAudioDisconnected (7)` [Full only], `Plugin (8)`, and `Plugin (43)`; IDs 39 and 40 remain retired), with improved editor handling for unavailable plugin conditions.
- **Unified update checks & UI refinements (Full / Lite).** Manual checks query both Stable and Beta while background checks remain Stable-only. Persists main-window placement across monitors and DPI; speeds up reopen and releases idle shared Direct2D graphics, decoded icons, and release-note layouts after **25 seconds**; limits transition redraws; draws panel borders above content; makes holiday effects opt-in at build time. Removes the redundant “Start minimized to tray” toggle (tray-only is now the default unless Quick Panel on startup or `--main`/`--panel` is requested) and removes the Quick Panel global playback mute button (global mic mute `Ctrl+Shift+N` and per-app mute `Ctrl+Shift+M` remain).
- **Windows Link drive sharing (Full).** Adds local logical drive sharing toggles with directory-tree validation and transport updates while keeping LAN-first direct connections and optional self-hosted relay boundaries unchanged (no screen/window sharing).
- **Whole-PC audio to phone & Android 1.4 integration (Full).** Drag the speaker icon next to master volume onto the phone list to play all PC audio on both devices (“PC audio” appears in Quick Panel and the routing canvas). Integrates with Android 1.4 prerelease features: hotspot gateway discovery (UDP `41077`), low-friction sharing consent banners and reusable-grant duration (session / 15 min / 1 min), opt-in whole-screen remote control (`display.input` / `input_v1` with dual privileged/accessibility engines; `display.virtual` still requires ADB), adaptive SRAP video presets/recovery/timing stats, opt-in foreground plain-text mirror clipboard (≤ 4096 UTF-8 bytes), and offline pinned app icons.
- **ADB pairing & transport reliability (Full).** Uses the Android TLS exporter label and BoringSSL pairing parameters, receives multicast-only pairing replies on Xiaomi phones, isolates wireless connection handoff and DNS-SD roles, retains active USB attachments across daemon handoff, tracks hotplug, and simplifies service-serial address matching.

### Scope and limitations

- Published performance numbers remain historical evidence from `v2.02 x64`; no `v2.20` benchmark suite has been published.
- Process plugins run with current-user OS privileges and native DSP DLLs run in-process without OS sandboxing; enable only trusted sources.
- Android 1.4 features require the matching Android 1.4 app build; physical hardware validation across hotspot, OEM ROM, accessibility, and latency matrices remains pending.

</details>

---

## 📦 资产下载与校验（待发布）

> `v2.20` 尚未发布到 GitHub Releases，下列文件名为预期产物，当前请前往 [GitHub 发行页](https://github.com/kunkunkunQoQ/SonicRoute/releases) 下载已发布的正式版（`v2.10`）。

| 版本 | 预期文件名 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | `SonicRoute-v2.20-x64.exe` / `SonicRoute-v2.20-arm64.exe` | 待发布 · 内置 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | `SonicRoute-v2.20-Lite-x64.exe` / `SonicRoute-v2.20-Lite-arm64.exe` | 待发布 · 内置 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 商店渠道独立发布，在架版本以商店页面为准 |
| 📋 **更新清单 / 校验散列** | `SonicRoute-update.json` / `SHA256SUMS.txt` | 待发布后补充 |

## 📜 许可证说明（GPL-3.0-only）

本项目现行源码与后续分发遵循 [GNU GPL v3.0 only](../LICENSE)（转换范围与历史许可保留说明见 [LICENSING.md](LICENSING.md)）。
