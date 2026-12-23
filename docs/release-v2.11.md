# 🎧 SonicRoute v2.11

> **主题** 外部音源自动化（8 种触发 / 41 项动作）、主窗口位置记忆与 25 秒闲置图形释放、更新检查统一、Windows Link 盘符共享、整机传声到手机、Android 1.4 正式版联动与 ADB 配对修复 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.11) · [📱 Android 1.4](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.4) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)

---

## ✨ 更新亮点

- 🤖 **自动化外部音源触发（Full / Lite；不含插件系统）**。Full 新增「外部音频源接入 / 断开」触发器（枚举 6 / 7），正式版 `2.11` 共提供 **8 种触发方式与 41 项有效动作**（编号 39、40 继续停用）。本版不含原生插件系统相关功能。
- 🔄 **更新检查统一与界面精简（Full / Lite）**。手动检查同时查询 Stable 与 Beta，后台自动检查仅限 Stable（忽略 Beta 通知）。新增主窗口跨显示器/DPI 位置记忆、闲置 **25 秒**释放共享 Direct2D 图形资源与已解码图标；移除冗余的「启动时只显示托盘图标」开关和快速面板「全局播放静音」按钮。
- 💽 **Windows Link 盘符共享（Full）**。文件共享新增本地盘符/驱动器共享开关与目录树/传输链路加固（系统盘操作含提示保护），延续局域网直连优先与可选外网中继边界。
- 📱 **整机传声到手机与 Android 1.4 正式版联动（Full）**。快速面板与路由画布新增「电脑全部声音」（将主音量左侧喇叭拖到手机列表启用双端同时播放）；配合已正式发布的 **Android 1.4**（`versionCode = 6`）支持本机热点发现（UDP `41077`）、共享请求横幅与授权复用时长、系统整屏远程操控（`display.input` / `input_v1`）、自适应 SRAP 视频流、可选前台纯文本剪贴板与固定应用图标离线保留。
- 🔧 **ADB 配对与传输可靠性（Full）**。采用 Android TLS Exporter 标签与 BoringSSL 配对参数，修复小米手机仅组播 ADB 配对回复、隔离无线连接交接、分离 DNS-SD 角色、保护守护进程切换期间的活动 USB 会话并简化服务序列号地址匹配。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 自动化、更新与桌面体验

- **自动化**：在 `v2.10` 的 6 种触发 / 41 项有效动作基础上，Full 新增 `ExternalAudioConnected (6)` 与 `ExternalAudioDisconnected (7)` 触发器（正式版 `2.11` 共 **8 种触发、41 项有效动作**，编号 39/40 继续停用，不含插件系统与插件触发/动作）。
- **更新发现**：统一 Stable 与 Beta 的检查逻辑——手动检查可发现两通道更新，后台自动检查仅限 Stable 且不弹 Beta 通知。
- **窗口与绘制性能**：`MainWindowPlacement` 保存主窗口普通位置与最大化状态，并在恢复时按多显示器/DPI 工作区钳制。共享 Direct2D 上下文复用单一渲染模式以加快主窗口重开；闲置 **25 秒**且确认无活动窗口/保留目标后，统一回收上下文、已解码图标与发布说明布局（保留在途图标请求）。限制页面与导航切换期间的重绘范围，面板边框置于内容之上，节日特效改为构建期显式启用。
- **界面精简**：移除设置页「启动时只显示托盘图标」开关（未开启「启动时显示快速面板」且无 `--main`/`--panel` 参数时默认仅托盘启动）；移除快速面板「全局播放静音」按钮，继续保留全局麦克风静音（`Ctrl+Shift+N`）与应用静音（`Ctrl+Shift+M`）。

### 2. Full · Windows Link 盘符共享

- 文件共享页面增加本地逻辑驱动器（Fixed / Removable / RAM / CDRom）共享开关，配合目录树校验与传输链路调整，延续局域网直连优先、可选自建外网中继与不含屏幕/窗口共享的产品边界。

### 3. Full · 整机传声到手机、Android 1.4 联动与 ADB 加固

- **「电脑全部声音」到手机**：展开快速面板中的手机伴随窗，将主音量左侧的喇叭图标拖入手机列表区，即可开启「双端同时播放」（支持 USB ADB、无线 ADB 与手机 App）。「电脑全部声音」同时进入快速面板与路由画布，支持音量、静音、分组、多路转发、各路增益与自动化；手机 App 单次接收一路音轨，点击展开行可退出停止。
- **热点发现（Android 1.4）**：电脑连接手机热点后，可在配对卡片查找附近手机或手填 IP:端口并核对 8 位验证码；发现探测仅向当前 Wi-Fi 子网网关单播 UDP `41077`。
- **低打扰授权与整屏操控（Android 1.4）**：配合 Android 1.4 支持顶部共享请求横幅（直点允许/拒绝）与可配置授权复用时长（本次连接会话 / 停播后 15 分钟 / 停播后 1 分钟）。App 系统投屏新增可选整屏远程操控（`display.input`、`input_v1` 独立二进制输入流，支持 Shizuku/Root 原生输入与零后台事件无障碍双引擎；独立应用虚拟屏 `display.virtual` 仍需 ADB）。
- **自适应视频、耗时与前台剪贴板**：设备流媒体卡片按手机配置 SRAP 投屏（默认 6 Mbit/s 60 fps，协商码率/帧率上限、降帧保码率、断流恢复、旋转合并、分段延迟统计与默认关闭的前台纯文本剪贴板读写，单次 ≤ 4096 UTF-8 字节）。后台自动剪贴板同步与文件传输继续使用 ADB。固定应用图标按设备与包名离线缓存。
- **ADB 配对与传输稳定性**：修复 Android 无线调试配对 TLS Exporter 标签与 BoringSSL 参数互操作，支持小米手机仅组播配对回复；隔离无线连接交接与 DNS-SD 角色，保留配对码显示并允许直接输入连接端口；守护进程切换期间保留活动 USB 附着，跟踪热插拔并清理自有转发与 Wi-Fi 别名。

### 4. 已知限制与范围说明

- **版型范围**：`v2.11` Stable 构建默认关闭 `SONICROUTE_PLUGINS`，**不包含原生插件系统相关功能**。
- **性能基线**：性能基准文档中的实测数据仍来自已发布的 `v2.02 x64`，不改标为 `v2.11`。
- **跨端边界**：热点发现、共享横幅与复用时长、整屏远程操控与可选前台剪贴板需要 Android `1.4` 配合；实际热点兼容性、小米/各厂商 ROM 权限、无障碍受限设置、真机延迟与听感仍以实机表现为准。
- **验证范围**：本版由仓库 `Build and Release` 发布流水线从同一提交构建、校验并发布（README 一致性、版型边界与可靠性检查、配置与本地化序列化检查、更新与回滚验证及未签名商店候选构建；ARM64 为交叉编译与 PE 校验）。

---

<details>
<summary>English release notes</summary>

## What’s new

- **External audio automation (Full / Lite; no plugin system).** Full adds `ExternalAudioConnected (6)` and `ExternalAudioDisconnected (7)` triggers, bringing Stable `2.11` to **8 triggers and 41 valid actions** (IDs 39 and 40 remain retired). Native plugin features are excluded from `2.11`.
- **Unified update checks & UI refinements (Full / Lite).** Manual checks query both Stable and Beta while background checks remain Stable-only. Persists main-window placement across monitors and DPI; speeds up reopen and releases idle shared Direct2D graphics, decoded icons, and release-note layouts after **25 seconds**; limits transition redraws; draws panel borders above content; makes holiday effects opt-in at build time. Removes the redundant “Start minimized to tray” toggle (tray-only is now the default unless Quick Panel on startup or `--main`/`--panel` is requested) and removes the Quick Panel global playback mute button (global mic mute `Ctrl+Shift+N` and per-app mute `Ctrl+Shift+M` remain).
- **Windows Link drive sharing (Full).** Adds local logical drive sharing toggles with directory-tree validation and transport updates while keeping LAN-first direct connections and optional self-hosted relay boundaries unchanged (no screen/window sharing).
- **Whole-PC audio to phone & Android 1.4 integration (Full).** Drag the speaker icon next to master volume onto the phone list to play all PC audio on both devices (“PC audio” appears in Quick Panel and the routing canvas). Integrates with Android 1.4 (`versionCode = 6`): hotspot gateway discovery (UDP `41077`), low-friction sharing consent banners and reusable-grant duration (session / 15 min / 1 min), opt-in whole-screen remote control (`display.input` / `input_v1` with dual privileged/accessibility engines; `display.virtual` still requires ADB), adaptive SRAP video presets/recovery/timing stats, opt-in foreground plain-text mirror clipboard (≤ 4096 UTF-8 bytes), and offline pinned app icons.
- **ADB pairing & transport reliability (Full).** Uses the Android TLS exporter label and BoringSSL pairing parameters, receives multicast-only pairing replies on Xiaomi phones, isolates wireless connection handoff and DNS-SD roles, retains active USB attachments across daemon handoff, tracks hotplug, and simplifies service-serial address matching.

### Scope and limitations

- Stable `v2.11` builds with `SONICROUTE_PLUGINS` disabled and does **not** include native plugin features.
- Published performance numbers remain historical evidence from `v2.02 x64`; no `v2.11` benchmark suite has been published.
- Android 1.4 features require Android 1.4; hardware validation across hotspot, OEM ROM, accessibility, and latency matrices depends on target devices.

</details>

---

## 📦 资产下载与校验

各构建产物均来自仓库发布流水线；发布页同时附带每个便携文件与更新清单的 SHA-256 校验值。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SonicRoute-v2.11-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SonicRoute-v2.11-arm64.exe) | Windows 本机音频（含外部音源触发）、Windows Link（含盘符共享与可选外网中继）、整机传声到手机、蓝牙 A2DP 接收、Android 互联与 AirPlay（不含插件系统）。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SonicRoute-v2.11-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SonicRoute-v2.11-Lite-arm64.exe) | Windows 本机音频、音频分组、音量联动、多输出同步窗口与自动化（不含插件系统）。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新；在架版本见各自的商店页面 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SonicRoute-update.json) | Protocol 2 便携更新按版型、运行时和架构选包 |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.11/SHA256SUMS.txt) | 便携包与更新清单的 SHA-256 校验值 |
| 📱 **SonicRoute Android App** | [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Android 1.4 发布说明](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.4) | 可选（Android 10+）。热点发现、授权复用时长、整屏远程操控与前台剪贴板需 Android 1.4 配合；不装 App 也可通过 ADB 与电脑互联 |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。便携包当前为未签名程序，SHA-256 用于完整性校验，不等于独立发布者数字签名。手动升级同版型便携程序时，先从托盘退出旧版，再替换对应 EXE，设置与规则保留在用户数据目录；跨设备备份或迁移可通过配置导出生成 `.srconfig` 文件。切换版型、运行时或处理器架构时，请手动选择新包。商店版通过 Microsoft Store 安装和更新。

To upgrade the same portable edition, exit it from the system tray and replace its executable. Settings and rules stay in the user data directory; use `.srconfig` export for cross-device backup or migration. Choose a package manually when switching editions, runtimes, or architectures. The Microsoft Store handles installation and updates for both Full and Lite.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.11/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.11/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.10 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.10...v2.11)
