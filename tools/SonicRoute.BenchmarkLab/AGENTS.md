# AGENTS.md — SonicRoute BenchmarkLab 2.2 操作规范与任务入口

本文件是 AI 代理操作 `tools/SonicRoute.BenchmarkLab`（`.NET 8 x64`，项目版本 `2.2.0`，采样协议 `benchmarklab-2.2-calibrated-v4`）的最高入口约束。执行任何测试任务前先读本文件；完整命令模板、JSON Schema 与参数细节见 [AI-GUIDE.md](AI-GUIDE.md)，测量协议与统计判定见 [TESTING.md](TESTING.md)。

## 1. 铁律（禁止违反）

1. **绝不干扰用户运行环境**：
   - 严禁结束、重启或修改用户正在运行的已安装/正式 SonicRoute 实例、用户 `%LocalAppData%\SonicRoute` 数据或共享 ADB 守护进程（`127.0.0.1:5037`）。
   - 所有 SonicRoute 场景自动使用独立 `SONICROUTE_DATA_DIRECTORY`、`SONICROUTE_INSTANCE_ID`、`SONICROUTE_DISABLE_DEFAULT_HOTKEYS=1`、`SONICROUTE_CANDIDATE_METRICS=1`，并由 Windows Job Object 接管子进程退出清理。
   - 涉及桌面窗口、前台切换、全局热键的场景必须显式传递 `--allow-desktop-interaction`，未获授权时不得执行；目标路径拒绝 UNC 与 Win32 设备路径。
2. **绝不伪造数据或粉饰缺失**：
   - `NotRun`、`Unsupported`、`EvidenceInsufficient` / `Inconclusive`、`Failed` 必须原样保留，绝不可标记为 `PASS`。
   - 延迟测量严格区分 `DirectEndToEnd`、`InProcessTimestamp`、`OsProxy`、`CrossDeviceEstimated` 与 `Unmeasured`；缺真机、多音频端点或权限时如实记录 `Unsupported`。
3. **AI 分析与测量事实严格分离**：
   - 原始测量文件（`report.json`、`run_evidence.json`、`run_metadata.json`、`run_summary.json`）生成后**只读不可改**。
   - 优先通过 `report --input <dir> --summary --json`（<10 KB）读取证据，仅编写同目录 `ai-review.json` 后执行 `report --input <dir> --finalize --json`；不得把 `A/A 对照`、`Light 冒烟`、`单目标测量` 或旧协议证据宣称为版本回归结论。
4. **按改动选范围**：先 `capabilities --json` 探测、再 `plan --json` 预览，优先跑相关的 `--feature` / `--scenario`，仅在发布前或明确要求时执行 `Full`。

## 2. 标准 AI 执行闭环（6 步）

1. **探测能力**：`SonicRoute.BenchmarkLab capabilities --target <exe> --json`
2. **预览计划**：`SonicRoute.BenchmarkLab plan --target <exe> --profile <light|standard|full|custom> --suite <performance,stability,latency> --json`
3. **执行测试**：`SonicRoute.BenchmarkLab run ... --json` 或 `compare ... --json`（完整参数与纯宿主探针用法见 [AI-GUIDE.md](AI-GUIDE.md)）
4. **读取摘要**：`SonicRoute.BenchmarkLab report --input <dir> --summary --json`
5. **写入评审并封口**：编写 `ai-review.json`（`Status: "complete"`），运行 `report --input <dir> --finalize --csv --json`
6. **基线沉淀与定向复测**：`baseline save` / `baseline compare` 沉淀或对比基线；异常场景用 `--scenario <id>` 到全新输出目录复测，保留原目录证据。

## 3. 退出码与 JSON 口径速查

- 所有 `--json` 输出均为字符串枚举 + UTF-8 原文（不转义中文），异常时返回 `{ "ExitCode", "ErrorType", "Error" }`；工具自检用 `verify --json`。
- 退出码：`0`=PASS/MEASURED，`1`=REGRESSION_DETECTED/自检失败，`2`=参数/路径错误，`3`=执行错误，`4`=INCONCLUSIVE，`5`=UNSUPPORTED，`130`=安全取消（部分结果已保存）。

## 4. 关键文件索引

- 完整 AI 实操指南与 JSON Schema：[AI-GUIDE.md](AI-GUIDE.md)
- 人工快速入门与可视化控制台：[README.md](README.md)
- 测量方法论、统计口径与协议规范：[TESTING.md](TESTING.md)
- 可执行配置与命令模板：[examples/commands.ps1](examples/commands.ps1)
- 隔离构建与自检脚本：[Invoke-IsolatedChecks.ps1](Invoke-IsolatedChecks.ps1)
