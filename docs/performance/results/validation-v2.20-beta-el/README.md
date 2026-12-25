# v2.20-beta 实验性 Endpoint Loopback 专项延迟对比 / Experimental Endpoint Loopback benchmark

> [!NOTE]
> 本记录为 **`v2.20-beta` 本地 Beta 候选包（`Full-x64` 与 `Lite-x64`）** 的双版型对称对照实测，用于量化实验设置中可选开关「Endpoint Loopback（默认关闭）」开启前后的数字音频转发延迟变化。**本记录不替代、不覆盖 GitHub 正式版基线**（`generated/latest.json`、`generated/summary.json`、`generated/comparison.md` 与多语 README 仍严格保持正式版默认配置记录）。

## 原始脱敏证据 / Anonymized raw evidence

- **Full · 默认进程隔离**（`ExperimentalEndpointLoopback = false`，`CapturePath = StrictProcess`）：[el-full-baseline-process.json](el-full-baseline-process.json)
- **Full · 实验性 Endpoint Loopback**（`ExperimentalEndpointLoopback = true`，`CapturePath = EndpointLoopback`）：[el-full-experimental-endpoint.json](el-full-experimental-endpoint.json)
- **Lite · 默认进程隔离**（`ExperimentalEndpointLoopback = false`，`CapturePath = StrictProcess`）：[el-lite-baseline-process.json](el-lite-baseline-process.json)
- **Lite · 实验性 Endpoint Loopback**（`ExperimentalEndpointLoopback = true`，`CapturePath = EndpointLoopback`）：[el-lite-experimental-endpoint.json](el-lite-experimental-endpoint.json)

四份 JSON 均经 `docs/performance/anonymize.cjs`（`privacyVersion = 2`）白名单脱敏并通过 `verify()` 幂等校验，移除设备名/GUID、原始 PID、绝对路径与原始 QPC 刻度，保留相对毫秒偏移、全部 1,600 次转发脉冲记录、`ReferenceChain`、`NegativeControls`、`MirrorCounterWindows` 与 `MirrorStatus` 捕获路径遥测。

## 测量条件与 ABBA 双版型控制 / Setup and controls

- **被测产物**（均编译自同一提交 `4442ea66`，Native AOT 零 `IL2xxx`/`IL3xxx` 警告）：
  - `Full-x64` `SonicRoute.exe`：`33,869,824` bytes（`32.3 MiB`），SHA-256 `2db1e21a3be7389d7b28117a56971022eed4f0ea10a8007a91773a75d1f246ab`
  - `Lite-x64` `SonicRoute.exe`：`19,724,800` bytes（`18.8 MiB`），SHA-256 `b248d7539e175a5133b74a699fd37c4c3db634d791dbda4f4c172e44e5d6d1bd`
- **测试工具与协议**：`BenchmarkLab 2.2`（`benchmarklab-2.2-calibrated-v4`），12 ms 交替上/下行线性调频啁啾（1800↔4200 Hz，1 ms Tukey 窗）与正交解析匹配滤波（亚采样抛物线峰值定位），同一主机 QPC 时钟域。
- **宿主环境**：Windows 11 `10.0.26300` · `x64` · `16` 逻辑处理器 · `~32 GiB` 内存（测量日期 `2026-12-25` UTC，8 轮净测量时长 `475.92 s`）。
- **ABBA 对称轮次**：按 `Full-R1(Process → EL) → Lite-R1(EL → Process) → Lite-R2(Process → EL) → Full-R2(EL → Process)` 连续交替执行 **2 轮 × 100 脉冲/阶段**，每个「版型 × 模式」组合累计 **200 次单路转发 + 200 次双路转发**（全测试共 1,600 次转发啁啾 + 384 次无转发 `ReferenceChain` 啁啾 + 16 段 1,000 ms 阴性对照）。
- **单一变量控制**：三路端点均为同一组空闲 48 kHz / 2 ch 非默认虚拟输出端点；全部 8 轮均使用 `--in-source-loopback` 将源端参考回采放在音频源进程内部，使源端点处于单进程独占状态且 A/B 观测链路完全一致，唯一变量仅为 `ExperimentalEndpointLoopback`（`false` vs `true`）。

## Full 版汇总对比（2 轮合并，每模式 N = 200 脉冲/阶段）

| 指标（WASAPI 数字回采边界） | 阶段 | 默认进程隔离 (`StrictProcess`) | 实验性 EL (`EndpointLoopback`) | 实测变化 |
| --- | --- | --- | --- | --- |
| **实际生效捕获路径** (`MirrorStatus.CapturePath`) | Single / Multi | `StrictProcess` (`ConfigDisabled`) | `EndpointLoopback` (`None`) | — |
| **单路转发 P50**（R1 / R2） | `PairedDigitalOnsets` (Stage 2→8) | **53.00 ms** (`50.56` / `53.48`) | **15.09 ms** (`15.43` / `11.73`) | **-37.91 ms (-71.5%)** |
| **单路转发 P95 / P99** | `PairedDigitalOnsets` (Stage 2→8) | **60.54 / 70.67 ms** | **24.36 / 33.56 ms** | **-36.18 / -37.11 ms** |
| **单路转发均值 ± SD（有效 / 尝试）** | `PairedDigitalOnsets` (Stage 2→8) | `53.08 ± 4.05 ms` (`200 / 200`) | `15.19 ± 4.54 ms` (`200 / 200`) | `-37.89 ms` |
| **单路端到端 P50 / P95**（源提交 → 目标回采） | `Stage1To8` | **76.23 / 83.78 ms** (`200 / 200`) | **38.42 / 47.85 ms** (`200 / 200`) | **-37.81 / -35.93 ms (-49.6%)** |
| **源端固有延迟 P50 / P95**（源提交 → 源混音回采） | `Stage1To2` | `23.25 / 23.89 ms` (`200 / 200`) | `23.31 / 24.01 ms` (`200 / 200`) | `+0.06 ms`（基线一致） |
| **双路 Sink 1 转发 P50 / P95** | `MultiSink1` (Stage 2→8) | **61.28 / 68.23 ms** (`200 / 200`) | **22.83 / 26.72 ms** (`200 / 200`) | **-38.45 ms (-62.7%)** |
| **双路 Sink 2 转发 P50 / P95** | `MultiSink2` (Stage 2→8) | **60.33 / 67.38 ms** (`200 / 200`) | **18.49 / 23.23 ms** (`200 / 200`) | **-41.84 ms (-69.4%)** |
| **双路同步绝对偏差 P50 / P95** | `SyncSkew` | `2.73 / 7.78 ms` (`200 / 200`) | `5.04 / 10.17 ms` (`200 / 200`) | `+2.31 ms` |
| **双路带方向偏差 P50 / 均值**（Sink 2 − Sink 1） | `SyncSkewSigned` | `-1.28 / -0.80 ms` (`200 / 200`) | `-5.04 / -4.62 ms` (`200 / 200`) | — |
| **转发启动至首音 P50** | `StartupToFirstAudio` | `484.64 ms` (`4 / 4`) | `552.41 ms` (`4 / 4`) | `+67.77 ms` |
| **转发建立控制 RTT P50** | `ControlSetup` | `207.66 ms` (`4 / 4`) | `318.00 ms` (`4 / 4`) | `+110.34 ms` |
| **内部回调分发 P99**（R1 / R2 单路） | `MirrorStatus.P99DispatchMs` | `0.010 / 0.003 ms` | `0.004 / 0.015 ms` | 均 `<0.02 ms` |
| **单路稳态分发托管分配 / 窗口溢出 / 空缓冲** | `MirrorCounterWindows` | `0 B` / `0` / `0` | `0 B` / `0` / `0` | 零分配、零溢出 |

## Lite 版汇总对比（2 轮合并，每模式 N = 200 脉冲/阶段）

| 指标（WASAPI 数字回采边界） | 阶段 | 默认进程隔离 (`StrictProcess`) | 实验性 EL (`EndpointLoopback`) | 实测变化 |
| --- | --- | --- | --- | --- |
| **实际生效捕获路径** (`MirrorStatus.CapturePath`) | Single / Multi | `StrictProcess` (`ConfigDisabled`) | `EndpointLoopback` (`None`) | — |
| **单路转发 P50**（R1 / R2） | `PairedDigitalOnsets` (Stage 2→8) | **45.94 ms** (`43.94` / `46.51`) | **11.62 ms** (`11.39` / `13.47`) | **-34.32 ms (-74.7%)** |
| **单路转发 P95 / P99** | `PairedDigitalOnsets` (Stage 2→8) | **64.19 / 75.18 ms** | **42.42 / 51.72 ms** | **-21.77 / -23.46 ms** |
| **单路转发均值 ± SD（有效 / 尝试）** | `PairedDigitalOnsets` (Stage 2→8) | `47.57 ± 7.35 ms` (`200 / 200`) | `16.76 ± 11.35 ms` (`200 / 200`) | `-30.81 ms` |
| **单路端到端 P50 / P95**（源提交 → 目标回采） | `Stage1To8` | **69.26 / 87.44 ms** (`200 / 200`) | **35.07 / 65.64 ms** (`200 / 200`) | **-34.19 / -21.80 ms (-49.4%)** |
| **源端固有延迟 P50 / P95**（源提交 → 源混音回采） | `Stage1To2` | `23.29 / 23.95 ms` (`200 / 200`) | `23.28 / 23.97 ms` (`200 / 200`) | `-0.01 ms`（基线一致） |
| **双路 Sink 1 转发 P50 / P95** | `MultiSink1` (Stage 2→8) | **56.51 / 70.80 ms** (`200 / 200`) | **21.36 / 31.10 ms** (`200 / 200`) | **-35.15 ms (-62.2%)** |
| **双路 Sink 2 转发 P50 / P95** | `MultiSink2` (Stage 2→8) | **54.82 / 70.32 ms** (`200 / 200`) | **19.15 / 27.94 ms** (`200 / 200`) | **-35.67 ms (-65.1%)** |
| **双路同步绝对偏差 P50 / P95** | `SyncSkew` | `2.25 / 6.45 ms` (`200 / 200`) | `2.79 / 8.38 ms` (`200 / 200`) | `+0.54 ms`（基本持平） |
| **双路带方向偏差 P50 / 均值**（Sink 2 − Sink 1） | `SyncSkewSigned` | `-1.75 / -2.13 ms` (`200 / 200`) | `-2.79 / -3.30 ms` (`200 / 200`) | — |
| **转发启动至首音 P50** | `StartupToFirstAudio` | `495.65 ms` (`4 / 4`) | `552.80 ms` (`4 / 4`) | `+57.15 ms` |
| **转发建立控制 RTT P50** | `ControlSetup` | `206.45 ms` (`4 / 4`) | `309.59 ms` (`4 / 4`) | `+103.14 ms` |
| **内部回调分发 P99**（R1 / R2 单路） | `MirrorStatus.P99DispatchMs` | `0.021 / 0.003 ms` | `0.012 / 0.015 ms` | 均 `<0.03 ms` |
| **单路稳态分发托管分配 / 窗口溢出 / 空缓冲** | `MirrorCounterWindows` | `0 B` / `0` / `0` | `0 B` / `0` / `0` | 零分配、零溢出 |

### 参考直连链路与阴性对照（未从转发结果中相减）

| 校验项 | Full · 默认 | Full · EL | Lite · 默认 | Lite · EL |
| --- | --- | --- | --- | --- |
| `ReferenceChain` · Origin P50 / P95 (`32 / 32`) | `23.07 / 23.64 ms` | `23.09 / 23.62 ms` | `23.14 / 23.62 ms` | `23.15 / 23.68 ms` |
| `ReferenceChain` · Sink 1 P50 / P95 (`32 / 32`) | `20.79 / 21.91 ms` | `21.18 / 22.30 ms` | `21.20 / 22.09 ms` | `20.69 / 22.16 ms` |
| `ReferenceChain` · Sink 2 P50 / P95 (`32 / 32`) | `21.77 / 22.37 ms` | `21.75 / 22.04 ms` | `21.54 / 22.11 ms` | `21.87 / 22.38 ms` |
| 1,000 ms 阴性对照误触发（Single & Multi 全轮次） | `0`（`100–101` 包实流） | `0`（`100–101` 包实流） | `0`（`99–101` 包实流） | `0`（`99–101` 包实流） |
| 右截尾超时 / 丢失脉冲（全 1,600 次转发脉冲） | `0 / 0` | `0 / 0` | `0 / 0` | `0 / 0` |

## 适用边界与风险提示 / Scope and caveats

1. **默认行为严格不变**：产品默认关闭 `ExperimentalEndpointLoopback`，仍走零额外开销的 `StrictProcessIsolation`（`VAD\Process_Loopback`）进程隔离路径；需在「实验设置」中显式开启。
2. **独占前置条件与自动回退**：上述单路 Stage 2→8 延迟收益（Full `-37.91 ms` / Lite `-34.32 ms`）仅在目标应用**独占其输出设备**时生效（`CapturePath = EndpointLoopback`）。当其他应用或系统提示音切入同一设备时，隔离守卫会按 fail-closed 策略自动回退至 `ProcessFallback`（延迟回到进程隔离水平），并在条件恢复且经退避防抖后自动回升。
3. **异步通知串音风险**：受 Windows `AudioSessionManager2` 异步会话通知限制，高负载下其他应用或系统提示音切入瞬间仍存在极短窗口的串音可能，因此该能力保留在实验设置并附带风险提示。
4. **尾延迟与建链耗时**：开启 EL 后首次建链需完成独占端点探测与隔离守卫注册，`ControlSetup` 约增加 `+103–110 ms`；Lite 单路 EL 的 P95 存在一定尾部抖动（`42.42 ms`，仍低于进程隔离的 `64.19 ms`），全部样本均完整保留未剔除。
5. **数字边界说明**：全部数据均在 Windows WASAPI 数字回采边界测量，不含物理 DAC、扬声器、蓝牙射频与空气传播延迟，也不代表所有驱动/缓冲配置下的全局固定数值。

## 复现方式 / Reproduction

使用同仓库 `tools/SonicRoute.BenchmarkLab` 构建后，在同一组空闲非默认渲染端点上对 `Full-x64` 与 `Lite-x64` 执行 ABBA 对照（唯一差异为是否传入 `--endpoint-loopback`）：

```powershell
# 基线：默认进程隔离（StrictProcess）
& $lab run --target $exe --profile custom --suite latency --scenario audio_forwarding_latency `
  --iterations 100 --in-source-loopback --source-endpoint $src --sink-endpoints "$s1,$s2" --output "$out\r1-process" --json

# 实验：开启 Endpoint Loopback（EndpointLoopback）
& $lab run --target $exe --profile custom --suite latency --scenario audio_forwarding_latency `
  --iterations 100 --in-source-loopback --endpoint-loopback --source-endpoint $src --sink-endpoints "$s1,$s2" --output "$out\r1-endpoint" --json
```
