# v2.20-beta 实验性 Endpoint Loopback 专项延迟对比 / Experimental Endpoint Loopback benchmark

> [!NOTE]
> 本记录为 **`v2.20-beta` 本地 Beta 候选包（`Full-x64`）** 的专项对照实测，用于量化实验设置中可选开关「Endpoint Loopback（默认关闭）」开启前后的数字音频转发延迟变化。**本记录不替代、不覆盖 GitHub 正式版基线**（`generated/latest.json`、`generated/summary.json`、`generated/comparison.md` 与多语 README 仍严格保持正式版默认配置记录）。

## 原始脱敏证据 / Anonymized raw evidence

- 默认进程隔离基线（`ExperimentalEndpointLoopback = false`，`CapturePath = StrictProcess`）：[el-baseline-process.json](el-baseline-process.json)
- 实验性 Endpoint Loopback（`ExperimentalEndpointLoopback = true`，`CapturePath = EndpointLoopback`）：[el-experimental-endpoint.json](el-experimental-endpoint.json)

两份 JSON 均经 `docs/performance/anonymize.cjs`（`privacyVersion = 2`）白名单脱敏并通过 `verify()` 幂等校验，移除设备名/GUID、原始 PID、绝对路径与原始 QPC 刻度，仅保留相对毫秒偏移、每轮脉冲记录、`ReferenceChain`、`NegativeControls` 与 `MirrorStatus` 捕获路径遥测。

## 测量条件与 A/B 控制 / Setup and controls

- **被测产物**：同一份 `v2.20-beta` `Full-x64` Native AOT 候选包 `SonicRoute.exe`（`33,579,520` bytes / `32.0 MiB`，SHA-256 `38fa077528475e5284a5b430699013db67c68aea2ec19d6e8cda58a0fc12fccd`，基线提交 `25dc7dd6`）。
- **测试工具与协议**：`BenchmarkLab 2.2`（`benchmarklab-2.2-calibrated-v4`），12 ms 交替上/下行线性调频啁啾（1800↔4200 Hz，1 ms Tukey 窗）与正交解析匹配滤波（亚采样抛物线峰值定位），同一主机 QPC 时钟域。
- **宿主环境**：Windows 11 `10.0.26300` · `x64` · `16` 逻辑处理器 · `~32 GiB` 内存（测量日期 `2026-12-24` UTC）。
- **ABBA 对称设计**：按 `R1 Process → R1 EL → R2 EL → R2 Process` 连续交替执行 2 轮 × 50 脉冲/阶段，每种模式累计 **100 次单路转发 + 100 次双路转发**，另含每轮每端点 16 次（合计 32 次/端点）无转发直连 `ReferenceChain` 及每阶段前 1,000 ms 阴性对照。
- **单一变量控制**：三路端点均为同一组空闲 48 kHz / 2 ch 非默认虚拟输出端点；两组测试均使用 `--in-source-loopback` 将源端参考回采放在音频源进程内部，使源端点严格处于单进程独占状态且 A/B 观测链路完全一致，唯一变量仅为 `ExperimentalEndpointLoopback`（`false` vs `true`）。

## 汇总对比（2 轮合并，每模式 N = 100 脉冲/阶段）

| 指标（WASAPI 数字回采边界） | 阶段 | 默认进程隔离 (`StrictProcess`) | 实验性 EL (`EndpointLoopback`) | 实测变化 |
| --- | --- | --- | --- | --- |
| **实际生效捕获路径** (`MirrorStatus.CapturePath`) | Single / Multi | `StrictProcess` (`ConfigDisabled`) | `EndpointLoopback` (`None`) | — |
| **单路转发 P50**（R1 / R2） | `PairedDigitalOnsets` (Stage 2→8) | **52.22 ms** (`48.78` / `53.94`) | **19.64 ms** (`21.31` / `19.01`) | **-32.58 ms (-62.4%)** |
| **单路转发 P95 / P99** | `PairedDigitalOnsets` (Stage 2→8) | **57.39 / 57.99 ms** | **24.79 / 25.26 ms** | **-32.60 / -32.73 ms** |
| **单路转发均值 ± SD（有效 / 尝试）** | `PairedDigitalOnsets` (Stage 2→8) | `50.80 ± 5.13 ms` (`100 / 100`) | `19.07 ± 3.72 ms` (`100 / 100`) | `-31.73 ms` |
| **单路端到端 P50 / P95**（源提交 → 目标回采） | `Stage1To8` | **75.32 / 80.32 ms** (`100 / 100`) | **42.81 / 47.56 ms** (`100 / 100`) | **-32.51 / -32.76 ms (-43.2%)** |
| **源端固有延迟 P50 / P95**（源提交 → 源混音回采） | `Stage1To2` | `23.22 / 23.90 ms` (`100 / 100`) | `23.29 / 23.93 ms` (`100 / 100`) | `+0.07 ms`（基线一致） |
| **双路 Sink 1 转发 P50 / P95** | `MultiSink1` (Stage 2→8) | **57.02 / 58.99 ms** (`100 / 100`) | **19.86 / 27.61 ms** (`100 / 100`) | **-37.16 ms (-65.2%)** |
| **双路 Sink 2 转发 P50 / P95** | `MultiSink2` (Stage 2→8) | **57.26 / 63.90 ms** (`100 / 100`) | **16.45 / 24.39 ms** (`99 / 100`*) | **-40.81 ms (-71.3%)** |
| **双路同步绝对偏差 P50 / P95** | `SyncSkew` | `2.63 / 5.53 ms` (`100 / 100`) | `2.87 / 5.43 ms` (`99 / 100`*) | `+0.24 ms`（持平） |
| **双路带方向偏差 P50 / 均值**（Sink 2 − Sink 1） | `SyncSkewSigned` | `+1.69 / +1.31 ms` (`100 / 100`) | `-2.87 / -2.55 ms` (`99 / 100`*) | — |
| **转发启动至首音 P50** | `StartupToFirstAudio` | `239.87 ms` (`4 / 4`) | `233.38 ms` (`4 / 4`) | `-6.49 ms` |
| **转发建立控制 RTT P50** | `ControlSetup` | `173.18 ms` (`4 / 4`) | `199.31 ms` (`4 / 4`) | `+26.13 ms` |
| **内部回调分发 P99**（R1 / R2 单路） | `MirrorStatus.P99DispatchMs` | `0.018 / 0.007 ms` | `0.005 / 0.005 ms` | 均 `<0.02 ms` |
| **单路稳态分发托管分配 / 溢出 / 空缓冲** | `MirrorStatus` | `0 B` / `0` / `0` | `0 B` / `0` / `0` | 零分配、零溢出 |

*\* 注：`el-experimental-endpoint.json` Round 1 双路第 7 脉冲在 Sink 1 正常命中（`12.31 ms`，相关性 `0.9998`），Sink 2 侧回采未命中（`TimeoutCensored`），按 Protocol v2 规范显式保留为右截尾观测（`99 / 100`，`Censored = 1`），未静默丢弃。*

### 参考直连链路与阴性对照（未从转发结果中相减）

| 校验项 | 默认进程隔离 (`StrictProcess`) | 实验性 EL (`EndpointLoopback`) |
| --- | --- | --- |
| `ReferenceChain` · Origin P50 / P95 (`32 / 32`) | `23.31 / 23.99 ms` | `23.22 / 23.84 ms` |
| `ReferenceChain` · Sink 1 P50 / P95 (`32 / 32`) | `21.45 / 22.25 ms` | `21.20 / 21.81 ms` |
| `ReferenceChain` · Sink 2 P50 / P95 (`32 / 32`) | `21.99 / 22.54 ms` | `21.79 / 22.48 ms` |
| 1,000 ms 阴性对照误触发（Single & Multi 全轮次） | `0`（各路 `100–101` 包实流） | `0`（各路 `99–101` 包实流） |

## 适用边界与风险提示 / Scope and caveats

1. **默认行为严格不变**：产品默认关闭 `ExperimentalEndpointLoopback`，仍走零额外开销的 `StrictProcessIsolation`（`VAD\Process_Loopback`）进程隔离路径；需在「实验设置」中显式开启。
2. **独占前置条件与自动回退**：上述 `-32.6 ms`（单路 Stage 2→8）延迟收益仅在目标应用**独占其输出设备**时生效（`CapturePath = EndpointLoopback`）。当其他应用或系统提示音切入同一设备时，隔离守卫会按 fail-closed 策略自动回退至 `ProcessFallback`（延迟回到进程隔离水平），并在条件恢复且经退避防抖后自动回升。
3. **异步通知串音风险**：受 Windows `AudioSessionManager2` 异步会话通知限制，高负载下其他应用或系统提示音切入瞬间仍存在极短窗口的串音可能，因此该能力保留在实验设置并附带风险提示。
4. **数字边界说明**：全部数据均在 Windows WASAPI 数字回采边界测量，不含物理 DAC、扬声器、蓝牙射频与空气传播延迟，也不代表所有驱动/缓冲配置下的全局固定数值。

## 复现方式 / Reproduction

使用同仓库 `tools/SonicRoute.BenchmarkLab` 构建后，在同一组空闲非默认渲染端点上执行 ABBA 对照（唯一差异为是否传入 `--endpoint-loopback`）：

```powershell
# 基线：默认进程隔离（StrictProcess）
& $lab run --target $exe --profile custom --suite latency --scenario audio_forwarding_latency `
  --iterations 50 --in-source-loopback --source-endpoint $src --sink-endpoints "$s1,$s2" --output "$out\r1-process" --json

# 实验：开启 Endpoint Loopback（EndpointLoopback）
& $lab run --target $exe --profile custom --suite latency --scenario audio_forwarding_latency `
  --iterations 50 --in-source-loopback --endpoint-loopback --source-endpoint $src --sink-endpoints "$s1,$s2" --output "$out\r1-endpoint" --json
```
