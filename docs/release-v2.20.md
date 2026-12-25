# 🎧 SonicRoute v2.20

> **主题** 原生插件系统（Full / Lite）、自动化插件触发与动作（9 种触发 / 42 项动作）、实验性 Endpoint Loopback 低延迟捕获、OSD 与快速面板/画布同步统一及多项系统审计修复 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.20) · [🧩 插件仓库](https://github.com/kunkunkunQoQ/SonicRoute-Plugins) · [📖 插件指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/11-%E6%8F%92%E4%BB%B6%E7%B3%BB%E7%BB%9F) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)

---

## ✨ 更新亮点

- 🧩 **原生插件系统正式上线（Full / Lite）**。在 `v2.11` 全部功能基础上正式启用单文件 Native AOT 兼容的原生插件宿主（`api:1`），支持纯声明式 JSON、独立进程/脚本、原生 DSP 与混合包四种运行时，开放可滚动原生侧边栏、托盘/右键菜单扩展、批量导入与升级、目录热重载、安全模式、多实例预设桥接、插件间协作及 `.srconfig` 插件设置/视图状态迁移；配套 [SonicRoute-Plugins](https://github.com/kunkunkunQoQ/SonicRoute-Plugins) 官方仓库。
- 🤖 **自动化扩展至 9 种触发 / 42 项动作（Full / Lite）**。在 `v2.11`（8 种触发 / 41 项有效动作）基础上新增插件事件触发器（`Plugin (8)`）与插件动作（`Plugin (43)`，编号 39、40 继续停用），规则编辑器可妥善处理不可用插件条件，并禁止插件通过 `control.write` 启用可执行脚本规则。
- ⚡ **实验性 Endpoint Loopback 低延迟转发（Full / Lite，默认关闭）**。在「实验设置」新增 `Endpoint Loopback（实验性）` 开关：目标应用独占输出设备时尝试通过端点环回降低转发延迟，独占守卫自动忽略不可播放同族端点，遇其他应用或系统提示音混入时自动回退至严格进程隔离模式；附 `v2.20-beta` Full / Lite ABBA 2×100 专项实测记录。
- 🎛️ **音量条 OSD 统一与默认麦克风静音常驻（Full / Lite）**。移除冗余的文字样式音量 OSD 选项并统一为可视化音量条 OSD（保留旧配置兼容）；全新配置默认开启「仅默认麦克风静音常驻 OSD」，并修复临时 OSD 结束后常驻提示恢复问题。
- 🔄 **快速面板 / 路由画布同步统一与交互修复（Full / Lite / Full 互联）**。统一快速面板与路由画布的音量/静音同步路径，加入可见端点监听与弹窗延迟关闭保护；Full 端复用 Android HEVC 能力检测结果并刷新流媒体预设控件，同时将设备页伴随端平台标签本地化为 `SonicRoute App`。
- 🛡️ **插件运行时优化与全系统审计修复（Full / Lite）**。引入 SIMD 环形缓冲/表面拷贝、离线线程 `PluginAnalysis`（双声道电平与对数频谱）、编译绘制列表、DSP 路径/关闭回调（`sr_set_paths_v1`/`sr_shutdown_v1`）、`optionsBind` 与对数滑块/文件过滤器等增强，并完成核心运行时、DSP 隔离、UI 渲染与宿主集成的多轮审计修复。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 原生插件系统

- **四种运行时**：`declarative`（纯 JSON 皮肤、页面、托盘/右键菜单、快捷键、低频事件与 `sequence`/`setState` 动作，零子进程与定时器）、`process`（`.exe` / `.ps1` [默认 PS 5.1 自动 `-ExecutionPolicy Bypass`，可选 `pwsh`] / `.py` / `.js` / `.mjs`，支持 split RX 管道防同步读写互锁）、`native_dsp`（与宿主同架构 DLL）以及 `hybrid`（进程界面 + 原生 DSP）。
- **导入、升级、搜索与热重载**：支持多选或混合拖放 `.srplugin` / 根目录含 `plugin.json` 的文件夹（单批最多 64 项，逐项校验兼容性与 `minHostVersion`/`editions`/`arch`）；同 ID 覆盖升级保留 `PluginData`、导航偏好与有效设置（权限扩大或更换 `runtime` 须重新授权）。插件页支持搜索/筛选，目录导入后可在详情页手动开启热重载（500 ms 防抖）。
- **侧边栏、原生控件与绘制引擎**：插件页接入可滚动原生侧边栏，支持分组、自定义图标、排序、显隐与实时徽标；提供 `row`/`column`/`grid`/`stack`/`scroll`/`collapsible`/`slider`/`range_slider`/`knob`/`reorder_list`/`curve`/`meter`（支持双声道）/ `spectrum`（支持对数分频），支持 `optionsBind` 免重绘热更新选项、对数滑块/旋钮精调、`file_picker` 过滤器、非阻塞 `ui.confirm`/`ui.prompt`/`shell.open`、编译绘制列表与画布悬停/光标、`ui.resize` 响应式布局及主题强调色同步。
- **音频 DSP、协作与控制**：支持 SIMD 环形缓冲/表面拷贝、离线线程 `PluginAnalysis`、多轨共享环（带丢帧与时间戳、按流切换 `dry`/`wet`）、独立流 DSP 实例、软溢出容忍、`sr_set_paths_v1`/`sr_shutdown_v1` 回调、`dsp.reset` 与多实例子集预设桥接（`dsp.presets`）、曲线与遥测锁分离、插件间协作（`plugins.connect` / `peer.list` / `peer.describe`，内置 DAG 环路与深度保护），以及结构化 `control.read`/`control.write`（禁止通过插件启用可执行脚本规则）。
- **安全边界、恢复与审计修复**：提供 `--safe-mode --main` 安全模式（已有实例运行时退出码 `6`），跳过启用索引恢复与代码加载但保留浏览/停用/移除。`.srconfig` 可独立勾选导出插件设置、DSP 参数/旁路、实例顺序、导航偏好与持久 `ViewState`（恢复超 524,288 字符报错拒绝，写入后默认停用需重新启用；不迁移包体、私有数据、热重载路径或授权）。同步修复子进程隔离保护、崩溃熔断串行化、`PluginSource` 退役释放、嵌套圆角图层分配、滑块边界与宿主插件音源路由等全系统审计问题。完整协议见 [PLUGIN_PROTOCOL.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.20/docs/PLUGIN_PROTOCOL.md) 与 [AI_PLUGIN_GUIDE.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.20/docs/AI_PLUGIN_GUIDE.md)。

### 2. Full 与 Lite · 自动化扩展与实验性 Endpoint Loopback

- **自动化**：在 `v2.11` 的 8 种触发 / 41 项有效动作基础上，新增 `Plugin (8)` 触发器与 `Plugin (43)` 动作（当前共 **9 种触发、42 项有效动作**，编号 39、40 继续停用）。规则编辑器会对不可用插件条件做出明确提示与保护。
- **实验性 Endpoint Loopback（默认关闭）**：在「设置 → 实验设置」中提供 `Endpoint Loopback（实验性）` 开关（配置项 `ExperimentalEndpointLoopback`，默认 `false`）。开启后，仅当目标应用独占输出设备时尝试通过端点环回降低转发延迟；独占守卫自动跳过不可播放的同族端点，若检测到其他应用或系统提示音切入同一输出设备则自动回退至默认 `StrictProcessIsolation` 模式。
- **专项对照记录**：在 [docs/performance/README.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.20/docs/performance/README.md) 中新增 `v2.20-beta` Full / Lite ABBA 双版型 2×100 脉冲 EL 专项对比（该专项仅评估实验开关开启且独占输出设备时的变化，不替代正式版默认基线）。

### 3. Full 与 Lite · OSD、快速面板与路由画布体验

- **OSD 统一与默认麦克风静音常驻**：移除冗余的文字样式音量 OSD 选项与废弃分支，统一使用可视化音量条 OSD（旧配置文件兼容不报错）；新配置默认开启 `MicMuteOsdDefaultInputPersistent`（仅默认麦克风静音时常驻提示），并修复临时 OSD 结束后常驻麦克风静音提示恢复异常。
- **快速面板与路由画布同步统一**：统一快速面板与路由画布的音量/静音同步路径，加入可见端点变更监听与弹窗延迟关闭保护，减少多窗口/弹窗交互下的状态错位。

### 4. Full · Android 互联优化与工程清理

- **Android 互联**：复用 Android HEVC 硬件编码能力检测结果并刷新流媒体预设控件，减少重复探测；设备页伴随端平台标签统一本地化为 `SonicRoute App`（`Phone.SrapTab`，覆盖 9 种语言）。
- **工程与发布体系**：隔离遗留音频测试夹具并清理未使用的旧产物路径；9 语 README 改为常青结构并引入统一版本同步与场景化发布脚本，延续 `v2.11` 全部本机路由、Windows Link 盘符共享、整机传声到手机、Android 1.4 联动与 ADB 配对修复。

### 5. 已知限制与验证范围

- **相对 `v2.11` 的定位**：`v2.11` 已先期发布外部音源触发（8 触发 / 41 动作）、主窗口位置记忆与 25 秒闲置图形释放、统一更新检查、Windows Link 盘符共享、整机传声到手机、Android 1.4 联动与 ADB 配对修复；`v2.20` 在此基础上正式启用原生插件系统、插件自动化（9 触发 / 42 动作）、实验性 Endpoint Loopback 与上述各项优化修复。
- **插件安全边界**：进程插件拥有当前用户系统权限，原生 DSP DLL 与宿主同进程运行；宿主不提供操作系统级沙箱，仅应启用完全信任来源的插件。遇异常可退出后运行 `SonicRoute.exe --safe-mode --main` 恢复。
- **性能基线**：README 与公开基线图表的默认模式实测数据仍来自已发布的 `v2.02 x64`，不改标为 `v2.20`；实验性 Endpoint Loopback 仅以 `v2.20-beta` 专项对照形式记录，默认配置保持严格进程隔离。
- **验证范围**：本版通过仓库 `Build and Release` 发布流水线（README 一致性、版型边界与可靠性检查、配置与本地化序列化检查、单 EXE 更新与回滚实测及未签名 Full/Lite 商店候选构建；ARM64 为交叉编译与 PE 校验），并在 Full / Lite 上分别完成 `PluginChecks` 套件与跨端/标签校验；物理真机与第三方插件环境仍以目标硬件实际表现为准。

---

<details>
<summary>English release notes</summary>

## What’s new

- **Native plugin system (Full / Lite).** Building on everything shipped in `v2.11`, `v2.20` enables the Native AOT–compatible plugin host (`api:1`) with four runtimes (`declarative`, `process`, `native_dsp`, `hybrid`), batch import/upgrade (up to 64 items), search/filter, opt-in directory hot reload (500 ms debounce), `--safe-mode --main`, customizable scrollable sidebar pages, tray/context menus, SIMD ring/surface copy, off-STA `PluginAnalysis` (stereo meter & log FFT), compiled draw lists, DSP `sr_set_paths_v1`/`sr_shutdown_v1` & multi-instance subset presets, `plugins.connect` collaboration with DAG depth protection, structured `control.read`/`control.write`, and opt-in `.srconfig` plugin settings/`ViewState` backup (524,288-char restore limit). Official plugins live in [SonicRoute-Plugins](https://github.com/kunkunkunQoQ/SonicRoute-Plugins).
- **Automation expansion to 9 triggers / 42 valid actions (Full / Lite).** Extends `v2.11` (8 triggers / 41 actions) with the `Plugin (8)` trigger and `Plugin (43)` action (IDs 39 and 40 remain retired), editor guards for unavailable plugin conditions, and restrictions preventing plugins from enabling executable-script rules via `control.write`.
- **Opt-in experimental Endpoint Loopback (Full / Lite, off by default).** Adds `Endpoint Loopback (Experimental)` under Experimental Settings (`ExperimentalEndpointLoopback`, default `false`). When the target app exclusively uses an output device, SonicRoute attempts endpoint loopback to reduce forwarding latency, skips unplayable sibling endpoints in exclusive guards, and automatically falls back to `StrictProcessIsolation` when other apps or system sounds enter the device. Includes separate `v2.20-beta` Full/Lite ABBA 2×100 validation data in `docs/performance/README.md`.
- **Unified volume-bar OSD & default-mic mute persistence (Full / Lite).** Removes the legacy text-only volume OSD toggle in favor of the unified volume-bar OSD (preserving config compatibility), defaults `MicMuteOsdDefaultInputPersistent` to `true` (default mic only) on fresh profiles, and fixes persistent mic-mute OSD restoration after transient OSDs.
- **Quick Panel / routing canvas sync & companion refinements (Full / Lite / Full device link).** Unifies Quick Panel and routing canvas volume/mute synchronization, adds a visible endpoint watcher and deferred popup close guards, reuses Android HEVC capability results while refreshing streaming preset controls, and localizes the companion platform tab label as `SonicRoute App` (`Phone.SrapTab`) across all 9 locales.
- **Plugin runtime optimizations & full-system audit fixes (Full / Lite).** Includes root-cause fixes across core plugin runtime/DSP isolation, UI rendering, host integration, and isolated legacy audio fixtures.

### Scope and limitations

- `v2.20` builds on Stable `v2.11` (external audio triggers, window placement & 25s idle graphics release, unified update discovery, Windows Link drive sharing, whole-PC audio to phone, Android 1.4 integration, and ADB pairing fixes) and turns on the native plugin system plus the improvements above.
- Process plugins run with current-user OS privileges and native DSP DLLs run in-process without OS sandboxing; enable only trusted sources. Recover with `SonicRoute.exe --safe-mode --main`.
- Default published performance baselines remain historical `v2.02 x64` measurements; experimental Endpoint Loopback numbers are published separately as `v2.20-beta` ABBA validation and do not replace the default baseline.
- Verified via the repository `Build and Release` pipeline (README consistency, edition/reliability/serialization checks, single-EXE update/rollback checks, unsigned Full/Lite Store candidates; ARM64 is cross-compiled and PE-verified) plus Full and Lite `PluginChecks`.

</details>

---

## 📦 资产下载与校验

各构建产物均来自仓库发布流水线；发布页同时附带每个便携文件与更新清单的 SHA-256 校验值。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SonicRoute-v2.20-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SonicRoute-v2.20-arm64.exe) | Windows 本机音频、原生插件系统、自动化（9 触发 / 42 动作）、Windows Link（含盘符共享与可选外网中继）、整机传声到手机、蓝牙 A2DP 接收、Android 互联与 AirPlay。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SonicRoute-v2.20-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SonicRoute-v2.20-Lite-arm64.exe) | Windows 本机音频、原生插件系统、音频分组、音量联动、多输出同步窗口与自动化。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新；在架版本见各自的商店页面 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SonicRoute-update.json) | Protocol 2 便携更新按版型、运行时和架构选包 |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.20/SHA256SUMS.txt) | 便携包与更新清单的 SHA-256 校验值 |
| 🧩 **官方插件仓库** | [SonicRoute-Plugins](https://github.com/kunkunkunQoQ/SonicRoute-Plugins) | 官方与社区插件登记、模板与打包指南（适用 `2.20+`） |
| 📱 **SonicRoute Android App** | [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Android 1.4 发布说明](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.4) | 可选（Android 10+）。热点发现、授权复用时长、整屏远程操控与前台剪贴板需 Android 1.4 配合；不装 App 也可通过 ADB 与电脑互联 |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。便携包当前为未签名程序，SHA-256 用于完整性校验，不等于独立发布者数字签名。手动升级同版型便携程序时，先从托盘退出旧版，再替换对应 EXE，设置、规则与插件数据保留在用户数据目录；跨设备备份或迁移可通过配置导出生成 `.srconfig` 文件。切换版型、运行时或处理器架构时，请手动选择新包。商店版通过 Microsoft Store 安装和更新。

To upgrade the same portable edition, exit it from the system tray and replace its executable. Settings, rules, and plugin data stay in the user data directory; use `.srconfig` export for cross-device backup or migration. Choose a package manually when switching editions, runtimes, or architectures. The Microsoft Store handles installation and updates for both Full and Lite.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.20/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.20/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.11 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.11...v2.20)
