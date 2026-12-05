# AGENTS.md — SonicRoute BenchmarkLab 2.0 操作规范与任务入口

本文件是 AI 代理操作 `tools/SonicRoute.BenchmarkLab`（仓库内路径；亦支持独立目录运行的 SonicRoute 性能、稳定性、延迟与回归测试平台）的最高入口约束。执行任何测试任务前先读本文件，完整流程、JSON Schema 与命令模板见 [AI-GUIDE.md](AI-GUIDE.md)，统计与测量规范见 [TESTING.md](TESTING.md)。

## 1. 铁律（禁止违反）

1. **绝不干扰用户运行环境**：
   - 严禁结束、重启或修改用户正在运行的已安装/正式 SonicRoute 实例、用户 `%LocalAppData%\SonicRoute` 数据或共享 ADB 守护进程（`127.0.0.1:5037`）。
   - 所有 SonicRoute 自动化场景自动使用独立 `SONICROUTE_DATA_DIRECTORY`、`SONICROUTE_INSTANCE_ID`、`SONICROUTE_DISABLE_DEFAULT_HOTKEYS=1`、`SONICROUTE_CANDIDATE_METRICS=1`，并由 Windows Job Object 接管子进程退出清理。
   - 涉及桌面窗口、前台切换、全局热键的场景必须显式传递 `--allow-desktop-interaction`，未获授权时不得执行。
   - 目标路径只允许本机普通路径；UNC（`\\server\...`）与 Win32 设备路径（`\\.\...`、`\\?\...`）会被能力探测拒绝。
2. **绝不伪造数据或粉饰缺失**：
   - 未执行（`NotRun`）、环境不支持（`Unsupported`）、证据不足（`EvidenceInsufficient` / `Inconclusive`）、执行失败（`Failed`）必须原样保留，绝不可标记为 `PASS`。
   - 延迟测量必须区分 `DirectEndToEnd`（真实端到端）、`InProcessTimestamp`（软件内部时间戳）、`OsProxy`（系统代理指标）、`CrossDeviceEstimated`（跨设备估算，含 `±RTT/2` 误差界）与 `Unmeasured`（未测项）。
   - 缺少真机（Android ADB）、多音频端点或权限时，直接记录真实 `Unsupported` 状态与原因，不得用模拟数字替代。
3. **AI 分析与测量事实严格分离**：
   - 原始测量文件（`report.json`、`run_evidence.json`、`run_metadata.json`、`run_summary.json`）在生成后**只读不可改**。
   - AI 优先通过 `report --input <dir> --summary --json`（<10 KB 紧凑摘要）读取核心证据，必要时再按需查看原始 JSON/CSV；仅编写同目录下的 `ai-review.json`（保留 `ReportSha256`、`GeneratedUtc` 带 `Z` 或 `+00:00` 后缀），随后运行 `report --input <dir> --finalize --json` 校验并生成最终离线 `report.html`、`report.md` 与 `ai-summary.json`。
   - 不得把 `A/A 对照`、`Light 轻量冒烟`、`单目标测量` 或 `合成示例` 宣称为版本优化结论。
4. **按改动选范围，不堆叠无效全量测试**：
   - 先用 `capabilities --json` 探测环境，再用 `plan --json` 预览耗时与影响，优先执行与本次改动相关的 `--feature` / `--scenario` 或轻量/标准测试；仅在发布前或明确要求时执行 `Full`。

## 2. 标准 AI 执行闭环（6 步）

1. **发现能力**：`SonicRoute.BenchmarkLab capabilities --target <exe> --json`
2. **预览计划**：`SonicRoute.BenchmarkLab plan --target <exe> --profile <light|standard|full|custom> --suite <performance,stability,latency> --json`
3. **执行测试**：`SonicRoute.BenchmarkLab run ... --json` 或 `compare ... --json`（支持 `--feature`、`--timeout 5..86400`、`--progress jsonl` / `--progress-jsonl`、`--key=value`；纯宿主/探针场景 `tool_self_overhead`、`network_transport_latency`、`android_transport_latency` 可省略 `--target`；长任务配合 `status --job <id> --json`、`cancel --job <id> --json`）
4. **读取紧凑证据**：`SonicRoute.BenchmarkLab report --input <dir> --summary --json`（或 `report summary <dir> --json`）；需要逐样本细节时再读 `report.json` / `run_evidence.json` / `csv/*.csv` 与 `review-context.json`
5. **写入 AI 分析并封口**：填写 `ai-review.json`（`Status: "complete"`），执行 `SonicRoute.BenchmarkLab report --input <dir> --finalize --csv --json`
6. **基线沉淀与异常复测**：
   - 合格单目标目录可通过 `baseline save <name> --from <dir> --json` 提升为不可变基线，通过 `baseline compare <name> --candidate <exe> --json` 跨版本对比。
   - 若某场景失败、波动过大或 `Inconclusive`，使用 `--scenario <id>` 到全新输出目录定向复测，保留原目录作为历史证据。

## 3. JSON 约定与退出码速查

- **统一 JSON 口径**：所有 `--json` 输出均使用字符串枚举（无数字枚举）与 UTF-8 原文（不转义中文）；`run --json` 与 `compare --json` 均返回统一的 `ExecutionOutcome` 结构（含 `CompletedCount`、`FailedCount`、`UnsupportedCount`，且 `Summary` 直接内嵌紧凑 `CompactReportDigest` 与 `ReportSha256`，完整原始指标保留在 `run_summary.json` / `run_evidence.json` / `report.json` 中）；当传 `--json` 且发生参数/路径/执行/取消错误时，输出结构化错误 JSON `{ "ExitCode": ..., "ErrorType": ..., "Error": ... }`。
- **工具自检**：`SonicRoute.BenchmarkLab verify --json` 输出结构化通过/失败清单（无纯文本污染）。
- **退出码**：`0`=PASS/MEASURED，`1`=REGRESSION_DETECTED/自检失败，`2`=参数/路径/目标不存在，`3`=执行错误，`4`=INCONCLUSIVE（含 `EvidenceInsufficient` / 采样不合格 / 轮次不足），`5`=UNSUPPORTED（全部场景不支持），`130`=安全取消（部分结果已保存）。

## 4. 关键文件索引

- 完整 AI 实操指南与 JSON Schema：[AI-GUIDE.md](AI-GUIDE.md)
- 人工快速入门与可视化控制台：[README.md](README.md)
- 测量方法论、统计口径与退出码：[TESTING.md](TESTING.md)
- 可执行配置与命令模板：[examples/commands.ps1](examples/commands.ps1)
- 隔离构建与自检脚本：[Invoke-IsolatedChecks.ps1](Invoke-IsolatedChecks.ps1)
