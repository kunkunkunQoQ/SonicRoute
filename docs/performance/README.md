# SonicRoute 公开性能基准 / Release benchmarks

这里记录 GitHub 正式版 Full 和 Lite 的实际资源占用与数字音频转发延迟。README 的常见问题引用托盘待机 CPU、快速面板内存和数字音频回采延迟实测，内存以整数 MB 表示。完整表格包含界面、关窗内存释放、音频、设备场景、串行持续运行和历史协议对照记录。

[完整对比与原始 JSON / All results and raw JSON](generated/comparison.md) · [机器可读汇总 / Machine-readable summary](generated/summary.json) · [托盘历史 / Tray history](generated/history.json)

[首轮采样器验证与原始记录 / Initial sampler validation](results/validation-v2.02/README.md) · [实验性 Endpoint Loopback 专项对比（v2.20-beta）/ Experimental EL benchmark](results/validation-v2.20-beta-el/README.md)

![同一环境和采样规则下的 Full 与 Lite 托盘内存和 CPU 历史](generated/tray-history.svg)

![SonicRoute 正式版数字音频转发延迟对比](generated/latency-comparison.svg)

![SonicRoute 正式版各工作负载私有工作集内存对比](generated/memory-comparison.svg)

## 测量协议与边界（Protocol v2）

> [!IMPORTANT]
> 本目录同时保留历史 **Schema 1**（`benchmarklab-2.0-unified-v1`）与重建后的 **Schema 2**（`release-resource-v2` / `benchmarklab-2.2-calibrated-v4`）公开记录。由于测量边界、测试信号（1 kHz 单音阈值 → 12 ms 双向线性调频啁啾正交相关）、预热时长（10 s → 20 s）、串行隔离（原并发 Soak → 严格互斥串行）和轮次设计不同，**Schema 1 与 Schema 2 的数据不得直接混入同一趋势线比较**。

| 场景 | 测试操作和确认方式 |
| --- | --- |
| 托盘待机 (`tray`) | 启动独立便携实例并核验 PID 与隔离开关，观察期间无可见产品窗口和人为操作。若执行环境无 Explorer 通知区域（`Shell_TrayWnd` 缺失），脚本如实记录 `notificationAreaPresent=false`、`trayRegistered=false`，不伪造托盘图标注册。 |
| 主界面、快速面板 (`main`, `panel`) | 分别用 `--main` / `--panel` 启动原生 Direct2D 分层窗口并保持可见，记录全部可见窗口列表（Full 快速面板默认同时打开 `Quick panel` 与 `Device panel` 两扇窗口，Lite 仅打开 `Quick panel` 一扇）。 |
| 关窗资源释放 (`main-close`, `panel-close`) | 先打开界面并采集关闭前快照（`preClose`），发送关闭指令等待所有可见窗口隐藏（记录 `closeHideMilliseconds`），再经完整预热后采集关闭后的稳态内存/线程/句柄。 |
| 原生音频路由 (`native-route`) | 将仓库 `AudioProbe` 产生的独立低音量 400 Hz PCM 源切至非默认输出，核对 Windows per-app 策略读回，并确认源进程按策略重开 WASAPI 播放流至目标端点。 |
| 多设备音频转发 (`multi-output`) | 保留源输出，使用产品 `VAD\Process_Loopback` 向两个额外 Windows 音频端点同时转发同一个 PCM 源，在观察首尾核对两路 WASAPI 渲染端点的提交帧数递增且无溢出。 |
| 设备互联、投屏 (`device-link`, `casting`) | Full 在真实物理对端建立连接；缺少物理对端或授权条件时如实标注 `not-run` / `unsupported` 及原因，不以 Ping/ADB RTT 冒充媒体延迟。 |
| 持续运行 (`soak`) | 通过本机互斥锁严格串行独立运行 Full 与 Lite（禁止并发），默认 20 秒预热 + 5 分钟（300 秒）稳态观测，记录首末差值、最大值、线程与句柄变化；仅代表实际观察时长结论。 |

每次运行使用全新便携配置、独立实例标识和 `SONICROUTE_DISABLE_DEFAULT_HOTKEYS=1`（不干扰用户现有正式实例与快捷键）。默认 3 轮交替顺序（`Full → Lite`、`Lite → Full`、`Full → Lite`），稳态前 20 秒预热、30 秒采样窗口（每 2 秒采样），首次与重复进程启动分别记录（Windows 文件缓存未清空，不标称为严格磁盘冷启动）。

- **内存与资源**：分别从 `PROCESS_MEMORY_COUNTERS_EX2` 读取 **Private Working Set**（驻留私有页）、**Private Bytes**（私有提交）、**Working Set**、线程、句柄、GDI/User 对象与 I/O 计数。汇总均值为按实际采样间隔计算的梯形时间加权均值，同时保留采样最大值、宿主整机忙占比与采样间隔抖动质量。
- **CPU**：窗口内累计 Job 进程组 CPU 时间增量除以实际秒数与宿主逻辑处理器数，报告**整机 CPU 占比**（`all logical CPUs = 100%`），同时在机器摘要中提供**单核心等效占比**（`× logicalProcessors`）。`0.000%` 表示该观察窗口内未记录到可观测的 CPU 时间增量。Windows 共享音频引擎 `audiodg.exe` 另列且在 Schema 2 中归一化为窗口内相对增量（不泄露系统启动以来的累计时长）。
- **数字音频转发延迟（`benchmarklab-2.2-calibrated-v4`）**：使用 12 ms 交替上/下行线性调频啁啾（1800↔4200 Hz，1 ms Tukey 窗）与正交解析匹配滤波（亚采样抛物线峰值定位），在同一主机 QPC 时钟域下同步测量：
  - **参考链路 (`ReferenceChain`)**：无 SonicRoute 转发时的直连渲染提交 → 同端点 WASAPI 回采基线（仅作归因参考，**绝不**从转发延迟中相减）；
  - **端到端数字边界**：同时报告 **Stage 1→2**（源端固有）、**Stage 1→8**（源提交 → 目标回采）与 **Stage 2→8**（配对源回采 → 目标回采，`PairedDigitalOnsets`）；
  - **双路同步偏差**：同时保留**带方向时间差 (`SyncSkewSigned = T_sink2 - T_sink1`)**（含 OLS 时钟漂移 `ms/min`、`ppm`、`R²`）与**绝对偏差 (`SyncSkew`)**，并与源端回采解耦；
  - **对照与截尾**：每阶段前执行 1,000 ms 阴性对照并核验真实包流计数，超时样本（>500 ms）显式保留为右截尾观测，不静默丢弃；物理 DAC、扬声器、空气传播、蓝牙射频与麦克风声学延迟明确标记为未测量。
- **隐私脱敏**：所有公开 JSON 经 `anonymize.cjs` 严格白名单过滤与幂等校验（`verify()`），移除 CPU 型号、主机名、用户名、绝对路径、真实音频设备名称/GUID/哈希、真实 PID、绝对启动时间、原始 QPC 刻度与 `QpcFrequencyHz`；脉冲原始证据转化为相对毫秒偏移与单次运行内一致的匿名端点编号（`Endpoint-01` 等）。

## 实验性 Endpoint Loopback 专项对比（v2.20-beta，不替代正式版基线）

> [!NOTE]
> 以下数据来自 `v2.20-beta` 本地 `Full-x64` 与 `Lite-x64` 候选包的 ABBA 双版型对照实测（2 轮 × 100 脉冲/阶段，每版型每模式 200 次单路 + 200 次双路，共 1,600 次转发脉冲，全量有效 `0` 丢包、`0` 右截尾，同协议 `benchmarklab-2.2-calibrated-v4`），仅反映在实验设置中手动开启 **Endpoint Loopback** 且目标应用独占输出设备时的数字转发延迟变化；正式版默认配置仍为 `StrictProcessIsolation`，`generated/latest.json` 与 README 基准未改动。完整过程、参考链路与四份脱敏 JSON 见 [v2.20-beta EL 专项记录](results/validation-v2.20-beta-el/README.md)。

| 版型 | 指标（WASAPI 数字边界，`v2.20-beta`） | 默认进程隔离 (`StrictProcess`) | 实验性 EL (`EndpointLoopback`) | 实测变化 |
| --- | --- | --- | --- | --- |
| **Full** | 单路转发 P50 / P95 (`PairedDigitalOnsets`, Stage 2→8) | `53.00 / 60.54 ms` (`200 / 200`) | **`15.09 / 24.36 ms`** (`200 / 200`) | **-37.91 / -36.18 ms (-71.5%)** |
| **Full** | 单路端到端 P50 / P95 (`Stage1To8`, 源提交 → 目标回采) | `76.23 / 83.78 ms` (`200 / 200`) | **`38.42 / 47.85 ms`** (`200 / 200`) | **-37.81 / -35.93 ms (-49.6%)** |
| **Full** | 双路 Sink 1 / Sink 2 转发 P50 (Stage 2→8) | `61.28 / 60.33 ms` (`200 / 200`) | **`22.83 / 18.49 ms`** (`200 / 200`) | **-38.45 / -41.84 ms** |
| **Lite** | 单路转发 P50 / P95 (`PairedDigitalOnsets`, Stage 2→8) | `45.94 / 64.19 ms` (`200 / 200`) | **`11.62 / 42.42 ms`** (`200 / 200`) | **-34.32 / -21.77 ms (-74.7%)** |
| **Lite** | 单路端到端 P50 / P95 (`Stage1To8`, 源提交 → 目标回采) | `69.26 / 87.44 ms` (`200 / 200`) | **`35.07 / 65.64 ms`** (`200 / 200`) | **-34.19 / -21.80 ms (-49.4%)** |
| **Lite** | 双路 Sink 1 / Sink 2 转发 P50 (Stage 2→8) | `56.51 / 54.82 ms` (`200 / 200`) | **`21.36 / 19.15 ms`** (`200 / 200`) | **-35.15 / -35.67 ms** |
| **Full / Lite** | 双路同步绝对偏差 P50 (`SyncSkew`) · 单路稳态分配 / 溢出 | `2.73 / 2.25 ms` · `0 B` / `0` | `5.04 / 2.79 ms` · `0 B` / `0` | 零分配、零溢出 |

*注：开启 EL 仅在目标应用独占输出设备时生效；存在其他应用或系统提示音切入时会自动回退至进程隔离模式。*

## 新正式版复测 / Repeat for a new release

在 64 位 Windows PowerShell 5.1 或 PowerShell 7.4+ 与 Node.js 24 下运行（从仓库根目录执行）。脚本自动核对 GitHub 正式版（或 `-Offline -AssetDirectory` 本地已校验文件）的 SHA-256 与字节大小，并通过本机互斥锁保证不会并发干扰。

```powershell
$tag = 'v2.02'
$run = Join-Path ([IO.Path]::GetTempPath()) "sonicroute-$tag-release"
$probe = "$run-probe"

# 音频场景需要仓库自带的 AudioProbe 测试源（.NET 10 SDK）
dotnet build Native/AudioProbe/AudioProbe.csproj -c Release -p:PublishAot=false -o $probe
./docs/performance/Measure-Release.ps1 -Tag $tag -RunDirectory $run -AudioProbe "$probe/AudioProbe.exe" -Rounds 3
```

### 数字音频回采 / Digital audio loopback

构建仓库自带的 [BenchmarkLab](../../tools/SonicRoute.BenchmarkLab/README.md) 生成 `SonicRoute.BenchmarkLab.exe`，随后执行（默认 3 轮交替顺序、每阶段 100 脉冲）：

```powershell
$lab = 'C:\path\to\SonicRoute.BenchmarkLab.exe'
./docs/performance/Measure-AudioLatency.ps1 -BenchmarkLab $lab -ReleaseRun "$run/run.json" `
  -AssetDirectory "$run/downloads" -RunDirectory "$run-latency" -Rounds 3 -Pulses 100
```

### 发布数据 / Publish the data

将脱敏后的 `run.json` 复制到 `docs/performance/results/<tag>/<run-name>.json`，并添加脱敏后的 `latency-full-v2.json` / `latency-lite-v2.json`（保留旧版 Schema 1 历史记录不覆盖）。切勿提交 `*.private.json` 或本地原始 BenchmarkLab 目录。

```powershell
node --test docs/performance/anonymize.test.cjs
node docs/performance/render.cjs
node docs/readme/generate.cjs
node docs/performance/render.cjs --check
node docs/readme/generate.cjs --check
```
