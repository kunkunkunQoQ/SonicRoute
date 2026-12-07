# SonicRoute 公开性能基准 / Release benchmarks

这里记录 GitHub 正式版 Full 和 Lite 的实际资源占用。README 的常见问题引用托盘待机 CPU、快速面板内存和音频延迟实测，内存以整数 MB 表示。完整表格包含界面、音频、设备场景、持续运行和未完成的测试。

[完整对比与原始 JSON / All results and raw JSON](generated/comparison.md) · [机器可读汇总 / Machine-readable summary](generated/summary.json) · [托盘历史 / Tray history](generated/history.json)

[首轮采样器验证与原始记录 / Initial sampler validation](results/validation-v2.02/README.md)

![同一环境和采样规则下的 Full 与 Lite 托盘内存和 CPU 历史](generated/tray-history.svg)

## 测量方法

| 场景 | 测试操作和确认方式 |
| --- | --- |
| 托盘待机 | 启动到真实 Windows 通知区域。确认托盘图标注册，观察期间无可见产品窗口和人为操作。 |
| 主界面、快速面板 | 分别用产品的启动参数打开两种原生窗口，整个观察窗口内保持可见。 |
| 原生音频路由 | 将独立的低音量 PCM 源切到一个非默认输出。确认 Windows per-app 输出策略，源进程根据该策略重开 WASAPI 播放流并返回实际端点。路由耗时截至策略读回。 |
| 多设备音频转发 | 默认音频输出保留，使用产品 Process Loopback 向两个额外的可用 Windows 音频端点转发同一个 400 Hz PCM 源。观察开始和结束分别核对两个 WASAPI 渲染端点的提交帧数。 |
| 设备互联 | Full 在真实对端建立连接。记录发送端或接收端、对端设备、应用版本、传输方式、持续工作负载，以及对端收到的内容。用同样的脚本在另一台 Windows PC 上单独测量对端的资源。 |
| 投屏 | Full 连接真实投屏发送端。记录设备、传输方式、投屏方向、分辨率、帧率，以及对端在采样窗口内看到的表现。 |
| 持续运行 | 独立启动后保持托盘待机，记录首末样本、最大值和变化量。默认 5 分钟，可延长至 24 小时。变化量是该观察窗口的结果。 |

每次启动使用全新便携配置和独立实例标识。测量脚本保留产品默认功能，既有的用户实例继续运行。启动读数从创建发布版进程前开始，托盘以通过进程 ID 核验的托盘就绪回复为终点，主界面和快速面板还要求 Windows 可见原生窗口。窗口可见时间是 OS 观测点，时长包含启动调度和检查成本。默认各做三次进程冷启动，磁盘缓存由 Windows 管理，发布数据用中位数。稳态采样在 10 秒预热后开始，默认每 2 秒一次、持续 30 秒。持续运行默认每 10 秒一次。原始数据保留实际间隔。

- **Private Working Set** 是采样时驻留的私有页。**Private Bytes** 是进程私有提交量。脚本分别从 Windows 的 `PROCESS_MEMORY_COUNTERS_EX2` 读取，保留每 PID 的线程数、句柄数和 CPU 时间。汇总的内存、线程和句柄采用按实际间隔计算的梯形时间加权均值，并列出采样最大值。
- **CPU** 是观察窗口内累计进程 CPU 时间增量，除以实际秒数和宿主逻辑处理器数，结果以整机 CPU 容量的百分比表示。显示 0.000% 表示该窗口未记录到 CPU 时间增量。CPU 记录包括在两次采样之间启动并退出的 Job 内子进程。内存、线程和句柄只代表采样时仍在运行的进程。
- **隐私**：公开证据经过 `anonymize.cjs` 处理，不披露 CPU 型号、物理核心数、系统语言、精确内存字节数、操作系统补丁号、真实音频设备名称及标识、后台软件名称、实际 PID 和绝对进程启动时间。音频端点与进程使用单次测试内一致的匿名编号，测试只公开日期、顺序和相对时长，未知自由文本与非白名单字段不公开。保留逻辑处理器数用于 CPU 占用率归一化，保留 Windows 主构建号、架构和近似物理内存容量用于理解测量环境。相同公开环境字段不代表已证明硬件完全一致，跨版本比较仍需在同一测试设备上进行。
- **相关进程** 从启动前就置于 Windows Job Object 中，并跟踪所有继承 Job 的子进程。外部专用辅助进程可在设备场景中登记 PID。本地私有记录保留实际 PID 和启动时间；公开记录使用匿名进程编号、匿名进程实例编号、受限名称和采样失败状态。外部进程变化或不可读时，对应合计均值留空。Windows 共享音频引擎 `audiodg.exe` 的开销另列，供查看整机音频环境。它也处理宿主其他应用的声音。音频测试源的开销随样本另存。
- **音频转发延迟** 用独立的 BenchmarkLab WASAPI 回采脉冲测量。它从测试源的本机发声时间戳计到输出端点的数字回采，保留每次检测值和漏检计数。数值适用于对应的 Windows 音频路由和端点组合。设备、DAC、空气传播和 Bluetooth 声学延迟需要另外实测。此独立延迟测试使用 BenchmarkLab 的隔离音频配置及诊断计数，CPU 和内存数据来自上面的默认配置测试。
- **未测项** 保留 `not-run`、`unsupported`、`inconclusive` 或 `failed` 及原因。对比表保留已收集的部分样本。权限不足、无法读取私有工作集或验证不充分时，用空值。版本趋势只使用公开环境字段和采样设置相匹配的完整托盘数据，每版取最新一次 Full/Lite 配对结果。

## 新正式版复测 / Repeat for a new release

在已经登录的 Windows 桌面运行，使用 64 位 PowerShell 7.4+ 和 Node.js 24。从 Beta 仓库根目录执行。省略 `-Tag` 会使用 GitHub 的最新正式 Release。脚本下载发布文件，或使用 `-AssetDirectory` 提供已下载的文件。两种方式都与 GitHub 的 SHA-256 和文件大小核对。每次指定新输出目录，保留之前的记录。普通托盘和界面测试无需构建产品。

```powershell
$tag = 'v2.02'
$run = Join-Path ([IO.Path]::GetTempPath()) "sonicroute-$tag-release"
$probe = "$run-probe"

# 音频场景需要来自本仓库的测试源，使用 .NET 10 SDK 即可构建
dotnet build Native/AudioProbe/AudioProbe.csproj -c Release -p:PublishAot=false -o $probe
./docs/performance/Measure-Release.ps1 -Tag $tag -RunDirectory $run -AudioProbe "$probe/AudioProbe.exe"
```

- 常用选项 `-Scenarios tray,main,panel`、`-Seconds 60`、`-SoakSeconds 1800` 和 `-EnvironmentNotes '…'`。比较版本时使用相同 Windows 版本、硬件、电源方案、音频端点和采样参数，并在相同桌面条件下运行。
- 用 `-PrimaryEndpoint` 和 `-MirrorEndpoints` 指定 Windows 输出的完整显示名。默认按名称选择非默认端点。设备互联和投屏使用 `-InteractiveDevices` 开始真实连接，按提示记录硬件与工作负载。如果缺少硬件，可以用 `-DeviceUnavailableReason` 说明原因。
- **复现首轮实测**。使用 `-Seconds 30 -SoakSeconds 300`。原生路由指向一个非默认音频输出，双路镜像发往两个不同的音频端点；具体设备名称与标识不公开。其余参数和 Windows 主构建号见公开 JSON。首轮 30 秒场景按版本依次测量。原计划的长测在用户缩短时停止，两个 5 分钟窗口随后用独立实例同时采集，主机上同时有 Full 和 Lite。三个脱敏测试记录均保留。

### 数字音频回采 / Digital audio loopback

使用仓库自带的 [BenchmarkLab](../../tools/SonicRoute.BenchmarkLab/README.md) 构建命令生成 `SonicRoute.BenchmarkLab.exe`，再执行以下命令。测试选择 Windows 报告的非默认端点，优先虚拟输出。本地输出目录保留工具的私有原始报告，并导出含每组脉冲数据、状态、匿名端点和原始证据哈希的可发布 JSON。零匹配或结果不足时保留状态和漏检计数。

```powershell
$lab = 'C:\path\to\SonicRoute.BenchmarkLab.exe'
./docs/performance/Measure-AudioLatency.ps1 -BenchmarkLab $lab -ReleaseRun "$run/run.json" `
  -AssetDirectory "$run/downloads" -RunDirectory "$run-latency"
```

### 发布数据 / Publish the data

将自动脱敏后的 `run.json` 复制到 `docs/performance/results/<tag>/<run-name>.json`。如果做了数字音频回采，同时添加该次脱敏后的 `latency-full.json` 与 `latency-lite.json`，复测使用不同名称，例如 `latency-full-repeat.json`。同日重复测试用 `-PublicRunOrder` 指定递增顺序。不要提交 `*.private.json`、BenchmarkLab 私有原始报告或本地测试目录。发布前仍需人工复核匿名证据；生成器会检查公开记录是否符合脱敏规则。

```powershell
node docs/performance/render.cjs
node docs/readme/generate.cjs
node docs/performance/render.cjs --check
node docs/readme/generate.cjs --check
```

The resource runner validates the stable GitHub binaries, starts isolated portable profiles, and records timestamped Private Working Set, Private Bytes, CPU, thread, handle and per-process samples. Run the same scenarios with both editions on a signed-in desktop. Use the same machine, OS build, power plan, devices and timing for version comparisons. For real-device runs, use `-InteractiveDevices` and confirm the workload at both ends. The optional BenchmarkLab pass reports digital audio latency and missed pulses separately. Keep private originals locally and publish only the anonymized JSON exports; endpoint and process aliases are run-local. The generators update the comparison table, the history plot and the FAQ in all nine READMEs.
