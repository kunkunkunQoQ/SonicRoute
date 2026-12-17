# TESTING.md — BenchmarkLab 2.2 测量方法、统计规则与结果判定规范

本规范定义 SonicRoute BenchmarkLab 2.2 的测量协议、延迟口径分级、稳定性泄漏检测、版本对比统计方法、隔离边界与退出码语义。

---

## 1. 隔离与安全边界

- **零侵入产品隔离**：所有 SonicRoute 场景均创建独立临时目录（`OwnedTestDirectory` + 随机归属标记 `.benchmarklab-owner`），设置 `SONICROUTE_DATA_DIRECTORY`、`SONICROUTE_INSTANCE_ID`、`SONICROUTE_DISABLE_DEFAULT_HOTKEYS=1`、`SONICROUTE_CANDIDATE_METRICS=1`。
- **路径与链接安全**：目标探测拒绝 UNC（`\\server\...`）、Win32 设备路径（`\\.\...`、`\\?\...`）与保留设备名；报告发布器与隔离检查脚本拒绝穿过重解析点/符号链接/联接点（ReparsePoint），且所有 CSV 文本字段均执行 RFC-4180 转义与电子表格公式注入中和。
- **进程安全清理**：所有自建被测目标、音频测试源与探针进程均受 Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) 托管；取消、超时或异常退出时自动终止并清理临时目录。对 `Attach` 附加进程严格禁止调用 `Kill`。
- **绝不干扰用户状态**：
  - 不读取或覆盖 `%LocalAppData%\SonicRoute`。
  - 不结束运行中的用户 SonicRoute 进程，不重启共享 ADB 守护进程。
  - 音频测试只对 BenchmarkLab 自己启动的隔离音频工作进程（`__worker audio-source`）写入音量、路由或转发规则，绝不修改用户应用的音量或系统默认设备。
  - 桌面窗口/前台/热键场景默认禁止执行，必须显式传入 `--allow-desktop-interaction`。
- **低自身开销**：采样器默认间隔 200ms（支持 20–1000ms），无测量任务时不启动资源采样循环；报告同时记录 `MonitorSelfCpuTimeMs` 与每次采样平均耗时 `SamplerReadOverheadMeanMs`，并配备专门的 `tool_self_overhead` 校准场景。

---

## 校准与读数边界

每次测试自动执行准备、探测、预热、观测、清理和报告保存。Studio 快速模式默认运行 3 轮。显式的命令行 light 保留单轮冒烟用法。大多数场景先核验实例 PID 与 RuleCommand 应答，再开始预热。启动测试单独计时。纯传输没有进程窗口。短操作后保留最低观察窗口，这部分包含操作结束后的空闲时间，不能换算为持续满载吞吐。

| 观测对象 | 起点与终点、计算 | 独立核对与误差来源 |
| --- | --- | --- |
| 单调时间、等待、宿主背景 | 预检中连续 3 次等待 85 ms，记录实际超时量。QPC 间隔与 GetTickCount64、精确 UTC 比较。预检和每次进程窗口用 GetSystemTimes 求整机忙碌比例 | 最小非零步长只表示本次观察到的分辨率。UTC 可能跳变，Windows 的精确时间和 QPC 可能共享底层时钟。系统时钟增量不是所有 API 的误差上界。整机负载包含目标、工具和其他程序，不能据此把波动归因给某个进程 |
| 资源采样 | 首末 GetProcessTimes 旁的 QPC 构成实际窗口。绝对到期时刻驱动采样。停止补读保留实际差分，短尾不进常规节奏统计。SamplingQuality 给出实际 Hz、间隔绝对偏差均值、边界偏移、延迟间隙、读取占比和观察到的最小正 CPU 增量 | 结束后以同 PID、同创建时间的 NtQuerySystemInformation 快照核对 CPU、周期、工作集、私有字节、私有工作集、线程、句柄、页错误及读写字节。CounterReference 是参考快照减最后一次采样，SeparationMs 包括调用耗时。两次读取间有真实变化，不能当作绝对精度或扣除项。线程枚举失败时回退至系统快照，此时线程项没有独立性 |
| CPU 与内存 | 核心占用率为区间 CPU 增量除以实测时间，整机比率再除以可见逻辑处理器数。CPU ms/s 可超过 1000。首点速率未知。内存和对象均值按时间加权，分位数描述采到的值，MiB = 字节 / 1048576 | CPU 计费有离散步长，短窗口的零增量不能证明零开销。终身工作集峰值会包含启动和预热。窗口最大值仅覆盖离散采样。私有提交、私有工作集和托管堆不能混用。页错误包含软错误，进程 I/O 并非物理磁盘吞吐 |
| GC、事件与工具成本 | 每次 status 往返的 QPC 中点界定独立遥测窗口，两次往返半宽之和写入 BoundaryUncertaintyMs。采样读取耗时与整段 BenchmarkLab 进程 CPU 分开。独立自检可显式选择 tool_self_overhead | 诊断请求本身会分配内存和触发调度。进程 CPU 包含工作负载生成，不含独立工作进程，CounterReference 在窗口外。无法从它推导目标被扰动的精确数值。GDI、USER、GC 和退出回执缺少独立硬件参考，按原始 API 或目标自报值解释 |
| 启动与 UI | Process.Start 前至校验所属 PID 后收到预期 RuleCommand 回复。每轮首次与后续启动分列，每次全新配置。最终一次就绪后独立采资源。LaunchEvidence 提供系统进程创建 FILETIME、UTC 和 QPC。状态管道请求应答与同一 PID 已有窗口 WM_NULL 分列 | 文件缓存冷热未被控制。管道应答是就绪上界，包含连接与调度。WaitForInputIdle、窗口可见、消息分发、首帧、屏幕出光是不同终点。后台测试不激活桌面，不能报告按键到画面延迟 |
| 音量、路由、规则 | 音量指令至隔离工作进程首次读到目标值，另列纯读回成本。排队刷新计至应答并在其后读回验证。路由切换计至查询一致，清理时恢复原路由并核对。规则耗时指缺失目标路径上的命令往返并核验落盘历史 | 读回含 IPC 和调度延迟，不能代表声音到达时间。只操作自建工作进程。控制指令耗时、首包、分发 P99、稳定输出数字偏移分列，不能把不同试次和统计量相加 |
| 传输与稳定性 | 仅对实际发出的探针计失败。TCP 完整校验字节，吞吐另计已确认的单向净载荷。ADB 取宿主请求前后与设备一次时间读数的中点估计，保留所有试次。退出回执缺失时无法确认资源释放 | RTT 不拆成单程。Android 时钟估算误差含半 RTT 与时间量化半格，整秒输出额外 500 ms。没有认证链路或设备时不能推断真实互联延迟。短于 15 秒或少于 15 个样本不报告泄漏斜率。斜率增长需通过更长跟踪复核 |

### 重复性与可比性

- 每轮保存原始记录。RoundDispersion 汇总轮均 CPU、工作集、私有字节、线程、句柄及主延迟每轮中位数。区间半宽按 t 临界值乘样本标准差再除以轮数平方根计算，至少 3 轮才给出。它描述独立同分布假设下的均值不确定性，不包含系统偏差。MAD 为零时检查四分位距和孤立偏离，异常只标记、全数保留。
- 多轮资源统计按轮等权，Count 为总点数，Min/Max 取全部轮次极值。轮内分位数取平均时不作为合并分位数。延迟从同名同口径的原始样本重新汇总，抖动不跨轮或缺测。少样本 P95/P99 仅为描述值。旧字段 PacketLossPercent 对非网络测量表示丢失观测比例。
- 测量时间按原始 Environment.CapturedUtc 计算，重新保存基线不会延长寿命。历史对比核对协议、强度、参数、版本类别、主机、运行时、供电及背景负载。相关音频项目校验播放设备和默认角色指纹，不能证明驱动内部缓冲、蓝牙状态或设备物理链路不变。系统校时失败、设备变化、A/A、缺轮、旧口径只能提供描述数据。
- 只在必要场景和显式工具校准中启用额外探针。独立进程计数器核对位于资源窗口外。所有时间误差保留原方向或明确标为绝对值。没有按探针成本、窗口长度或回采预测残差对结果做事后扣减。

## 2. 性能指标测量规则

- **CPU 时间与周期**：以 `GetProcessTimes` 端点差值作为唯一累计基准（并可选采集 `QueryProcessCycleTime` 累计 `TotalCpuCycles`），跨不等时长窗口时按 `CpuTimePerSecondMs = TotalCpuTimeMs / DurationSeconds` 归一化到基线窗口比较，同时保留原始累计值供审计。默认回归门限 `5%` 与绝对噪声保护 `30ms`；当相对阈值低于绝对保护且差值未超出保护时，包含差值为零的情形，判为 `INCONCLUSIVE`。
- **内存与对象**：使用 `GetProcessMemoryInfo` (`PROCESS_MEMORY_COUNTERS_EX2` 优先) 采集 `WorkingSet`、`PeakWorkingSet`（进程全生命期峰值）、`WindowMaxWorkingSetBytes`（测量窗口内最高工作集）、`PrivateBytes`、`PrivateWorkingSet`、`PageFaultCount`，`GetProcessHandleCount` 采集句柄，`GetGuiResources` 采集 `GDI`/`USER` 对象，优先通过 `NtGetNextThread` 按目标进程枚举线程。时间均值采用**梯形时间加权**（`CalculateTimeWeighted`）。
- **GC 与 UI 事件流**：对支持 `NativeControl` 管道的 SonicRoute 2.00+ 目标，在测量起止点分别读取 `status` 获取真实 `GC.GetTotalAllocatedBytes(true)`、`ManagedHeap`、`Gen0/1/2` 次数、`Messages`、`Dispatches`、`TimerFires`；对不支持该管道的旧版或通用程序，显式标记为 `Unmeasured`，不猜值。
- **采样质量门禁**：记录相邻采样间隔统计；超过 `max(1.75 × 请求间隔, 请求间隔 + 50ms)` 的间隔计为延迟间隙，延迟间隙覆盖时长超过测量窗口 `20%` 时标记 `SuitableForComparison = false`，禁止作为回归门禁通过。

---

## 3. 稳定性测试与泄漏判定

- **操作成功率与异常统计**：记录 `TotalOperations`、`SucceededOperations`、`FailedOperations`、`CanceledOperations`、`CrashCount`、`HangCount`、`RecoveryAttempts`、`RecoverySuccesses`，以及逐轮异常与恢复时间线（`Timeline`）。总完成比例保留取消操作，另列 `NonCanceledSuccessPercent` 作为排除已记录取消后的成功率，用于比较。
- **资源增长斜率（OLS 线性回归）**：对时间序列计算普通最小二乘斜率（`MB/min`、`handles/min`、`threads/min`、`GDI/min`、`USER/min`）与决定系数 `R²`（`0..1`）。当测量窗口过短时显式设置 `ShortWindowUnreliable = true`，省略斜率，保留原始样本。
- **音频转发缓冲健康**：通过 `mirror-status` 采集真实 `Discontinuities`、`OverflowFrames`、`EmptyAfterStart`（欠载次数），并验证无效端点回滚和源进程重启后的 `AppPlaybackRestore` 恢复。
- **退出资源释放核验**：开启 `SONICROUTE_CANDIDATE_METRICS=1` 并通过 `NativeControl exit` 优雅退出时，读取 `last-exit.json` 核验 `OwnedComInterfaces == 0`、`VolumeAndDeviceSubscriptions == 0`、`MtaUsageCookies == 0`。

---

## 4. 延迟测量口径分级（绝不混淆或伪造）

每个 `LatencySeries` 输出 `P50 / P90 / P95 / P99 / Mean / Min / Max / StdDev / JitterMs / ValidSampleCount / DroppedSampleCount / PacketLossPercent / Histogram`，每个 `LatencyStageBreakdown` 输出 `MedianMs / P95Ms / P99Ms / MeanMs`，并强制标注字符串枚举口径（`Method`）与时钟域（`ClockDomain`）：

| 口径枚举 (`Method`) | 含义 | 典型代表 |
| --- | --- | --- |
| `DirectEndToEnd` | 同一单调高精度时钟（Windows QPC）下的真实端到端测量 | 音量控制 → 目标进程 `ISimpleAudioVolume` 实际生效；规则管道触发 → 执行完成；ADB/TCP/ICMP RTT |
| `InProcessTimestamp` | SonicRoute 内部 QPC 时间戳分段遥测 | `MirrorMeasurement.StartToFirstPacketMs`、`P99DispatchMs`、`DesktopMirrorPlayer.FirstSignalMs` |
| `OsProxy` | 操作系统代理指标或估算，不等同于端到端实测 | `WaitForInputIdle`、可见原生窗口；以源端和转发端 WASAPI 数字混音起点之差计算的 `audio_forwarding_latency` |
| `CrossDeviceEstimated` | 跨设备测量，误差估算包含半 RTT 和设备时间量化半格 | Android 设备墙钟对比 |
| `Unmeasured` | 当前环境无法准确测量（无硬件、无回环信号、无高速摄像/声学夹具） | 玻璃到玻璃投屏显示延迟、物理扬声器-麦克风声学端到端延迟 |

---

转发测试在同一台主机上用源端和副端点 WASAPI 回采包的 QPC 时间戳加帧内偏移确定标记起点，报告为 OsProxy。每组先做无标记对照。源起点需要落在队列预测的 ±50 ms 内，目标相对源需为 0 至 350 ms。PulseAttempts 逐次保留起点、预测、残差和缺失。预测只用于匹配与诊断。带时间戳错误、不连续或不合理的回采包不计入样本；单路及双路配对须至少有 4 个有效脉冲且达到计划数的 80%。双路分别报告每个端点缺测及配对缺测。此口径不与旧版标记为 DirectEndToEnd 的结果直接比较。

- 短停止样本不计入定时采样节奏，但计入实际覆盖时长；首样本相对开始、末样本相对停止请求的偏差单独保留。窗口偏离超过同一延迟门槛，或 CPU/I/O 累计值逆跳，作为证据不足，原始样本不删。CPU 周期必须有真实首尾读数，否则为未知。
- 音频回采必须有连续的两段 2 ms、1 kHz 音调证据；按确认到的起点而不是后续确认时刻计时。仍然是数字回采估算，不测声学输出。

## 5. 版本对比统计判定与状态区分

- 延迟只比较同名主指标，且方法、单位、阶段和时钟域一致。缺项保留原轮位置；不能用次指标、其他轮或零值替代。P50 与抖动每轮至少 3 个有效样本，P95 每轮至少 20 个方可用于判定；这只是下限，不代表尾部已精确。抖动只基于同一轮相邻样本；跨时钟误差不明时不能当作零。
- 新采样/对比协议为 `benchmarklab-2.2-calibrated-v4`（参见 `MeasurementProtocol.CurrentRevision`）。旧版证据仍可读取，但须用新协议重采基线，不能与新版直接做回归判定。

- **交替 A/B 配对**：同场景 Baseline 与 Candidate 相邻测量，奇偶轮次交换顺序，使用**配对差值 95% 描述性 t 区间**（`paired-t`）。
- **历史基线对比**：采用独立样本 **Welch-Satterthwaite 95% t 区间**（`welch-t`），同时强制校验协议修订、窗口时长、预热、采样间隔、宿主 CPU/OS 及基线有效期（默认 7 天）。
- **门限重叠规则**：当至少 3 轮时，若 95% 区间跨越决策门限，或轮次少于 3 轮，一律判定为 `INCONCLUSIVE`（证据不足），绝不误判为 `PASS` 或确认退化。
- **严格状态区分**：
  - `PASS`：满足统计比较且全部已执行场景未检出超门限退化（仍需核对 `DecisionReadiness.RecommendedProtocolMet` 是否满足 5 轮 × 30s 推荐发布门禁）。
  - `REGRESSION_DETECTED`：至少一项指标具有可重复统计证据超出退化门限。
  - `INCONCLUSIVE`：证据不足（含 `EvidenceInsufficient`）、轮次不够、方差过大、采样延迟超限、A/A 对照或包含部分 `Unsupported` 场景。
  - `UNSUPPORTED`：所有选中场景当前环境或目标版本均不支持，无法进行有效测量。
  - `EXECUTION_ERROR`：进程崩溃、超时、负载未确认、IPC 失败或测量期间目标二进制哈希改变。
  - `NOT_RUN` / `PARTIAL`：分别标识未执行、取消保留的部分结果；绝不显示为通过。

---

## 6. 稳定退出码

| 退出码 | 状态 | 含义 |
| --- | --- | --- |
| `0` | `PASS` / `MEASURED` | 对比未检出超阈值退化，或单目标测试测量完成，或自检全部通过 |
| `1` | `REGRESSION_DETECTED` | 对比检出统计确认的退化，或 `verify` 自检有失败项 |
| `2` | `INVALID_ARGUMENTS` | 参数非法/冲突、文件或基线/任务不存在、输出目录非空 |
| `3` | `EXECUTION_ERROR` | 启动失败、崩溃、超时、负载校验失败或运行期间目标文件变更 |
| `4` | `INCONCLUSIVE` | 波动未收敛、轮次不足、`EvidenceInsufficient`（有效样本不足）、采样不合格、A/A 对照或基线不可比 |
| `5` | `UNSUPPORTED` | 所选场景均缺少必要环境或版本能力，全部为 `Unsupported` |
| `130` | `CANCELED` | 收到 Ctrl+C 或 `cancel --job`，已清理自建进程并保留部分结果 |
