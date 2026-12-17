# AI-GUIDE.md — SonicRoute BenchmarkLab 2.2 完整 AI 操作手册

本手册面向进入本工作区的 AI 代理，无需用户额外解释即可独立完成能力探测、场景选择、轻量/全量/专项测量、前后对比回归、异常排查、紧凑摘要读取、AI Review 编写及最终报告交付。

---

## 一、定位与构建工具

工具位于仓库的 `tools/SonicRoute.BenchmarkLab`（亦支持独立目录运行；`.NET 8 x64`，项目版本 `2.2.0`，采样协议 `benchmarklab-2.2-calibrated-v4`，通过自带独立 `Directory.Build.props` / `Directory.Build.targets` 隔绝主仓库产品版本与构建重定向，同时完整支持 `dotnet build --artifacts-path`）。为避免上层目录可能存在的 `global.json`（例如锁定 `.NET 10`）干扰 `.NET 8` 构建，建议在临时目录或通过 `Invoke-IsolatedChecks.ps1` 构建：

```powershell
# 在 tools/SonicRoute.BenchmarkLab 目录下（或传入相对/绝对项目路径）
Push-Location ([IO.Path]::GetTempPath())
try {
    dotnet build "<path-to-repo>\tools\SonicRoute.BenchmarkLab\SonicRoute.BenchmarkLab.csproj" -c Release --nologo
}
finally {
    Pop-Location
}

$Lab = ".\bin\Release\net8.0-windows\SonicRoute.BenchmarkLab.exe"
$Target = $env:SONICROUTE_EXE # 或 .\path\to\SonicRoute.exe
```

常用环境变量：
- `SONICROUTE_BENCHMARK_TARGET_DIRS`：分号分隔的额外目标扫描目录（`capabilities` 发现本地候选二进制用）。
- `SONICROUTE_BENCHMARK_STATE_ROOT`：覆盖默认任务/状态存储根目录（默认优先工具目录下的 `state/`）。
- `SONICROUTE_BENCHMARK_BASELINES_DIR`：覆盖不可变历史基线存储目录。
- `EDGE_PATH`：指定 Microsoft Edge 路径（用于无头浏览器验收）。

Windows 双击入口见 [README.md](README.md)。报告摘要的 `ReviewStatus` 可能为 `missing`、`stale`、`invalid`、`pending` 或 `complete`；`invalid` 表示标注文件存在但无法通过校验，原始测量摘要仍可读取。

需对外发测量结果时，用 `report share <dir> --output <fresh-dir> --json` 导出独立的脱敏 JSON、Markdown、HTML；无 `--output` 则只预览。不把原始证据、普通 `report summary/read` 输出或 AI Review 当成脱敏分享版。分享版保留测量状态（含未测、无效、估算口径）和主要数值，不作为版本对比基线。来源摘要 `SourceReportSha256` 与分享 JSON 文件自身的 `ShareJsonSha256` 各有用途。

CLI 通用约定：
- 每个子命令均支持 `--help` / `-h`（退出码 `0`）。
- 所有键值选项同时支持 `--key value` 与 `--key=value`。
- 所有 `--json` 输出均采用 **PascalCase**、**字符串枚举**、**UTF-8 原文（不 `\uXXXX` 转义中文）**。
- 当传入 `--json` 且发生参数、路径、执行或取消异常时，输出结构化错误对象：
  ```json
  { "ExitCode": 2, "ErrorType": "ArgumentError", "Error": "..." }
  ```

---

## 二、第一步：发现宿主能力与待测目标

执行任何测试前，先运行 `capabilities --json`（或对工具本身运行 `verify --json`）：

```powershell
& $Lab capabilities --target $Target --json
& $Lab verify --json
```

`capabilities --json` 关键字段：
- `DiscoveredTargets[]`：自动发现的相对目录（`outputs/`、`artifacts/`、`bin/Release/` 及 `SONICROUTE_BENCHMARK_TARGET_DIRS`）下的 SonicRoute 候选二进制，含 `Edition`（`Full|Lite|Legacy|Generic`）、`IsNativeAotLikely`、`SupportsNativeControlLikely`、`Sha256`。
- `Capabilities[]`：`process_loopback`（Windows Build ≥ 19041）、`audio_render_endpoint`、`multi_audio_endpoints`（≥2 活动播放端点，多路转发与同步偏差必需）、`native_control_ipc`（SonicRoute 2.00+ 隔离诊断管道）、`adb_device`（已授权真机，只读检测 `127.0.0.1:5037`）、`desktop_interaction`、`headless_browser` 等。
- `Scenarios[]`：31 个已注册场景的实时前置状态：
  - `Supported`：可直接运行。
  - `RequiresFlag`：涉及窗口/前台/热键，需要加 `--allow-desktop-interaction`。
  - `Unsupported`：环境或版本不满足前置条件（运行会如实记录 `Unsupported`，绝不伪造通过）。

列出场景目录（传入 `--no-probe` 可跳过环境与目标哈希探测，秒级返回）：

```powershell
& $Lab scenarios --no-probe --json
& $Lab scenarios --suite latency --json
& $Lab scenarios --category stability --no-probe --json
& $Lab scenarios --module forwarding --json
```

---

## 三、第二步：选择测试强度与测试范围（正交组合）

`--profile` 决定强度（轮次、时长、预热、迭代次数、并发规模），`--suite`（别名 `--category`）/ `--scenario` / `--feature` / `--module` 决定范围，二者正交组合。仅运行 `run --target <exe>`（不传 `--profile` / `--mode`）时，默认采用 `Profile = standard` 与后台安全的 `performance` 套件（不会因桌面交互报错）。纯宿主/探针场景（`tool_self_overhead`、`network_transport_latency`、`android_transport_latency`）不启动被测程序，可直接省略 `--target` 执行。

| 强度 (`--profile`) | 默认用途 | 默认轮次 (run/compare) | 默认时长 / 预热 / 迭代 |
| --- | --- | --- | --- |
| `light` | 日常开发快速冒烟 | 1 / 1 | 3s / 1.5s / 5 次 |
| `standard` | 常规功能/优化验证 | 2 / 3 | 12s / 3s / 15 次 |
| `full` | 发布前深度验证 | 3 / 5 | 30s / 5s / 40 次 |
| `custom` | 配合 `--config` 或显式参数全自定义 | 自定义 | 自定义 |

### `--feature` 快捷功能组与典型专项映射

| 修改模块 / 场景意图 | 推荐参数 |
| --- | --- |
| 托盘空闲 / 启动 / 工具校准 | `--profile light --scenario idle_empty,cold_warm_startup,tool_self_overhead` |
| 自动化规则 / WMI / 调度 / 热键 | `--profile standard --feature rules,process,schedule` |
| Direct2D 界面 / 主窗 / OSD | `--profile standard --feature ui --allow-desktop-interaction` |
| 核心音频 / 音量 / 路由 | `--profile standard --feature audio` |
| 多设备转发 / 进程环回 | `--profile standard --feature forwarding` |
| Android ADB / 无线重连 | `--profile standard --feature android --device <serial>`（需真机） |
| 稳定性与泄漏回归 | `--profile custom --suite stability --duration 60 --iterations 30 --concurrency 6 --timeout 300` |
| 仅延迟专项 | `--profile standard --suite latency` |
| 综合全量 | `--profile full --suite performance,stability,latency --csv` |

运行前**务必先 `plan --json`** 核对预计耗时与桌面影响：

```powershell
& $Lab plan --target $Target --profile standard --suite performance,latency --json
```

---

## 四、第三步：执行测试、前后对比与历史基线

### 4.1 单目标测试与统一 `ExecutionOutcome` JSON

```powershell
& $Lab run --target $Target --profile light --suite performance --timeout 120 --csv --json
```

`run --json` 与 `compare --json` 返回统一的紧凑 `ExecutionOutcome` 结构（`Summary` 内嵌 `CompactReportDigest`，通常 <8 KB 并直接包含 `ReportSha256`；完整逐项 `ProcessMetricSummary` 与原始采样保留在 `run_summary.json` / `run_evidence.json` / `report.json` 磁盘文件中）：
```json
{
  "ExitCode": 0,
  "Status": "MEASURED",
  "JobId": "run_20261205_021500_a1b2c3",
  "OutputDirectory": ".../benchmarks/run_...",
  "ReportHtmlPath": ".../report.html",
  "ReportMarkdownPath": ".../report.md",
  "PrimaryJsonPath": ".../run_summary.json",
  "ReviewFilePath": ".../ai-review.json",
  "CsvFiles": [".../csv/runs_summary.csv"],
  "CompletedCount": 4,
  "FailedCount": 0,
  "UnsupportedCount": 0,
  "Summary": {
    "Schema": "BenchmarkLab.CompactDigest.v1",
    "Kind": "run",
    "ReportSha256": "...",
    "Status": "MEASURED",
    "Scenarios": [ "..." ]
  }
}
```

### 4.2 A/A 对照与双版本交替 A/B 对比

```powershell
# A/A 对照：评估本机噪声基线
& $Lab compare --aa --candidate $Target --profile standard --suite performance --rounds 3 --duration 15 --output ".\benchmarks\aa-check" --json

# 双版本 A/B 交替对比（自动奇偶轮次反转，抑制顺序漂移）
& $Lab compare --baseline ".\path\to\SonicRoute-baseline.exe" --candidate $Target `
  --profile standard --suite performance,latency `
  --rounds 3 --duration 15 --warmup 3 --timeout 180 --csv `
  --output ".\benchmarks\ab-compare" --json
```

### 4.3 历史基线管理（直接保存或从已有运行目录提升）

```powershell
# 方式 1：执行时直接保存不可变基线
& $Lab run --target ".\path\to\SonicRoute-baseline.exe" --profile standard --suite performance,latency `
  --rounds 3 --duration 15 --save-baseline "v200-std-baseline" --output ".\benchmarks\base-run" --json

# 方式 2：将已有合格单目标运行目录提升为不可变历史基线
& $Lab baseline save "v200-std-baseline" --from ".\benchmarks\base-run" --json

# 查看 / 对比 / 删除基线（delete 不存在时返回退出码 2）
& $Lab baseline list --json
& $Lab baseline show "v200-std-baseline" --json
& $Lab baseline compare "v200-std-baseline" --candidate $Target --profile standard --suite performance,latency --rounds 3 --duration 15 --output ".\benchmarks\vs-baseline" --json
& $Lab baseline delete "v200-std-baseline" --json
```

### 4.4 长时间任务的实时进度与安全取消

```powershell
# 向 stderr 输出实时 JSONL 进度（--progress jsonl 与 --progress-jsonl 等效）
& $Lab run --target $Target --config ".\examples\stability-endurance-custom.json" --progress jsonl --json

# 另一终端/代理查询实时状态
& $Lab status --json
& $Lab status --job <jobId> --json

# 跨进程安全取消（释放 Job Object 托管子进程，保留已完成部分结果，原进程退出码 130）
& $Lab cancel --job <jobId> --json
& $Lab cancel --all --json
```

---

## 五、第四步：退出码与异常处理策略

| 退出码 | 状态 | 含义与 AI 推荐动作 |
| --- | --- | --- |
| `0` | `PASS` / `MEASURED` | 测量完成或对比未检出超阈值退化；运行 `report --summary --json` 审阅证据后填写 `ai-review.json` 并 finalize。 |
| `1` | `REGRESSION_DETECTED` | 对比检出具有统计证据的退化，或 `verify` 自检失败；通过 `MetricComparisons` 与 `RoundEvidence` 定位退化项与源码根因。 |
| `2` | `INVALID_ARGUMENTS` | 参数非法、冲突（如同时传 `--mode` 与 `--profile`）、文件/基线/任务不存在或 `--output` 非空；修正参数或改用新目录。 |
| `3` | `EXECUTION_ERROR` | 启动失败、目标崩溃、负载校验未通过、超时或测量期间二进制文件被修改；检查 `ErrorMessage` 与 `RunIssues`。 |
| `4` | `INCONCLUSIVE` | 轮次不足、方差未收敛、`EvidenceInsufficient`（有效样本不足/未收到有效信号）、采样间隙超过 20%、A/A 对照或历史基线不兼容；排查噪声或前置条件并增加 `--rounds` / `--duration` 复测。 |
| `5` | `UNSUPPORTED` | 所选场景当前环境或目标版本全部不支持；检查 `Capabilities` / `MissingCapabilities`，如实记录限制，绝不伪造数据。 |
| `130` | `CANCELED` | 收到 Ctrl+C 或 `cancel --job`；已安全清理自建进程并保存部分结果，可按需仅补跑剩余场景。 |

---

## 六、第五步：高效读取证据（先紧凑摘要，再按需下钻）

### 6.1 首选紧凑 AI 摘要

摘要保留逐轮状态，大小取决于轮数与场景数量。查看历史比较时核实 `Protocol.Revision`、原始采集时间、目标文件摘要和 A/A 标志。出现混合不支持、取消、旧协议或校准失败时，不得将其解释为通过。单目标多轮的资源离散度和主延迟合并分布见 `run_summary.json` 中的 `RoundDispersion` 和 `PooledLatency`。完整校准证据见 `Environment.Calibration`、逐轮 `SamplingQuality`、`CounterReference`、`PulseAttempts` 与 `LaunchEvidence`。

```powershell
& $Lab report --input "<报告目录>" --summary --json
# 等效子命令写法：
& $Lab report summary "<报告目录>" --json
```

`CompactReportDigest`（`Schema: "BenchmarkLab.CompactDigest.v1"`）显式剔除了庞大的 `Timeseries[]`、`SamplesMs[]` 与重复样板说明，只保留 AI 决策所需的完整结构化事实：
- 顶层：`Kind`（`run|compare`）、`ReportSha256`、`ReviewStatus`、`Status`、`Profile`、`Categories`、`Rounds`、`IsAaControl`、`UsesStoredBaseline`、`PartialResult`、`SourceFilesUnchanged`、`Environment`、`DecisionReadiness`、`RegressionsSummary`、`ImprovementsSummary`、`Limitations`、`Review`。
- 每场景 `Scenarios[]`：
  - `Metrics` / `BaselineMetrics` & `CandidateMetrics`（CPU ms/s、Cycles、Private/WorkingSet/Peak/WindowMax MB、Handles/Threads/GDI/USER、IO、MonitorSelfCpu、GcTelemetry、SamplingQuality）。
  - `Latency`（`Series[]` 含 P50/P90/P95/P99/Mean/Min/Max/StdDev/JitterMs/Valid/Dropped/PacketLoss/Method/ClockDomain/ClockOffsetMs/ClockUncertaintyMs；`Stages[]` 含 MedianMs/P95Ms/P99Ms/MeanMs；`MultiOutputSyncSkewMs`、`UnmeasuredSegments`）。
  - `Stability`（操作数与成功率、Crash/Hang/Recovery、全部资源 OLS 斜率与 R²、`ShortWindowUnreliable`、`CleanExitVerified` 及 COM/订阅/MTA 退出泄漏计数、音频不连续/溢出/欠载、非 Info 异常事件 `Anomalies[]`）。
  - `MetricComparisons[]`（含 95% 区间 `RoundEvidence` 与 `DecisionLimit`）及 `ErrorMessage` / `RunIssues[]`。

### 6.2 原始产物与 CSV 明细（按需下钻）

- **只读查看完整 `report-view.json`**（零写盘）：`report read "<报告目录>"` 或 `report --input "<报告目录>" --read`（加 `--csv` 可同步导出 CSV）。
- **单目标原始文件**：`run_metadata.json`、`run_summary.json`、`run_evidence.json`、`ai-summary.json`。
- **对比原始文件**：`report.json`、`ai-summary.json`。
- **完整 CSV 导出**（加 `--csv` 或 `report --csv`）：`csv/comparison_summary.csv`、`csv/runs_summary.csv`、`csv/timeseries.csv`、`csv/latency_samples.csv`、`csv/latency_summary.csv`、`csv/latency_stages.csv`、`csv/stability_summary.csv`、`csv/stability_timeline.csv`。

快速定位瓶颈顺序：
1. **CPU**：看 `CpuTimePerSecondMs`、`UserCpuTimeMs` vs `KernelCpuTimeMs`、`TotalCpuCycles`、`GcTelemetry.AllocatedBytesPerSecond` 与 `UiDispatchesDelta` / `TimerFiresDelta`。
2. **内存与泄漏**：看 `PrivateMemoryMeanMb`、`WindowMaxWorkingSetMb`、`PrivateBytesSlopeMbPerMin` 与 `PrivateBytesSlopeR2`（注意 `ShortWindowUnreliable == true` 时短窗斜率不可直接断言泄漏），核对 `CleanExitVerified` 与 `Leaked*AtExit`。
3. **延迟**：先核对 `Method` 口径，再看 `Latency.Stages`（含 `P99Ms`）找最长段，并检查 `JitterMs`、`DroppedSampleCount`、`AudioOverflowFrames`、`AudioUnderrunCount`。

---

## 七、第六步：填写 `ai-review.json` 并封口交付

1. 从 `review-context.json` 或 `report --summary --json` 读取 `ReportSha256`。
2. 直接编辑同目录 `ai-review.json`（保留 `Schema` 与 `ReportSha256` 原值，严禁改动原始数据文件）：

```json
{
  "Schema": "BenchmarkLab.AIReview.v1",
  "ReportSha256": "<与 review-context.json / report --summary --json 完全一致>",
  "Status": "complete",
  "Author": {
    "Kind": "ai",
    "Model": "<实际使用的模型名称>"
  },
  "GeneratedUtc": "2026-12-05T02:30:00Z",
  "Summary": "用简明中文总结核心测量事实、主要差异、覆盖范围与结论边界。",
  "Findings": [
    {
      "Title": "关键发现标题",
      "Detail": "引用具体数值、轮次与测量口径说明原因与影响。",
      "ScenarioId": "audio_forwarding_latency",
      "Severity": "info",
      "EvidenceRef": "run_evidence.json#audio_forwarding_latency"
    }
  ],
  "RootCauses": [
    "结合代码路径分析可能的根因（明确区分实证与推测）"
  ],
  "OptimizationDirections": [
    "可落地的具体代码或配置优化建议"
  ],
  "RetestSuggestions": [
    "建议补充复测的场景与轮次/时长参数"
  ],
  "Limitations": [
    "明确列出未测项、环境限制、短测/单轮边界或缺少真机"
  ],
  "Recommendations": [
    "下一步行动建议"
  ]
}
```

字段校验约束：
- `GeneratedUtc`：必须为带显式 `Z` 或 `+00:00` 后缀的 UTC ISO-8601 时间戳。
- `Findings[].Severity`（可选）：仅接受 `info`、`warning`、`critical`、`improvement`。
- `Findings[].EvidenceRef`（可选）：不超过 300 字符。
- `Findings[].ScenarioId`（可选）：若填写，必须存在于本次报告的场景列表中。

3. 执行 finalize 校验并生成最终离线 `report.html`、`report.md`、`ai-summary.md`、`ai-summary.json` 与 CSV：

```powershell
& $Lab report --input "<报告目录>" --finalize --csv --json
# 或：
& $Lab report finalize "<报告目录>" --csv --json
```

- 校验失败不会破坏已有报告，修正 `ai-review.json` 后可重复 finalize；每次实质变更使用规范哈希（`CanonicalHashOptions`）追加一条不可篡改修订记录到 `ai-review-log.jsonl`，相同内容不重复追加。
- 若需定向复测异常场景，始终写入全新输出目录（例如 `.\benchmarks\retest-<scenario>-<timestamp>`），保留原目录作为历史证据。
