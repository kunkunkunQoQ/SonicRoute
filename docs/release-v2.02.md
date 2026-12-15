# 🎧 SonicRoute v2.02

> **主题** Windows Link 局域网互联、蓝牙 A2DP 接收、主题背景裁切与便携配置迁移 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.02) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)

---

## 📢 开发者公告（2026-12-12）

> **更新节奏调整、内测进展与长期维护说明** · 原文见 [GitHub Issues 公告栏（#14）](https://github.com/kunkunkunQoQ/SonicRoute/issues/14) · [反馈与问题列表](https://github.com/kunkunkunQoQ/SonicRoute/issues)

- **近期暂缓更新**：由于当前需要应对学业与成绩回退，开发者暂时降低开发频率并进入“节能模式”，**预计在 2027 年 1 月中旬恢复开发**。
- **长期开源维护**：**SonicRoute 不会停更，也会继续保持开源和免费**；后续不再追求高强度更新，将根据个人时间、精力和兴趣稳步推进。
- **未来功能与硬件条件**：苹果设备适配预计安排在 **2027 年 2 月**，届时也会一并补上 **AirDrop 相关功能**（目前主要难点仍是手头缺少苹果真机，难以进行实机开发与兼容性测试）；设备投放功能仍处于早期阶段，距离完善尚需时间。
- **内测版音频底层进展（[爱发电赞助获取内测版](https://afdian.com/a/koukou021)；注：以下优化属于内测/后续版本内容，未包含在发布的 `v2.02` 正式版与beta安装包中）**：
  - **延迟大降**：针对 Process Loopback 自带约 35～39ms 额外缓冲的问题，根据应用发声状态动态切换捕获方式，单应用发声时实测延迟直降约 40ms。
  - **虚拟声卡更稳**：针对 Sonar 等虚拟声卡做兼容性加固，自动匹配合适的音频周期，减少无声与断音问题。
  - **多设备同步更准**：当前测试环境实测同步误差压至 1～2ms，测试期间无掉音。
  - **性能更省**：使用 AVX2 / SSE2 优化重采样和格式转换，相关处理耗时降低约 45%～69%（以上数据来自开发者测试环境，具体表现因设备而异）。
- **音频延迟小建议**：Sonar 和部分虚拟声卡本身会引入额外延迟；如果没有 EQ 调节需求，建议直接使用 Windows 中对应的物理音频设备，仅在需要游戏/聊天 EQ 等场景时再使用 Sonar。
- **其他个人项目计划**：未来还计划开发一个**开源的 Minecraft Mod**，详见 [#14](https://github.com/kunkunkunQoQ/SonicRoute/issues/14)。
- **反馈与兼容协助**：
  - 功能建议或问题反馈欢迎提交至 [GitHub Issues](https://github.com/kunkunkunQoQ/SonicRoute/issues)，无法打开 Issues 时可发送邮件至 `2090531680@qq.com`（见 [#4](https://github.com/kunkunkunQoQ/SonicRoute/issues/4)），或加入反馈 QQ 群 `935677970`。
  - 如遇 Android 音频或投屏兼容性问题，可在连接设备右上角 `...` 菜单中按需导出「Android 兼容诊断报告」（仅本地手动导出、默认关闭，见 [#17](https://github.com/kunkunkunQoQ/SonicRoute/issues/17)）后附带反馈。

---

## ✨ 更新亮点

- 🖥️ **Windows Link 局域网电脑互联（Full）**。支持在同一局域网内发现并配对两台 Windows 电脑，互传应用或整机声音（仅在本机播放 / 双端同时播放 / 归还源电脑，支持直接路由至本机或已连接 Android 手机），并双向浏览与互传文件或文件夹（注：聚焦音频与文件互联，不包含屏幕或窗口共享）。
- 🔵 **蓝牙 A2DP 音频接收（Full）**。在 Windows 10 2004（内部版本 19041）及以上系统通过 WinRT `AudioPlaybackConnection` 接收已配对手机或蓝牙音源的音频，支持主输出/手机直连转发、静音控制、独立增益与捕获端点异常恢复。
- 🎨 **主题背景图片、裁切编辑器与按需界面动效（Full / Lite）**。支持为主窗口、快捷面板、副窗和设备页分别设置并实时裁切背景图片，新增按需触发重绘的 `UiFrameClock`、面板切换过渡动画，以及支持鼠标拖选和快捷键复制的发布说明视图。
- 🧳 **v2 便携配置归档与事务化重启恢复（Full / Lite）**。`.srconfig` 升级为受版本控制的压缩归档（向下兼容 v1 与原始 `.json`），可打包配置、自动化规则、持久播放路由、外部语言、图标缓存与主题背景图片，并在导入时对含脚本动作的规则作出明确提醒与隐私边界隔离；重启恢复支持自动回滚保护。
- 🛠️ **WMI 进程追踪、音频隔离与编码边界加固（Full / Lite；Android 查询为 Full）**。修复长进程名截断导致退出误判，补充 EXE 显示名称与并发锁控制，更新 `sonicroute-catalog.jar` 按真实设备上报编解码器码率/帧率范围，并对设置弹窗滑块增加严格边界限制。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 主题背景、配置迁移与核心稳定性

- **自定义背景图片与 4 框交互裁切**。`ThemePageView.Backgrounds` 与 `WicBackgroundImage` 支持导入并缩放解码常用位图格式（PNG / JPEG / BMP / GIF / TIFF / WebP 等），`BackgroundCropWindow` 与 `BackgroundCropCanvas` 提供主窗口、快捷面板、副窗及设备背景的比例裁切、拖拽平移、滚轮缩放与长按或按 `Space` 清空操作。
- **按需动画与可选择发布说明**。引入 `UiFrameClock`、`LayeredWindow.Animation` 与 `MainWindowShell.NavigationMotion`，仅在动画窗口或交互活跃时调度帧刷新，避免静态空闲时的后台唤醒；`ReleaseNotesView` 支持鼠标拖选、自动滚动、`Ctrl+A` 全选、`Ctrl+C` 复制文本及链接点击。
- **v2 `.srconfig` 配置导出与 `--restore-configuration` 重启恢复**。`ConfigurationTransfer` 将配置 JSON、自定义语言目录、应用图标及主题背景图封装为带单条与总解压上限校验的 `.srconfig` v2 归档；导入时保留本机开机自启、自动更新时间戳、Windows Link 配对信任证书以及接收端开关/PIN 等设备绑定状态，对包含脚本执行命令的规则发出明确提醒，并通过事务化临时目录实现异常回滚；同时兼容 v1 归档与旧版原始 `.json`。
- **进程退出追踪、显示名回退与发布管线增强**。`ProcessTraceNames` 在启动时建立既有进程时间表并通过启动时间戳匹配 `Win32_ProcessStopTrace`，避免超长映像名截断造成的误清除；`NativeAppNames` 补充间接资源与可执行文件友好名称；修复 `PhoneMirrorIsolation`、`DesktopMirrorPlayer`、`UpdateService` 并发更新检查与 `StoreActivation` COM 初始化；构建与更新脚本新增 `-Channel Stable|Beta` 参数化支持，内部研发基准平台升级为 `SonicRoute.BenchmarkLab` 2.0（仅源码工具，不随用户安装包发布）。

### 2. Full · Windows Link、蓝牙接收与快捷设备中心

- **Windows Link 局域网音频与文件互传**。基于 UDP 41075 局域网发现（可切换仅手动连接模式）、P-256 自签证书 TLS 1.3 与 8 位配对码双向认证，经由 TCP 41076–41091 传输应用音流与文件数据。源端按本机进程回环能力列出可共享应用或整机声音（`DeviceAudio`），接收端可控制仅在本机播放、双端同播或归还源电脑，并可将远端 PC 音频再次路由至已连接的 Android 设备；`WindowsLinkFiles` 与 `WindowsFileBatch` 支持双向目录浏览、文件/文件夹批量传收及自定义接收目录。Store 版已在 `AppxManifest.xml` 中声明对应本地端口通信能力。
- **蓝牙 A2DP 接收与端点恢复**。新增 `BluetoothEndpoints`、`BluetoothCapture` 与 `BluetoothReceiver`，依托 `StoreInterop/BluetoothPlayback.cs` 调用系统 `AudioPlaybackConnection`，支持快捷启用并隐去本地 A2DP 捕获端点，通过 `AirPlayAudioOutput` 分发至任意本地扬声器或 Android ADB 输出通道，并监控隐藏捕获端点意外退出后的重建恢复。
- **快捷弹窗统一设备面板**。`PhoneAudioWindowView.LinkPanel` 将蓝牙、Windows Link 与 AirPlay 整合到快捷弹出设备中心，支持快速查看状态、切换开关及跳转主界面配对页。
- **Android 编码能力校准与音频管道修复**。更新 `android-helper/EncoderCatalog.java` 与 `AndroidRuntime/sonicroute-catalog.jar`，上报各 `Opus`、`video/avc` 与 `video/hevc` 编码器的实际码率与帧率区间；`NumericSliderPopupWindow` 与 `AndroidStreamSettings` 强制约束边界（音频 `16k–512k`、视频 `100k–50M`、`1–120 fps`），同步修复 `AirPlayAudioOutput`、`AndroidAudioSession` 与 `AdbClient` 异常传播与释放锁。

### 3. 已知限制与验证范围

- **Windows Link 功能边界**。当前版本支持局域网双机音频共享与文件/文件夹互传，**不提供窗口投射、桌面远程控制或外网穿透转发**，两台电脑需处于同一可互通的局域网并放行 UDP 41075 / TCP 41076–41091。
- **系统版本要求**。桌面端需 Windows 10 2004（内部版本 19041）及以上系统；Windows 蓝牙 A2DP `AudioPlaybackConnection` 接收同样要求 Windows 10 2004+ 及支持 A2DP Sink 的本机蓝牙适配器/驱动。
- **物理设备与商店边界**。多台真机局域网配对音画协同、不同蓝牙芯片/手机厂商的 A2DP 断连恢复表现、物理 AirPlay 设备投送、ARM64 便携包真机运行及签名后 Microsoft Store 商店安装升级流程，需以对应物理硬件及商店环境实测结果为准。

---

<details>
<summary>English release notes</summary>

## Developer Notice (2026-12-12)

> **Update cadence adjustment, preview audio progress, and long-term maintenance** · Source post: [GitHub Issues Notice (#14)](https://github.com/kunkunkunQoQ/SonicRoute/issues/14) · [Issues & Feedback](https://github.com/kunkunkunQoQ/SonicRoute/issues)

- **Temporary slowdown:** Due to schoolwork and grades, SonicRoute development has temporarily slowed into "power-saving mode" and is expected to resume around **mid-January 2027**.
- **Continued open-source maintenance:** SonicRoute will **not** stop being updated and will **remain open-source and free**, with future updates paced by available time, energy, and personal interest rather than high-intensity sprints.
- **Planned features & hardware limits:** Apple device support and **AirDrop-related features** are tentatively planned for **February 2027** (the main bottleneck remains the lack of physical Apple hardware for development and testing), and device casting is still in an early stage.
- **Preview audio engine overhaul ([Afdian preview](https://afdian.com/a/koukou021); note: these changes apply to the preview / upcoming builds and are not included in the Dec 6 `v2.02` stable binaries):**
  - **Lower latency:** Because Windows Process Loopback adds roughly 35–39 ms of extra buffering, the preview build switches capture paths dynamically based on app playback state, cutting measured single-app playback latency by about 40 ms.
  - **Virtual soundcard hardening:** Hardened compatibility for virtual soundcards such as Sonar by automatically matching audio periods to reduce dropouts and silence.
  - **Tighter multi-device sync:** Measured multi-device sync skew reduced to 1–2 ms in the developer's test environment with no dropouts during testing.
  - **Lower CPU overhead:** AVX2 / SSE2 optimization for resampling and format conversion reduced processing time by roughly 45%–69% (test-environment figures; actual results vary by hardware).
- **Audio latency tip:** Sonar and similar virtual soundcards add extra latency on their own. If you do not need EQ adjustments, use the underlying physical Windows audio device directly and reserve virtual soundcards for EQ-specific games or voice scenarios.
- **Upcoming personal project:** Future plans also include developing an **open-source Minecraft Mod**; see [#14](https://github.com/kunkunkunQoQ/SonicRoute/issues/14).
- **Feedback channels:** Use [GitHub Issues](https://github.com/kunkunkunQoQ/SonicRoute/issues), email `2090531680@qq.com` if GitHub is unreachable ([#4](https://github.com/kunkunkunQoQ/SonicRoute/issues/4)), or join QQ group `935677970`. For Android compatibility troubleshooting, you can export an optional local diagnostic report from the device `...` menu (off by default, see [#17](https://github.com/kunkunkunQoQ/SonicRoute/issues/17)).

## What’s new

- **Windows Link LAN PC-to-PC audio & file sharing (Full).** Pair two Windows PCs on the same LAN over TLS 1.3, share per-app or system audio with playback control (`Play on this PC only` / `Play on both PCs` / `Return to source`, including routing to connected Android phones), and browse or transfer files and folders both ways. *Note: Windows Link focuses on audio and file transfer and does not include window or screen sharing.*
- **Bluetooth A2DP audio reception (Full).** Receive audio from paired phones or Bluetooth sources via WinRT `AudioPlaybackConnection` on Windows 10 2004 (build 19041)+, route to local speakers or connected Android devices, control per-output gain/mute, and monitor hidden A2DP capture endpoints for recovery.
- **Theme background images, cropper & on-demand UI motion (Full / Lite).** Import custom bitmap backgrounds across Main, Quick Panel, Extra, and Device frames with a 4-frame interactive crop/zoom editor, animated panel/hover transitions driven by an on-demand `UiFrameClock`, and selectable/copyable (`Ctrl+A` / `Ctrl+C`) Release Notes.
- **v2 `.srconfig` portable backup & transactional restore (Full / Lite).** Versioned `.srconfig` archives bundle settings, rules, persistent playback routes, custom languages, cached app icons, and theme backgrounds (plus portable Android preferences and local Windows Link display name in Full) while preserving machine-bound trust/PIN/autostart state, warning on script rules, and rolling back automatically on restart restore errors.
- **Stability, process tracking & Android encoder bounds.** Fixes truncated WMI `Win32_ProcessStopTrace` names, adds EXE display name fallbacks, hardens `PhoneMirrorIsolation` / updater concurrency / `StoreActivation` COM init, and updates `sonicroute-catalog.jar` to report codec `bitrate`/`fps` capability ranges with strict `AndroidStreamSettings` normalization (`16k–512k`, `100k–50M`, `1–120 fps`).

### Full and Lite · Theme backgrounds, portable migration, and stability

- **Custom theme backgrounds & interactive 4-frame cropper.** Added `WicBackgroundImage`, `BackgroundPainter`, `ThemeBackgroundResources`, `ThemePageView.Backgrounds`, `QuickPanelWindow.Backgrounds`, `BackgroundCropCanvas`, and `BackgroundCropWindow` supporting pan, scroll zoom, hold-to-clear, and `Space` reset without holding decoded bitmaps unnecessarily.
- **On-demand frame clock & selectable release notes.** `UiFrameClock` schedules redraws strictly while transitions or hover/press animations are active, keeping idle CPU usage low. `ReleaseNotesView` adds pointer selection, auto-scroll, `Ctrl+A`/`Ctrl+C` copy, and clickable links.
- **Versioned `.srconfig` transfer & `--restore-configuration`.** `ConfigurationTransfer` writes size-guarded `.srconfig` v2 archives (with import compatibility for v1 `.srconfig` and legacy `.json` configs), excludes per-machine certificates, pairing secrets, receiver switches/PINs, autostart, and update timestamps, warns before importing script rules, and restores transactionally on restart with rollback on failure.
- **Core fixes & parameterized channels.** `ProcessTraceNames` seeds running process timestamps so exit events never match unrelated processes via truncated stop names; `NativeAppNames` resolves friendly executable descriptions; fixes concurrency/disposal races across `PhoneMirrorIsolation`, `DesktopMirrorPlayer`, `UpdateService`, and `StoreActivation`; adds `-Channel Stable|Beta` support to build/manifest tooling alongside the source-only `SonicRoute.BenchmarkLab` 2.0 developer tool.

### Full · Windows Link, Bluetooth reception, and Quick Panel hub

- **Windows Link.** Uses UDP 41075 discovery (optional quiet/manual mode), P-256 TLS 1.3 trust with 8-digit pairing verification, and TCP 41076–41091 streams for application/whole-PC audio catalog sync, audio forwarding, remote directory browsing, and multi-file/folder transfer (declared in `AppxManifest.xml` for Store packaging).
- **Bluetooth reception & Quick Panel link hub.** `BluetoothEndpoints`, `BluetoothCapture`, `BluetoothReceiver`, and `StoreInterop/BluetoothPlayback.cs` manage A2DP playback connections and endpoint recovery, surfaced alongside Windows Link and AirPlay inside `PhoneAudioWindowView.LinkPanel`.
- **Android encoder capabilities & transport locks.** Updated `EncoderCatalog.java` (`sonicroute-catalog.jar`) to query Opus/AVC/HEVC bitrate and FPS bounds, wired bounded sliders via `NumericSliderPopupWindow`, and hardened failure propagation and locking across `AirPlayAudioOutput`, `AndroidAudioSession`, and `AdbClient`.

### Scope and limitations

- **OS & network requirements.** Windows 10 2004 (build 19041) or later is required for desktop editions and Bluetooth `AudioPlaybackConnection`. Windows Link requires LAN reachability across UDP 41075 and TCP 41076–41091 and does not provide screen/window sharing or WAN relay.
- **Hardware & Store scope.** Real multi-PC LAN sessions, physical Bluetooth A2DP sink interoperability across OEM drivers, physical AirPlay casting (as noted in [#14](https://github.com/kunkunkunQoQ/SonicRoute/issues/14)), ARM64 portable runtime behavior, and signed Microsoft Store update/install flows must be validated on their respective physical hardware and Store channels.

</details>

---

## 📦 资产下载与校验

各构建产物均来自仓库发布流水线；发布页同时附带每个便携文件与更新清单的 SHA-256 校验值。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-arm64.exe) | Windows 本机音频、Windows Link、蓝牙 A2DP 接收、Android 互联与 AirPlay。单文件 EXE，自带 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-v2.02-Lite-arm64.exe) | Windows 本机音频。单文件 EXE，自带 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新。在架版本见各自的商店页面 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SonicRoute-update.json) | Protocol 2 便携更新按版型、运行时和架构选包 |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.02/SHA256SUMS.txt) | 便携包与更新清单的 SHA-256 校验值 |
| 📱 **SonicRoute Android App** | [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) / [安装说明](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install) | 可选（Android 10+）。已提供正式 APK；不装 App 也可通过 ADB 与电脑互联，安装后除局域网配对外，也可在手机端独立为应用设置播放设备（切换第三方应用需 Shizuku 或 Root） |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。逐进程音频转发与蓝牙 A2DP 音频接收均在 Windows 10 2004 及以上版本运行。

手动升级同版型便携程序时（含从旧版 1.36 / 2.00 / 2.01 或 `v2.01-beta` 迁入正式版），先从托盘退出旧版，再替换对应 EXE，设置和规则沿用原用户数据目录；如需跨设备或备份恢复（包含主题背景图），可通过配置导出生成 `.srconfig` 文件。切换版型、运行时或处理器架构时，请手动选择新包。商店版通过 Microsoft Store 安装和更新。

To upgrade the same portable edition (including moving from 1.36, 2.00, 2.01, or `v2.01-beta` to Stable), exit it from the system tray and replace its executable. Your settings and rules stay in the user data directory, and `.srconfig` export lets you migrate settings and theme backgrounds cleanly. Choose a package manually when switching editions, runtimes, or architectures. The Microsoft Store handles installation and updates for both Full and Lite.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.02/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.02/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.01 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.01...v2.02)
