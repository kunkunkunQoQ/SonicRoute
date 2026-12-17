# 🎧 SonicRoute v2.10

> **主题** 音频分组与音量联动、多输出同步窗口、自动化执行记录、Windows Link 外网中继与 Android 1.3 互联适配 · [📥 发布页](https://github.com/kunkunkunQoQ/SonicRoute/releases/tag/v2.10) · [📖 使用指南](https://github.com/kunkunkunQoQ/SonicRoute/wiki/01-%E4%BD%BF%E7%94%A8%E6%8C%87%E5%8D%97)
>
> **🎨 2.10 更新介绍漫画**：[《小跃的奇妙日常 · Sync：圣诞合唱派对》](https://github.com/kunkunkunQoQ/XiaoYue-Comics/tree/main/series/xiaoyue-daily/extras/sync-christmas-chorus#readme)

---

## ✨ 更新亮点

- 🎚️ **音频分组与音量联动（Full / Lite）**。在应用路由画布中把多个应用归为同一分组，统一设置主输出、输入、音量与静音；在输出音量弹窗按住 `Ctrl` 单击，可联动或取消联动同一应用/分组的多路输出音量与静音。
- ⏱️ **多输出同步窗口可调（Full / Lite）**。多设备转发新增自适应分簇同步阈值，可在 `0–80 ms` 间调节（默认 `45 ms`），设为 `0` 关闭对齐；处于窗口内的本地输出自动对齐，高延迟设备（如蓝牙）不会拖慢本地设备。
- 🗂️ **自动化分组动作与执行记录（Full / Lite）**。规则可以音频分组为目标，并新增“轮换分组播放设备 / 轮换分组麦克风”动作；新增默认关闭的“最近执行记录”，可查看每次规则的触发来源、步骤结果与耗时。
- 🌐 **Windows Link 可选外网中继（Full）**。保留局域网直连优先，新增可选的自建外网中继、连接串与证书指纹固定、连接测试以及向已连接电脑同步中继配置；首次配对与直连仍在同一局域网完成。
- 📱 **Android 1.3 联动（Full）**。适配 Android 1.3 的动态多应用声音采集（1–32 个应用运行中增删切换）、投屏/声音共享复用同一次系统投影授权与“解除 App 绑定”；同时加固无线 ADB 自动重连、设备页自动恢复与直接搜索。
- ⚙️ **音频转发与稳定性改进（Full / Lite）**。降低转发延迟并保持回环捕获兼容，整合 32 位浮点回环静音检测、桌面镜像空闲停止与无锁接收恢复；强化路由启动/恢复连续性，并修复多轮 Windows/ADB 审计问题。

---

## 🛠️ 详细更新

### 1. Full 与 Lite · 音频分组、音量联动与多输出同步

- **应用分组**。应用路由画布支持新建音频分组，将多个应用加入或移出分组，并统一设置分组的主输出、输入、音量与静音；支持重命名、分组颜色、自定义图标（右键导入或拖入 PNG / JPG / ICO / EXE）、调整顺序、显示/隐藏成员以及聚合电平显示。删除分组会恢复成员原有配置，引用该分组的自动化规则需要重新选择目标。
- **音量联动**。在输出音量弹窗中按住 `Ctrl` 单击可联动或取消联动同一应用/分组的多路输出；拖动音量或切换静音会同步传播到已联动输出，各输出仍受自身范围约束。联动关系随配置保存。
- **多输出同步窗口**。设置中新增“多输出同步窗口”：支持 `0 / 25 / 45 / 80 ms` 预设与 `0–80 ms` 步进/精确输入，默认 `45 ms`，修改即时生效。设为 `0` 关闭同步对齐；窗口内的本地输出自动对齐播放，高延迟设备（如蓝牙）不会拖慢本地输出。

### 2. 自动化、执行记录与界面

- **分组自动化**。规则选择目标时可将音频分组用于应用的音量、静音、播放输出与输入类动作，并新增分组专用的“轮换分组播放设备”（枚举 41）与“轮换分组麦克风”（枚举 42）动作。
- **最近执行记录**。新增非模态执行记录窗口，可查看触发来源（手动、托盘常用规则、命令行、快捷键、应用启动/切换/退出等）、每一步的结果、目标数量与耗时，支持搜索、状态筛选、刷新与清空。记录功能默认关闭；开启后存储上限可调为 `1–64 MB`（默认 `4 MB`），超限时删除最早记录；关闭后不再读写记录，已有记录文件保留。
- **设置与界面**。新增自定义快捷键入口、多输出同步窗口设置、节日彩蛋开关（可关闭“启用中外节日彩蛋”和“节日期间自动套用节日配色”，支持按真实日期或切换预览）、主题/OSD/应用行布局等界面选项；D2D 图层与径向光晕位图缓存降低重绘开销。另提供 `Native/Build-Product-NoHolidays.ps1` 生成不含节日效果的构建。

### 3. Full · Windows Link、外网中继与设备互联

- **可选中继配置**。Windows Link 的“名称与中继”设置支持填入中继地址与口令/密钥，或直接粘贴 `sr-relay://host:port?fp=<证书指纹>#<密钥>` 连接串并测试连接；可固定自签证书指纹，并把中继配置同步到已连接的电脑（对方确认后保存）。更改或移除中继仅断开走中继的会话，不影响局域网直连；连接时仍优先局域网直连。
- **配套中继服务**。仓库 `tools/windows-link-relay/relay.py` 提供可选中继（Python 3.11+，无 pip 依赖，默认监听 TCP `41443`），支持自动生成自签证书或自定义 CA 证书。中继只在两台电脑间转发已由 Windows Link 自身端到端 TLS 保护的数据，不终止内层 TLS、不发现/配对电脑，也不提供直连打洞、SOCKS 代理或屏幕共享；需自行部署并保证两端均可访问。
- **配对与设备操作**。简化 Windows 互联配对说明与流程：首次配对需两台电脑处于同一局域网并开启 Windows 互联；保留八位验证码确认、双向文件/文件夹互传、应用/整机声音共享与向已连接 Android 设备的转发路径。设备页新增“解除 App 绑定”，解除后手机 App 仍保留为独立配对设备。

### 4. Full · Android / ADB 互联与手机流

- **Android 1.3 动态多应用采集与授权复用**。电脑端可配合 Android 1.3 在运行中选择“全部手机声音”“仅采集此应用”或把应用加入/移出当前采集（支持 1–32 个应用），手机端原地切换采集不中断；投屏、整机声音与指定应用声音可在同一电脑连接内复用同一次投影授权。动态多应用目标与授权复用需要 Android 1.3 配合。
- **手机传输规格**。手机投屏/音频流新增“低延迟游戏 / 高清影音 / 流畅省流 / 自定义”预设，可选择 Raw PCM 或 Opus 音频模式及对应的 PC 端解码器。
- **无线 ADB 重连与自动恢复**。同一手机/用户/身份的并发重连在 20 秒预算内合并，采用有界 mDNS/SRV 重试并区分失败原因；设备页可见时，已选中的离线手机会触发事件驱动的自动恢复；修复直连/USB 页面手动搜索问题，并补充多语言无线重连错误提示。
- **协议与安全加固**。修复 Windows 与 ADB 专项审计发现的问题，强化共享配置启动、导出冲突检测（多实例同时写入时提示重启重试）与公开进程别名规范化，并重置/校准 Android helper 清单与编解码能力查询。

### 5. 音频引擎与发布工程

- **转发延迟与音频连续性**。优化转发路径降低延迟并兼容回环捕获，整合 32 位浮点回环静音检测、桌面镜像空闲停止与低延迟共享重采样；加固路由启动、设备变化、恢复与连续性处理，修复长进程名、默认会话静音与并发释放等边界问题。
- **发布与仓库维护**。统一工作区输出治理与缓存隔离；退役废弃的 WPF 解决方案及旧打包入口，保留 WPF 兼容工程、Legacy 源码与历史测量工具。便携版继续使用 Protocol 2 更新清单，按版型、运行时与架构选包。

### 6. 已知限制与验证范围

- **系统与许可证**。桌面版需要 Windows 10 2004（内部版本 19041）或更高版本（含 Windows 11）；Full / Lite 便携包内置 .NET 10 Native AOT 运行时，运行环境无需另装 .NET。便携包当前为未签名程序，SHA-256 用于完整性校验，不等于独立发布者数字签名。
- **Windows Link 边界**。局域网直连需要两台电脑处于可互通的局域网并放行 UDP `41075` / TCP `41076–41091`；外网中继需自行部署 `relay.py` 并保证两端可访问，且仅做中继转发（非点对点直连打洞），不提供窗口/屏幕共享或远程桌面控制。中继服务能看到连接 IP、公钥指纹、流量大小与时长，但看不到内层明文音频、文件或配对密钥。
- **跨端与硬件边界**。动态多应用采集、投屏/声音共享授权复用需 Android 端 1.3 配合；手机端能力受 Android 版本、ROM 与来源应用捕获策略限制。多台真机局域网/外网中继、不同蓝牙芯片与手机厂商的 A2DP 接收/恢复、物理 AirPlay 设备投送、ARM64 便携包真机运行及 Microsoft Store 签名安装/升级流程，仍需在对应物理硬件与商店环境实测。
- **验证范围**。本版已通过仓库 `Build and Release` 只读验证（README 一致性、配置与本地化序列化检查、发布管线与更新回滚测试、实际 x64 单文件更新/回滚及未签名商店候选构建；ARM64 为交叉编译与 PE 校验）。正式发布候选由同一流水线从同一提交构建并校验哈希；受当前环境限制，部分分组/联动设备组合与真机场景仍以实际设备表现为准。

---

<details>
<summary>English release notes</summary>

> **Update intro comic:** [Sync：圣诞合唱派对 (XiaoYue-Comics)](https://github.com/kunkunkunQoQ/XiaoYue-Comics/tree/main/series/xiaoyue-daily/extras/sync-christmas-chorus#readme)

## What’s new

- **Audio groups and volume links (Full / Lite).** Group multiple apps on the routing canvas to share a primary output, input, volume, and mute state; Ctrl-click outputs in the Output Volumes popup to link or unlink volume and mute for an app or group.
- **Configurable multi-output sync window (Full / Lite).** Multi-device forwarding gains an adaptive cluster sync threshold adjustable from `0–80 ms` (default `45 ms`; `0` disables alignment), aligning nearby local outputs without letting high-latency devices such as Bluetooth slow them down.
- **Group automation actions and execution history (Full / Lite).** Rules can target audio groups and use two new actions (“Cycle group playback device” / “Cycle group microphone”); a default-off Execution History viewer records rule trigger sources, per-step results, and elapsed time.
- **Optional outbound relay for Windows Link (Full).** LAN direct connections remain preferred; an optional self-hosted relay adds connection strings, certificate-fingerprint pinning, connectivity testing, and relay-config sync to connected PCs. Initial pairing still happens on the same LAN.
- **Android 1.3 integration (Full).** Adds dynamic multi-app capture targets (1–32 apps live add/remove), unified reusable projection grants for screen and audio sharing, and “Unlink App,” plus hardened wireless ADB reconnect, auto-recovery, and direct search.
- **Audio forwarding and stability (Full / Lite).** Lower forwarding latency with loopback compatibility preserved, plus 32-bit float loopback silence detection, desktop mirror idle-stop, lock-free sink recovery, continuity hardening, and fixes from Windows/ADB audits.

## Detailed changes

- **Audio groups & links.** Create/reorder groups, assign primary output/input and group volume/mute, import icons, hide members, and view aggregate peaks; deleting a group restores members’ prior settings and requires rules to pick a new target. Volume links propagate drag/mute changes across linked outputs within each output’s limits.
- **Automation & UI.** History is off by default, configurable to `1–64 MB` (default `4 MB`), drops oldest entries beyond the limit, and preserves files when disabled. Adds custom hotkey entry, sync-window controls, opt-out holiday visuals/auto accents, UI layout options, and D2D layer/bitmap caching (`Build-Product-NoHolidays.ps1` builds without holiday effects).
- **Windows Link relay.** Configure address/secret or paste `sr-relay://host:port?fp=<fingerprint>#<secret>`, test reachability, and sync the relay config with peer confirmation. `tools/windows-link-relay/relay.py` (Python 3.11+, no pip dependencies, default TCP `41443`) forwards inner Windows Link TLS without terminating it; it does not discover/pair PCs, punch holes, proxy SOCKS, or share screens. Changing/removing a relay only affects relayed sessions.
- **Android / ADB.** With Android 1.3, select all phone audio, one app, or add/remove capture targets (1–32 apps) live; reuse projection grants within one PC connection; unlink the App while keeping the phone as an independent paired device; choose stream presets (Low-latency Gaming, HD Cinema, Saver, Custom) with Raw PCM/Opus and PC decoder choices. Wireless ADB reconnect requests merge within a 20s budget with bounded mDNS/SRV retries and event-driven recovery on the Device page; direct/USB manual search is fixed.
- **Engine & repository.** Lower-latency forwarding with loopback compatibility, 32-bit float loopback silence detection, idle-stop desktop mirrors, lock-free sink recovery, and hardened startup/recovery continuity; shared-config conflict detection, process alias canonicalization, audit fixes, and retirement of obsolete WPF/packet tooling entry points.

### Scope and limitations

- **Requirements.** Windows 10 2004 (build 19041) or later, including Windows 11; Full/Lite portable builds bundle the .NET 10 Native AOT runtime. Portable packages are currently unsigned: SHA-256 verifies integrity, not an independent publisher signature.
- **Windows Link.** LAN direct connections require reachable LAN ports (UDP `41075`, TCP `41076–41091`); the optional relay must be self-hosted with `relay.py` and reachable by both PCs, and only forwards traffic (no P2P hole punching, window/screen sharing, or remote desktop control). The relay can observe IPs, public-key fingerprints, traffic timing/size, and session duration, but not inner plaintext audio, files, or pairing secrets.
- **Cross-platform & hardware.** Dynamic multi-app capture and reusable projection grants require Android 1.3; Android capture depends on OS version, ROM, and source-app policy. Multi-PC LAN/relay sessions, Bluetooth A2DP reception/recovery across OEM adapters and phones, physical AirPlay devices, ARM64 portable runtime, and signed Microsoft Store install/upgrade flows still require validation on target hardware and Store environments.
- **Verification.** The commit passed the repository’s read-only `Build and Release` validation (README consistency, configuration/localization serialization checks, release-pipeline and update/rollback tests, actual x64 single-EXE update/rollback checks, and unsigned Store candidate build; ARM64 is cross-compiled and PE-verified). Published assets are built from the same commit and hash-verified by the pipeline.

</details>

---

## 📦 资产下载与校验

各构建产物均来自仓库发布流水线；发布页同时附带每个便携文件与更新清单的 SHA-256 校验值。

| 版本 | 下载 | 说明 |
| --- | --- | --- |
| ⭐ **Full**（全功能版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SonicRoute-v2.10-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SonicRoute-v2.10-arm64.exe) | Windows 本机音频（分组/音量联动/同步窗口）、Windows Link（含可选外网中继）、蓝牙 A2DP 接收、Android 互联与 AirPlay。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🪶 **Lite**（纯 PC 轻量版） | [x64](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SonicRoute-v2.10-Lite-x64.exe) / [ARM64（实验）](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SonicRoute-v2.10-Lite-arm64.exe) | Windows 本机音频、音频分组、音量联动、多输出同步窗口与自动化。单文件 EXE，内置 .NET 10 Native AOT 运行时 |
| 🔄 **Microsoft Store** | [Full](https://apps.microsoft.com/detail/9NQZGRTPM1NT) / [Lite](https://apps.microsoft.com/detail/9N37LQ8SMLF6) | 两个版型分别通过 Microsoft Store 安装和更新；在架版本见各自的商店页面 |
| 📋 **更新清单** | [`SonicRoute-update.json`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SonicRoute-update.json) | Protocol 2 便携更新按版型、运行时和架构选包 |
| 🔒 **校验散列** | [`SHA256SUMS.txt`](https://github.com/kunkunkunQoQ/SonicRoute/releases/download/v2.10/SHA256SUMS.txt) | 便携包与更新清单的 SHA-256 校验值 |
| 📱 **SonicRoute Android App** | [Android App 下载页](https://github.com/kunkunkunQoQ/SonicRoute-App/releases) · [Android 1.3 发布说明](https://github.com/kunkunkunQoQ/SonicRoute-App/releases/tag/v1.3) | 可选（Android 10+）。动态多应用采集与投屏/传声授权复用需 Android 1.3 配合；不装 App 也可通过 ADB 与电脑互联 |

桌面版需要 Windows 10 2004（内部版本 19041）或更高版本，含 Windows 11。初次配对 Windows 电脑需在同一局域网；使用外网中继时，由使用者在自己的服务器部署 `tools/windows-link-relay/relay.py` 并在两端填写相同的中继地址与密钥。手机端逐应用路由、多设备同时播放与部分共享能力取决于 Android 版本、ROM 及 Shizuku/Root 状态。

手动升级同版型便携程序时，先从托盘退出旧版，再替换对应 EXE，设置与规则保留在用户数据目录；跨设备备份或迁移（含主题背景图）可通过配置导出生成 `.srconfig` 文件。切换版型、运行时或处理器架构时，请手动选择新包。商店版通过 Microsoft Store 安装和更新。

To upgrade the same portable edition, exit it from the system tray and replace its executable. Settings and rules stay in the user data directory; use `.srconfig` export for cross-device backup or migration (including theme backgrounds). Choose a package manually when switching editions, runtimes, or architectures. The Microsoft Store handles installation and updates for both Full and Lite.

---

## 📜 许可证说明（GPL-3.0-only）

本版采用 GPL-3.0-only。第三方组件沿用各自的许可证。[许可证全文](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.10/LICENSE) · [第三方声明](https://github.com/kunkunkunQoQ/SonicRoute/blob/v2.10/packaging/AndroidLab/THIRD-PARTY-NOTICES.md) · [与 v2.02 比较](https://github.com/kunkunkunQoQ/SonicRoute/compare/v2.02...v2.10)
