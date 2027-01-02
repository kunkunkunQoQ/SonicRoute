# 🎧 SonicRoute v2.22 Beta

> **主题** 附带独立新手引导 ZIP 包、磨砂表面与图标渲染优化、插件 API v1 扩展与在线目录、音频快照与安全关闭重构、内存与重复刷新优化 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.22-beta) · [🏷️ 正式版 v2.20](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.20) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)

---

## ✨ 更新亮点

本测试版在 `v2.21-beta`（Windows 11 亚克力背景、透明窗口点击修复、快速面板与音量 OSD 优化）基础上继续演进，适用于 **Full 和 Lite**。

- 🧭 **随版附带独立「新手引导」ZIP 包（Full / Lite）**。提供「主程序 + 新手教程」组合 ZIP，内含纯 C++20 静态 `/MT` 零依赖伴随程序 `SonicRouteTutorial.exe`（约 519 KB，免装 VC++ 运行库，不改动主程序核心与用户配置）。包含「**必学 4 步快速上手**（打开快速面板 → 整理隐藏与设备改名 → 单应用调音/静音/换设备 → 画布多设备同播）」与「**4 项按需小指引**（快捷键与盲操、自动切设备、背景与插件、多设备互联）」，支持内置试音、自动隐藏任务栏适配、零抢焦点贴边跟随与单设备/离线演示兜底；退出自动停止试音并还原试音路由，完整保留已整理的设备名称与可见性。
- 🪟 **统一磨砂表面与首次图标加载优化（Full / Lite）**。主窗口、快速面板与弹出菜单共用磨砂表面配色体系，支持轻微跟随主题强调色并改善低不透明度下的文字与控件对比度，同时保留自定义背景图片；应用图标就绪后异步刷新，普通桌面程序优先读取内嵌图标，减少 Shell 图像列表初始化开销。
- 🧩 **插件系统 API v1 扩展、在线目录与多语言 SDK（Full / Lite）**。协议保持 `api:1` 兼容，新增 `audio.tap` 扩展目标（默认播放设备、进程树 `app:<pid>`、音频分组 `group:<id>`、DSP 前原始流 `ui.raw` 与流健康事件 `ui.health`）、结构化数值比较条件（`condition.compare`）、强类型插件间通信（`peer.typed`）、声明式 `chart` / `equalizer` / `timeline` 控件、`.srpreset` DSP 链预设分享、插件版本锁以及按需请求的在线目录 SHA-256 校验安装；附带 C#、C/C++、Node.js、Python、PowerShell SDK 示例，音频历史与分析缓冲改为按需分配。
- 🔊 **音频快照共享、路由协调与安全关闭重构（Full / Lite）**。重构应用输出写入/恢复/重置协调器与捕获隔离边界，拒绝不完整的静音操作和残缺会话快照，并为空闲音量会话缓存增加到期清理与容量边界；配置写入改为序列化排队，退出时先停产、排空待处理写入后再依次释放音频、插件与互联服务。
- ⚡ **绘图资源按需回收与重复刷新优化（Full / Lite）**。重型 Direct2D 绘图工厂与文字/图标缓存分开回收，短间隔反复开窗时按间隔自适应复用绘图资源；共享音频拓扑与播放快照，收窄设置页、快速面板、画布、插件与互联页面的重复计算与刷新范围。

---

## 🛠️ 详细更新

### 1. 新手引导伴随程序（`SonicRouteTutorial.exe`，随 ZIP 附带）

- **快速上手方式**：下载对应版型的 `*-Tutorial.zip` 并解压到独立文件夹，直接双击 `SonicRouteTutorial.exe` 即可自动发现并一键启动同目录主程序（也可先打开 SonicRoute 再启动教程）。
- **零侵入与零残留**：教程通过 SonicRoute 公开命名管道、窗口激活消息、Windows UIA 与只读配置感知运行，不写入主程序数据目录；独立进度保存在 `%LocalAppData%\SonicRouteTutorial\progress.json`。退出时仅还原教程自身试音进程的路由，用户在教程中完成的隐藏闲置设备与设备改名会完整保留。
- **兼容性同步**：已针对 2.22 Beta 核对全部公开管道指令、导航页签锚点与首次安装默认折叠行为（`CollapseDeviceSections`），`SonicRouteTutorial.exe` 为纯静态 `/MT` x64 单文件 EXE（零第三方 DLL 依赖；ARM64 压缩包内同样附带该 x64 教程程序，在 Windows 11 ARM64 上通过系统仿真运行）。
- **自动更新不变**：同时继续提供 4 个独立单文件主程序 EXE 与 `SonicRoute-update.json`；已有 `v2.20` / `v2.21-beta` 便携版用户仍可在应用内手动点击「检查更新」升级至 `v2.22-beta`。

### 2. Full 与 Lite · 磨砂界面、渲染与资源回收

- **磨砂表面与可读性**：统一主窗口、快速面板与弹出层磨砂表面颜色和控件表现，低不透明度下提升可读性并轻微呼应所选主题强调色，完整覆盖 9 种界面语言。
- **图标与绘图资源**：首次加载应用图标按需就绪刷新，普通桌面 EXE 优先读取内嵌图标，避免触发 Shell 图像列表初始化；重型 Direct2D 绘图工厂与文字/图标缓存分离回收，在短间隔反复开关面板/主窗时复用绘图资源，延迟创建非必要绘图对象。

### 3. Full 与 Lite · 插件系统 API v1 扩展与按需分配

- **音频与分析**：扩展 `audio.tap`（`default`、`app:<pid>`、`group:<id>`、`ui.raw`、`ui.health`），会话队列加界、音源路由协同并按需恢复采集；插件音频历史与分析缓冲仅在实际存在需求时分配。
- **控件、预设与目录**：新增 `condition.compare`、`peer.typed`、`chart`/`equalizer`/`timeline` 声明式控件、`.srpreset` 单链预设导入导出与详情页版本锁；在线目录仅在用户打开或手动刷新时拉取清单，下载后校验 SHA-256、包身份与权限再走导入授权流程（哈希校验不替代对发布者的信任）。完整说明见 [PLUGIN_PROTOCOL.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.22-beta/docs/PLUGIN_PROTOCOL.md#beta-plugin-extensions) 与 [多语言 SDK](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.22-beta/examples/Plugins/Sdk/README.md)。

### 4. Full 与 Lite · 音频、配置与架构稳定性

- **路由与会话可靠性**：分离捕获时间线、切换与端点隔离边界；统一应用输出写入、恢复和重置；发现不完整播放会话快照时丢弃并按行回退，拒绝不完整静音操作；空闲音量会话到期释放并限制缓存上限，不清空活动条目。
- **快照共享与关闭顺序**：跨重叠视图与插件查询共享音频拓扑和播放快照，在应用发现阶段顺带收集播放数据与 Full 互联播放能力；拆分画布、快速面板与设备页工作流状态；普通配置异步序列化写入，退出时按「停收请求 → 排空写入 → 释放路由/插件/互联/音频/图形」有序关闭；修复配置恢复互斥锁探测与队列拒绝后的合并读取恢复。
- **商店打包改进**：Microsoft Store 打包改为使用随包 CsWinRT 运行时和私有投影，并增加 `StartupTask` 防护。

### 5. 验证范围与已知边界

- **本地离线检查与编译**：已完成版本与文档卫生校验（10 份 README 与脱敏/性能渲染检查），`Core`（`SerializationChecks` 56 项、`PersistenceChecks` 83 项、`LegacyCompatChecks` 11 项）、`AudioIdentityChecks`、Windows 侧 `Android` 检查（`srap-capture` 88 项、`managed-connections` 46 项、`cooperative-compat`），以及 Full（`BuildContracts`、`EditionChecks` 141 项、`ReliabilityChecks`、`PluginChecks` 569 项）与 Lite（`BuildContracts`、`EditionChecks` 128 项、`ReliabilityChecks`、`PluginChecks` 560 项）离线套件；独立新手教程 `SonicRouteTutorial.exe`（x64 静态 `/MT`，零第三方/VC++ 运行库依赖）已通过单元测试（`tutorial_unit_tests`）。本机未安装 `pwsh`，`AudioPathChecks` / `MonitoringChecks` 依赖 `pwsh` 未在本机单独重跑，交由 GitHub CI 校验。
- **构建与未测边界**：四个便携主程序（Full/Lite × x64/ARM64）均由 Native AOT 构建并校验版本、架构、导出表、更新清单与 SHA-256；四个 `*-Tutorial.zip` 均由上述原字节主程序与静态 `/MT` x64 `SonicRouteTutorial.exe` 打包并校验哈希。ARM64 为交叉编译，未在 ARM64 真机上运行；未在本版发布前重跑真机手机互联、双机 Windows Link、物理设备热插拔、系统休眠恢复及长时稳定性测试。本地开发期间针对内存与重复工作做的局部单轮对比观察到关窗后私有工作集下降，但部分启动与 CPU 样本仍存在抖动，因此不作全场景性能无回归声明。

---

<details>
<summary>English release notes</summary>

## What’s new

Building on `v2.21-beta` (Windows 11 acrylic backgrounds, transparent hit-testing fixes, Quick Panel and OSD improvements), `v2.22-beta` applies to both **Full and Lite**.

- **Bundled standalone Beginner Tutorial ZIP packages (Full / Lite).** Alongside the four standalone single-file EXEs (keeping in-app manual update checks fully compatible), this release adds `*-Tutorial.zip` bundles pairing the matching SonicRoute executable with `SonicRouteTutorial.exe` (~519 KB, static `/MT` C++20 companion with zero third-party or VC++ runtime dependencies). It guides new users through 4 core steps (Quick Panel, hiding & renaming devices, per-app volume/mute/routing, and multi-output canvas) plus 4 optional topic cards, using only public named-pipe commands, UIA, and read-only config inspection, with clean demo-audio teardown and offline/single-device fallback.
- **Unified frosted surfaces & faster first-load icons.** Shares frosted surface styling across the main window, Quick Panel, and popups with subtle accent tinting and improved low-opacity contrast across all 9 locales. Reads embedded icons directly for regular desktop executables without initializing Shell image lists.
- **Plugin API v1 extensions, online catalog & multi-language SDK.** Keeps `api:1` compatibility while adding `audio.tap` targets (`default`, `app:<pid>`, `group:<id>`, `ui.raw`, `ui.health`), `condition.compare`, `peer.typed`, declarative `chart`/`equalizer`/`timeline` controls, `.srpreset` DSP chain sharing, package version locking, opt-in SHA-256-verified catalog installs, and C#/C/Node.js/Python/PowerShell SDK examples. Audio history and analysis buffers are allocated only on active demand.
- **Audio snapshot sharing, route coordination & orderly shutdown.** Coordinates per-app output writes/restores/resets, separates capture isolation boundaries, discards incomplete playback snapshots, rejects incomplete mute operations, expires idle volume sessions with bounded caching, serializes config writes, and drains pending writes before releasing services on exit.
- **Drawing resource reuse & scoped UI refreshes.** Retires the heavy Direct2D factory independently of text/icon caches, reuses drawing resources across short reopen intervals, shares audio topology/playback snapshots across overlapping views, and scopes Settings/Panel/Plugin/Link refreshes.

### Scope and limitations

- Standalone x64 and ARM64 packages are built and verified for version, architecture, Native AOT export, update manifest, and SHA-256 integrity; ARM64 packages are cross-compiled with no on-device ARM64 testing. The ARM64 tutorial ZIP bundles include the static `/MT` x64 `SonicRouteTutorial.exe`, which runs via Windows 11 x64 emulation on ARM64.
- Physical Android/Windows Link devices, hot-plug cycles, sleep/resume, and long-soak runs were not re-verified for this beta cut; local memory/work-reduction runs showed lower post-close working set in single-machine checks, while startup and CPU samples remained noisy and inconclusive across general workloads.

</details>

---

## 📦 资产下载与校验

本次为 **GitHub 预发布版**（非 Latest）。首次上手建议下载 **主程序 + 新手教程 ZIP**；老用户可通过应用内手动点击「检查更新」自动升级，或下载对应单文件 EXE 替换。

### 🧭 推荐：主程序 + 新手教程 ZIP（解压即用）

解压到独立文件夹后，双击 `SonicRouteTutorial.exe`（可自动发现并一键启动同目录主程序），或先启动主程序再运行 `SonicRouteTutorial.exe`。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full + 新手教程** | [x64 ZIP](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-x64-Tutorial.zip) / [ARM64（实验）ZIP](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-arm64-Tutorial.zip) | 内含 Full 主程序与 `SonicRouteTutorial.exe`（静态 `/MT` x64 零依赖；ARM64 下仿真运行） |
| 🪶 **Lite + 新手教程** | [x64 ZIP](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-Lite-x64-Tutorial.zip) / [ARM64（实验）ZIP](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-Lite-arm64-Tutorial.zip) | 内含 Lite 主程序与 `SonicRouteTutorial.exe`（静态 `/MT` x64 零依赖；ARM64 下仿真运行） |

### ⚡ 单文件便携主程序（手动替换 / 应用内自动更新源）

使用 `v2.20` 或 `v2.21-beta` 便携版时，可在应用内手动点击「检查更新」查找本测试版。启动后的自动检查仍只查询正式版。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-arm64.exe) | Windows 本机音频、原生插件、Windows Link、Android 互联、蓝牙接收与 AirPlay |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-v2.22-beta-Lite-arm64.exe) | 仅 Windows 本机音频、原生插件与自动化 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SonicRoute-update.json) | Protocol 2 便携更新清单（对应 4 个单文件主程序 EXE） |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.22-beta/SHA256SUMS.txt) | 全部 4 个单文件主程序、4 个新手教程 ZIP 包与更新清单的 SHA-256 校验值 |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，亚克力背景需要 Windows 11。所有便携包与新手教程均为未签名程序，SHA-256 用于核对文件完整性，不能替代发布者数字签名。

手动升级同版型便携程序时，请先从托盘退出旧版，再替换对应的 EXE。设置、规则和插件数据保留在用户数据目录中。

To upgrade the same portable edition, exit SonicRoute from the system tray and replace its executable. Settings, rules, and plugin data stay in your user data directory. Use **Check for updates** manually to discover this Beta. Automatic checks follow stable releases.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.22-beta/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.22-beta/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.21-beta 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.21-beta...v2.22-beta) · [与正式版 v2.20 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.20...v2.22-beta)
