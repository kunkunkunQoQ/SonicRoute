# TESTING.md — BenchmarkLab 2.0 测量方法、统计规则与结果判定规范

本规范定义 SonicRoute BenchmarkLab 2.0 的测量协议、延迟口径分级、稳定性泄漏检测、版本对比统计方法、隔离边界与退出码语义。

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
- **低自身开销**：采样器默认间隔 200ms（支持 20–1000ms），无任务运行时零后台线程与零轮询；报告同时记录 `MonitorSelfCpuTimeMs` 与每次采样平均耗时 `SamplerReadOverheadMeanMs`，并配备专门的 `tool_self_overhead` 校准场景。

---

## 2. 性能指标测量规则

- **CPU 时间与周期**：以 `GetProcessTimes` 端点差值作为唯一累计基准（并可选采集 `QueryProcessCycleTime` 累计 `TotalCpuCycles`），跨不等时长窗口时按 `CpuTimePerSecondMs = TotalCpuTimeMs / DurationSeconds` 归一化到基线窗口比较，同时保留原始累计值供审计。默认回归门限 `5%` 与绝对噪声保护 `30ms`；变化非零但低于 `30ms` 标为 `INCONCLUSIVE`，不误报“零开销通过”。
- **内存与对象**：使用 `GetProcessMemoryInfo` (`PROCESS_MEMORY_COUNTERS_EX2` 优先) 采集 `WorkingSet`、`PeakWorkingSet`（进程全生命期峰值）、`WindowMaxWorkingSetBytes`（测量窗口内最高工作集）、`PrivateBytes`、`PrivateWorkingSet`、`PageFaultCount`，`GetProcessHandleCount` 采集句柄，`GetGuiResources` 采集 `GDI`/`USER` 对象，`Process.Refresh()` 后采集线程数。时间均值采用**梯形时间加权**（`CalculateTimeWeighted`）。
- **GC 与 UI 事件流**：对支持 `NativeControl` 管道的 SonicRoute 2.00+ 目标，在测量起止点分别读取 `status` 获取真实 `GC.GetTotalAllocatedBytes(true)`、`ManagedHeap`、`Gen0/1/2` 次数、`Messages`、`Dispatches`、`TimerFires`；对不支持该管道的旧版或通用程序，显式标记为 `Unmeasured`，不猜值。
- **采样质量门禁**：记录相邻采样间隔统计；超过 `max(3 × 请求间隔, 100ms)` 的间隔计为延迟间隙，延迟间隙覆盖时长超过测量窗口 `20%` 时标记 `SuitableForComparison = false`，禁止作为回归门禁通过。

---

## 3. 稳定性测试与泄漏判定

- **操作成功率与异常统计**：记录 `TotalOperations`、`SucceededOperations`、`FailedOperations`、`CanceledOperations`、`CrashCount`、`HangCount`、`RecoveryAttempts`、`RecoverySuccesses`，以及完整异常/恢复事件时间线（`Timeline`）。
- **资源增长斜率（OLS 线性回归）**：对时间序列计算普通最小二乘斜率（`MB/min`、`handles/min`、`threads/min`、`GDI/min`、`USER/min`）与决定系数 `R²`（`0..1`）。当测量窗口过短时显式设置 `ShortWindowUnreliable = true`，提示斜率仅具方向参考意义、不可等同于已证实泄漏。
- **音频转发缓冲健康**：通过 `mirror-status` 采集真实 `Discontinuities`、`OverflowFrames`、`EmptyAfterStart`（欠载次数），并验证无效端点回滚和源进程重启后的 `AppPlaybackRestore` 恢复。
- **退出资源释放核验**：开启 `SONICROUTE_CANDIDATE_METRICS=1` 并通过 `NativeControl exit` 优雅退出时，读取 `last-exit.json` 核验 `OwnedComInterfaces == 0`、`VolumeAndDeviceSubscriptions == 0`、`MtaUsageCookies == 0`。

---

## 4. 延迟测量口径分级（绝不混淆或伪造）

每个 `LatencySeries` 输出 `P50 / P90 / P95 / P99 / Mean / Min / Max / StdDev / JitterMs / ValidSampleCount / DroppedSampleCount / PacketLossPercent / Histogram`，每个 `LatencyStageBreakdown` 输出 `MedianMs / P95Ms / P99Ms / MeanMs`，并强制标注字符串枚举口径（`Method`）与时钟域（`ClockDomain`）：

| 口径枚举 (`Method`) | 含义 | 典型代表 |
| --- | --- | --- |
| `DirectEndToEnd` | 同一单调高精度时钟（Windows QPC）下的真实端到端测量 | WASAPI 脉冲发送 → SonicRoute 捕获转发 → 目标端点 `AUDCLNT_STREAMFLAGS_LOOPBACK` 回采；音量控制 → 目标进程 `ISimpleAudioVolume` 实际生效；规则管道触发 → 执行完成；ADB/TCP/ICMP RTT |
| `InProcessTimestamp` | SonicRoute 内部 QPC 时间戳分段遥测 | `MirrorMeasurement.StartToFirstPacketMs`、`P99DispatchMs`、`DesktopMirrorPlayer.FirstSignalMs` |
| `OsProxy` | 操作系统代理指标（明确说明不等价于首帧/物理渲染） | `WaitForInputIdle`、`EnumWindows` 检测到可见原生窗口 |
| `CrossDeviceEstimated` | 跨设备测量，带 NTP 四时间戳时钟偏移与 `±RTT/2` 不可约误差界 | Android 设备墙钟对比 |
| `Unmeasured` | 当前环境无法准确测量（无硬件、无回环信号、无高速摄像/声学夹具） | 玻璃到玻璃投屏显示延迟、物理扬声器-麦克风声学端到端延迟 |

---

## 5. 版本对比统计判定与状态区分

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
