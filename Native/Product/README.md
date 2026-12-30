# SonicRoute Native AOT

Full 和 Lite 共用本项目。Full 包含 Android、AirPlay、Windows Link 和蓝牙接收，Lite 提供电脑音频功能。桌面窗口、托盘、配置、规则、音频和更新功能均由本项目实现。使用仓库根目录的 `SonicRoute.Native.slnx` 开发。

## 源码索引

| 维护内容 | 入口 |
|---|---|
| 窗口、绘制、托盘与主机 | [ApplicationHost.cs](ApplicationHost.cs)、[Views](Views/)、[Ui](Ui/)、[Shell](Shell/) |
| 自动化、定时与热键 | [Automation](Automation/)、[前台与进程通知](../Monitoring/) |
| 设备、音量写入与镜像路由 | [Audio](Audio/)、[Routing](Routing/)、[原生音频库](../Audio/)、[Windows 进程音频](../../shared/WindowsAudio/) |
| 命令行、启动身份、更新服务 | [Protocol](Protocol/)、[共享更新协议与安装器](../../shared/Updates/) |
| 配置、规则与历史兼容 | [Core](../../SonicRoute.Core/)、[配置回归](../../packaging/Tests/PersistenceChecks/)、[旧客户端检查](../../packaging/Tests/LegacyCompatChecks/) |
| 语言、品牌和系统互操作 | [语言打包规则](../../shared/Localization/Localization.targets)、[九语表](../../shared/Localization/Lang/)、[图标](../../shared/Branding/)、[WIC 与 Win32](../../shared/WindowsInterop/) |

[Product.csproj](Product.csproj) 按 SDK 默认规则收录本目录源码，显式选择 Full 专用文件与外部共享输入。Full 另嵌入 WindowsLink 和 Bluetooth 语言表。Lite 无需引用 AndroidAudio，两个版型都使用同一个语言 ZIP 和图标源。历史测量工具单独放在 [tools/history](../../tools/history/README.md)。

修改后可用 [EditionChecks](../../checks/EditionChecks/) 检查两个版型的依赖、真实资源与命令管道。[ReliabilityChecks](../../checks/ReliabilityChecks/README.md) 覆盖配置恢复、日志和重启交接。

## 按改动范围最小验证速查

统一快检脚本：[packaging/Invoke-ScopedCheck.ps1](../../packaging/Invoke-ScopedCheck.ps1)（支持 `-DryRun` 仅预览命令）。

| 改动范围 (`-Scope`) | 对应模块 | 最小验证命令（在仓库根目录执行） |
| --- | --- | --- |
| `Docs` | `README*`、`docs/readme/`、`docs/performance/` | `node --test docs/performance/anonymize.test.cjs`、`node docs/performance/render.cjs --check` 与 `node docs/readme/generate.cjs --check` |
| `Core` | `SonicRoute.Core/`、配置迁移/序列化/兼容 | `SerializationChecks`、`PersistenceChecks`、`LegacyCompatChecks` |
| `Audio` | `Native/Audio/`、`Native/Product/Audio/`、`Native/Product/Routing/`、`Native/Monitoring/` | `AudioPathChecks`、`MonitoringChecks`、`AudioIdentityChecks` |
| `Android` | `SonicRoute.AndroidAudio/`、SRAP 与连接管理 | `AndroidAudioChecks`（`--srap-capture`、`--managed-connections`、`--cooperative-compat`） |
| `Edition` | `Product.csproj`、Full/Lite 边界、本地化/可靠恢复 | `checks/EditionChecks/Check-BuildContracts.ps1`、`EditionChecks`、`ReliabilityChecks` |
| `Plugins` | 插件宿主、协议、原生界面与 DSP | `checks/PluginChecks/Run.ps1 -Edition Full`，Lite 使用 `-Edition Lite`。两版都需要 MSVC x64 和 Windows SDK。 |
| `BenchmarkLab` | `tools/SonicRoute.BenchmarkLab/` | `tools/SonicRoute.BenchmarkLab/Invoke-IsolatedChecks.ps1 -Mode Light` |

`Audio` 中的 AudioPathChecks 和 MonitoringChecks 覆盖[旧音频逻辑](../../packaging/Tests/LegacyAudio/README.md)。当前音频代码另查 [AudioIdentityChecks](../ProductChecks/AudioIdentityChecks/) 及 EditionChecks。修改 Windows Link 时单独检查 [WindowsLinkChecks](../FullProbe/WindowsLinkChecks/)。构建候选包直接调用下方脚本。

## 插件

[插件协议与开发模板](../../docs/PLUGIN_PROTOCOL.md) · [宿主](Plugins/) · [离线检查](../../checks/PluginChecks/Run.ps1)。Full 和 Lite 使用各自的本地安装和授权目录。插件默认停用。

## 编译与启动

在源码根目录使用 .NET 10 SDK、Windows SDK 和对应架构的 MSVC 工具构建。Stable 候选默认写入 `../outputs/native-product-stable/candidate/<版型>-<架构>/`。指定 `-Channel Beta` 可构建 Beta 更新通道，输出到 `../outputs/native-product-beta`。以下示例使用 Beta 固定候选路径。ARM64 可通过 `-ToolCache` 指定匹配的 MSVC 缓存。

~~~powershell
& ./Native/Build-Product.ps1 -Edition Full -Architecture x64 -Channel Beta
& ./Native/Build-Product.ps1 -Edition Lite -Architecture x64 -Channel Beta
$exe = (Resolve-Path '../outputs/native-product-beta/candidate/Full-x64/SonicRoute.exe').Path
$env:SONICROUTE_CANDIDATE_ROOT = (Resolve-Path '../outputs/native-product-beta').Path
$env:SONICROUTE_CANDIDATE_ID = 'beta-local'
$env:SONICROUTE_DISABLE_DEFAULT_HOTKEYS = '1'
Start-Process -FilePath $exe -WindowStyle Hidden
& $exe --control status | Out-String
& $exe --control devices render | Out-String
& $exe --run-rule '已保存的规则名称或 ID' | Out-String
& $exe --control exit | Out-String
~~~

VS Code 的 Full 与 Lite x64 构建任务默认采用 Stable 通道。测试版请显式指定 `-Channel Beta`。需要带版本名的便携单文件时使用 `packaging/Build-Edition.ps1`，Stable 默认输出到 `../outputs/native-product-stable/editions`。该脚本也支持已有的本地程序绑定，日常候选构建可直接使用上面的 Native 脚本。

完整便携候选用 `packaging/Updates/Build-PortableRelease.ps1 -OutputDirectory <新目录>` 构建。Full 和 Lite 的 x64、ARM64 EXE 内置 .NET 10 Native AOT 运行时。四个 EXE 与更新清单 `SonicRoute-update.json`、校验文件 `SHA256SUMS.txt` 共六项资产。普通推送只验证候选，正式发布使用显式手动流程。Full 和 Lite 的商店候选按版型单独打包。[发布操作清单](../../packaging/Updates/RELEASE-CHECKLIST.md) · [Store 构建说明](../../packaging/Store/README.md)。

按上述方式设置候选环境变量后，隔离数据写入候选根目录的 `SonicRoute.NativeCandidate` 子目录。普通便携版继续使用 `%LOCALAPPDATA%\SonicRoute`。候选把 profile、版型、渠道和绝对根路径映射为互斥量、管道及激活窗口的隔离名称。在全新开发配置中，内置全局键和托盘滚轮初始关闭，避免与并行安装争抢输入。已有配置按实际绑定加载。命令测试使用单独的开发根，此外部接口和原有的规则管道独立。候选更新只接受位于本 profile 的 install 目录的目标。

## 服务调用

- ApplicationHost 拥有配置、音频、当前应用、自动化、截止时间、托盘及事务生命周期。可选视图接收 FeedbackState 和 ProductCurrentApp 的代际快照。UI 解绑时先提交 CoalescedVolumeWriter 的末值，后台音频所有者继续运行。
- Windows 端点与会话经 Native/Audio 访问。ProductAudio 控制音量、静音、设备及订阅。普通应用路由和显式多选通过 ProductRouting 进入原有 AppPlaybackOutputs 及 AppPlaybackRestore。产品中从未打开 UI 也能通过规则或管道使用这些服务。
- 普通实例只接受 [NativeCliClient.PublicSafeVerbs](Protocol/NativeCliClient.cs) 列出的控制命令。以下示例包含 `mirror-status`、`automation-status`、`volume-queue` 和 `exit` 等仅限隔离候选的命令。
- 读取命令包括 status、apps [offset]、devices render|capture、default <flow> <role>、volume <flow> <设备ID、default或PID>、route <PID> <flow>、outputs-get <PID>、mirror-status <PID>、output-state 及 automation-status。输入输出分别使用 capture 和 render。
- 绝对音量或静音写入使用 volume <flow> <target> level <0..100> 或 mute <true|false>。拖动产生的每应用音量写入使用 volume-queue <PID> <百分比>，volume-flush 等待已提交写入。route <PID> <flow> <设备ID或default> 切换应用路由。outputs-set <PID> <首选> [选中的各个ID] 表达显式多输出。
- 隔离候选设置 `SONICROUTE_CANDIDATE_METRICS=1` 后，可用 `mirror-status` 读取捕获分发统计。退出时写入 `last-exit.json`，用于核对资源释放。Windows 捕获转发的共用实现、测量口径和系统边界见 [性能工具](../Measurements/README.md#windows-捕获转发)。
- HostProbe、AudioProbe、FullProbe 和 GraphicsProbe 继续使用各自的项目入口。WPF 1.36 比较基准由本地 `v1.36` 标签固定，提交为 `3d9f9e1083b228f666e30d97e3c8edfce5e6654a`。
