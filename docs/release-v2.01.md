# 🎧 SonicRoute v2.01

> **主题** 共享音频转发优化与 Android 双通道协同 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.01) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)

---

## ✨ 更新亮点

- 🔊 **共享音频转发管线与独立恢复（Full / Lite）**。桌面转发与外部音频播放共用 WASAPI `IAudioClient3` 共享周期协商与常规共享流回退，结合捕获时间戳、`IAudioClock` 和队列水位的漂移校正及浮点立体声重采样，单路故障可独立恢复。
- 🧩 **逐进程回环兼容扩展与运行时验证（Full / Lite）**。Windows 10 2004（内部版本 19041）起即可尝试 `VAD\Process_Loopback` 捕获（不再在启动前以 Build 20348 一刀切拦截），依据真实激活与 PCM 数据包动态判定可用性；虚拟回环客户端改用显式格式初始化，16 位 PCM 被拒时自动回退至 32 位浮点立体声并转换为 16 位 PCM，同时实时同步手机“收听电脑声音”可用状态。
- 🔗 **Android 统一通道状态、能力视图与协同共享（Full）**。同一手机同时关联 ADB 与 SonicRoute Android App 时，可切换连接模式（自动协同 / 仅使用 ADB / 仅使用手机 App）并按功能查看各通道可用状态；当部分系统限制 ADB 音频捕获时，可在保持 ADB 虚拟屏与远程控制的同时通过已绑定的手机 App 协同共享声音。
- 📱 **Android 显示、输入与音频捕获兼容增强（Full）**。扩展 Android 辅助程序（`sonicroute-catalog.jar`）的屏幕采集、有线/USB 播放输出及音频捕获回退路径；改进 H.264/HEVC 编码重启重置、原生触控坐标映射与视频窗口失焦按键释放，防止同机音频回环与重复播放或镜像窗口。
- 🛠️ **按设备兼容性诊断与图标保留（Full）**。支持按设备开启有界兼容性报告并导出本地日志；补齐局域网/VPN 不可达、远程控制拒绝与 ADB 捕获受限的九语言提示，并在通道切换转移时保留已缓存的手机应用图标。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 共享 WASAPI 捕获转发与恢复

- **WASAPI 共享周期协商与浮点重采样**。重构 `SharedAudioBuffers` 与桌面/外部音频渲染管线，优先通过 `IAudioClient3` 协商兼容的共享周期，不支持或被占用时自动回退到常规共享流；每路转发使用池化捕获缓冲（`CapturedPcm`）、有界队列与独立的 MMCSS 渲染线程，格式一致时直接写入，存在采样率或时钟差异时启用 `StereoResampler` 浮点立体声重采样与 `AudioTiming` 时钟漂移校正。
- **异常恢复与积压保护**。发生音频积压时丢弃过期数据，检测到断续后重置时序；单路输出设备出现异常时独立重试恢复，不影响原主输出及其他并行输出。
- **Windows 10 2004+ 逐进程回环兼容与浮点回退**。新增共享的 `ProcessLoopbackSupport`，将 `VAD\Process_Loopback` 尝试门槛由 Windows Build 20348 放宽至 Windows 10 2004（内部版本 19041），分别跟踪包含进程树与排除进程树两种模式的运行时验证状态，并将不可用平台错误（`E_NOTIMPL`、`E_NOINTERFACE`、`ERROR_NOT_SUPPORTED`、`ERROR_CALL_NOT_IMPLEMENTED` 或缺失导出/DLL）与可重试的目标/端点/超时错误区分；当 16 位 PCM 初始化被拒时，桌面转发（`ProcessCapture`）与 Android 传声/收听捕获（`PcProcessLoopbackCapture`）取消虚拟回环客户端的引擎自动转换标记，依次回退至事件驱动或轮询模式下的 48 kHz 32 位 IEEE 浮点立体声并通过 `FloatToPcm16` 转换，同时补充空客户端与非静音空指针包校验；Full 端的 `PcToPhoneAudioManager` 与 `SrapPcListening` 改用运行时能力检测与 `AvailabilityChanged` 通知动态更新状态。
- **测量与验证范围**。2026-12-02 本机 x64 测量（详见 [Native/Measurements/README.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.01/Native/Measurements/README.md#windows-%E6%8D%95%E8%8E%B7%E8%BD%AC%E5%8F%91)）显示，30 秒双路端点回采 P50 由 93.46 ms 降至 63.08 ms（HDA）、由 68.94 ms 降至 66.95 ms（MIXLINE），双路冒烟均匹配 13/13 个标记且队列零溢出。Steam 源实测按 480 帧（10 ms）交付捕获数据；2026-12-03 新增 `AudioProbe --process-loopback-compat`（Windows 10.0.26300.0 x64 Native AOT）通过 19041 起步判定、HRESULT 策略、浮点归一化与真实回环信号捕获验证。Windows 10 19041–20347 旧版实际是否可捕获、声学出声、蓝牙传输及实际休眠恢复仍以对应系统与物理硬件运行结果为准。

### 2. Full · Android 多通道协同、兼容回退与诊断

- **统一连接模式与设备能力面板**。`AndroidConnectionManager` 与设备页新增统一通道视图，可查看当前正在使用的通道及应用目录、音频输出、虚拟屏与远程输入、媒体控制、文件与投屏授权等能力；支持在自动协同、仅 ADB 或仅手机 App 间切换，并区分解除 ADB 绑定（含无线/USB 授权撤销指引）与解除手机 App 配对。
- **ADB 与手机 App 协同共享声音**。当手机系统策略限制 ADB 音频捕获时，可直接在设备页或提示中向已绑定的 SonicRoute Android App 发起协同共享声音请求，同时保持 ADB 虚拟屏与键鼠输入持续运行；增强校验以防止重复播放、重复打开镜像窗口及同机音频回环。
- **Android 辅助组件兼容回退与媒体音量**。`sonicroute-catalog.jar`（已同步内嵌资源清单大小与哈希校验）补充多级屏幕与音频捕获回退（`policy_capture` / `system_submix` / `system_submix_mono`）以及有线/USB 音频输出回退，并支持通过 ADB 读取与调节手机媒体音量。
- **视频解码重配与输入/图标可靠性**。为 ADB 视频流补充 12 秒头信息超时与 H.264/HEVC 编码器重启后的关键帧/参数重置；修正原生触控坐标映射，并在视频窗口失去焦点时自动释放已按下的键盘按键；在跨通道切换转移时保留并隔离各手机的已缓存应用图标与目录代次。
- **按设备兼容性报告与九语言提示**。每台手机可单独开启有界兼容性报告（最多保留 48 条预定义事件）并导出本地诊断日志；同步更新九种界面的网络/VPN 访问提示、输入与捕获权限提示及智能音量说明。

### 3. 已知限制与验证范围

- **ARM64 构建说明**：`SonicRoute-v2.01-arm64.exe` 与 `SonicRoute-v2.01-Lite-arm64.exe` 为交叉编译产物并通过 PE 结构、版本与 Native AOT 导出校验，尚未在原生 ARM64 硬件实机运行验证（仍标为实验版）。
- **物理设备与商店边界**：多手机真机混音听感、特定厂商 ROM 权限边界、物理 AirPlay 设备投送以及经正式签名后的 Microsoft Store 商店安装/升级流程需在对应真实设备与商店环境中另行确认。

<details>
<summary>English release notes</summary>

## What’s new

### Full and Lite · Shared WASAPI capture forwarding and recovery

- **Shared period negotiation and floating-point resampling.** Reworked `SharedAudioBuffers` and the shared WASAPI render pipeline to negotiate `IAudioClient3` shared periods when supported and fall back to standard shared streams when needed. Each forwarded output uses pooled capture chunks (`CapturedPcm`), bounded queues, and a dedicated MMCSS render thread, writing directly when formats match or using `StereoResampler` and `AudioTiming` drift correction (capture QPC, `IAudioClock`, and queue watermarks).
- **Backlog protection and per-output recovery.** Stale buffered audio is dropped on backlog, discontinuities reset stream timing, and failing outputs recover independently without disrupting the primary output or sibling targets. Full’s Android and AirPlay WASAPI renderers share the same negotiation and drift-correction path.
- **Windows 10 2004+ process loopback compatibility and float fallback.** Added `ProcessLoopbackSupport` so both desktop per-process forwarding (`ProcessCapture`) and Android PC-audio streaming/listening (`PcProcessLoopbackCapture`, `PcToPhoneAudioManager`, `SrapPcListening`) attempt `VAD\Process_Loopback` starting from Windows 10 2004 (build 19041) rather than gating at build 20348. Availability is confirmed by real activation and observed PCM packets, tracking include-tree and exclude-tree modes independently while separating permanent unsupported errors (`E_NOTIMPL`, `E_NOINTERFACE`, `ERROR_NOT_SUPPORTED`, `ERROR_CALL_NOT_IMPLEMENTED`, missing export/DLL) from retryable per-target or endpoint failures. Virtual process-loopback clients initialize with explicit formats (disabling engine-side `AUTOCONVERTPCM`), fall back across event-driven and polling modes to 48 kHz 32-bit IEEE float stereo converted via `FloatToPcm16` when 16-bit PCM is rejected, reject null activation clients or empty non-silent packet pointers, and dynamically update phone listen-to-PC availability via `AvailabilityChanged`.
- **Measured scope.** In local x64 loopback measurements on 2026-12-02 ([Native/Measurements/README.md](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.01/Native/Measurements/README.md#windows-%E6%8D%95%E8%8E%B7%E8%BD%AC%E5%8F%91)), 30-second dual-output P50 moved from 93.46 ms to 63.08 ms (HDA) and 68.94 ms to 66.95 ms (MIXLINE), with 13/13 markers matched and zero queue overflow in smoke runs. On 2026-12-03, `AudioProbe --process-loopback-compat` (Native AOT x64 on Windows 10.0.26300.0) passed 19041 eligibility, HRESULT classification, float normalization, real loopback signal capture, and cancelled-activation checks. Actual capture availability on Windows 10 builds 19041–20347, loopback cadence, hardware acoustics, Bluetooth tail latency, and real sleep recovery depend on the runtime OS and physical devices.

### Full · Unified Android channels, fallbacks, and diagnostics

- **Unified channel management and Device capabilities.** Devices linked to both ADB and the optional SonicRoute Android app now present unified channel states (`Automatic channel selection`, `ADB only`, `Phone app only`), a live `Device capabilities` view showing active channels and feature availability, separate ADB unlink guidance and app unpairing, and ADB media volume control.
- **Cooperative audio sharing across ADB and App.** When Android restricts ADB playback capture, Full can request audio sharing through the bound SonicRoute phone app while keeping the ADB virtual display and remote input running, while guarding against duplicate playback, duplicate mirror windows, and same-phone audio loopback.
- **Android helper fallbacks, video/input fixes, and icon retention.** `sonicroute-catalog.jar` (embedded size and hash read directly from its manifest) adds display capture fallbacks, audio capture fallbacks (`policy_capture`, `system_submix`, `system_submix_mono`), and wired/USB output sink fallback. Desktop video handling adds a 12-second stream header timeout, H.264/HEVC encoder reconfiguration reset, native touch coordinate mapping, releasing held keys when the video window loses focus, and preserving phone app icons across channel failover.
- **Opt-in compatibility report and 9-locale prompts.** Each phone profile supports a bounded opt-in compatibility log (up to 48 events) with local export, alongside updated nine-language prompts for VPN/LAN reachability, input denial, ADB audio restrictions, and per-phone Smart Volume.

### Scope and limitations

- **ARM64 builds remain experimental.** `SonicRoute-v2.01-arm64.exe` and `SonicRoute-v2.01-Lite-arm64.exe` are cross-compiled and verified for PE/Native AOT metadata, without native ARM64 hardware execution testing.
- **Physical device and Store scope.** Real multi-phone acoustic playback, vendor-specific ROM capture policies, physical AirPlay streaming, and signed Microsoft Store installation/upgrade flows require verification on the respective physical hardware and Store environment.

</details>

---

## 📦 资产下载与校验

按下表选择 Windows 版型和处理器架构即可下载，也可在本页的 **Assets（附件）** 中找到相同文件。连接 Android 手机不强制安装手机端 App（Full 可直接通过 ADB 互联）；如需局域网免调试配对或在手机上独立设置应用播放设备，可另外获取 SonicRoute Android App。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SonicRoute-v2.01-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SonicRoute-v2.01-arm64.exe) | Windows 本机音频、Android 互联与 AirPlay。单文件 EXE，自带 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SonicRoute-v2.01-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SonicRoute-v2.01-Lite-arm64.exe) | Windows 本机音频。单文件 EXE，自带 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新。在架版本见各自的商店页面 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SonicRoute-update.json) | Protocol 2 便携更新按版型、运行时和架构选包 |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.01/SHA256SUMS.txt) | 便携包与更新清单的 SHA-256 校验值 |
| 📱 **SonicRoute Android App** | [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) / [安装说明](https://github.com/kunkunkunQoQ/SonicRoute-App/blob/main/README.md#install) | 可选（Android 10+）。已提供正式 APK；不装 App 也可通过 ADB 与电脑互联，安装后除局域网配对外，也可在手机端独立为应用设置播放设备（切换第三方应用需 Shizuku 或 Root） |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。逐进程音频转发从 Windows 10 2004 起尝试，实际可用性取决于运行时能否启动捕获并返回 PCM 音频。

手动升级同版型便携程序时，先从托盘退出旧版，再替换对应 EXE，设置和规则沿用原用户数据目录。切换版型、运行时或处理器架构时，请手动选择新包。商店版通过 Microsoft Store 安装和更新。

To upgrade the same portable edition, exit it from the system tray and replace its executable. Your settings and rules stay in the user data directory. Choose a package manually when switching editions, runtimes or architectures. The Microsoft Store handles installation and updates for both Full and Lite.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.01/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.01/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.00 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.00...v2.01)
