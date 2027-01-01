# AGENTS.md — SonicRoute BenchmarkLab 2.2 操作规范与任务入口

本页适用于 BenchmarkLab（`.NET 8 x64`）。当前版本见 [项目文件](SonicRoute.BenchmarkLab.csproj)，采样协议见 [MeasurementProtocol.cs](Core/MeasurementProtocol.cs)。分析已有结果时以报告记录的版本、协议和参数为准。

## 1. 运行与证据保护

1. **绝不干扰用户运行环境**：
   - 严禁结束、重启或修改用户正在运行的已安装/正式 SonicRoute 实例、用户 `%LocalAppData%\SonicRoute` 数据或共享 ADB 守护进程（`127.0.0.1:5037`）。
   - [SonicRouteSandbox](Scenarios/SonicRouteSandbox.cs) 设置独立 `SONICROUTE_DATA_DIRECTORY`、`SONICROUTE_INSTANCE_ID` 和 `SONICROUTE_DISABLE_DEFAULT_HOTKEYS=1`，默认开启 `SONICROUTE_CANDIDATE_METRICS`。保留 Windows Job Object 子进程清理。即使隔离数据，测试仍可能影响系统音频与设备。
   - 涉及桌面窗口、前台切换、全局热键的场景必须显式传递 `--allow-desktop-interaction`，未获授权时不得执行；目标路径拒绝 UNC 与 Win32 设备路径。
2. **绝不伪造数据或粉饰缺失**：
   - `NotRun`、`Unsupported`、`EvidenceInsufficient` / `Inconclusive`、`Failed` 必须原样保留，绝不可标记为 `PASS`。
   - 延迟测量严格区分 `DirectEndToEnd`、`InProcessTimestamp`、`OsProxy`、`CrossDeviceEstimated` 与 `Unmeasured`；缺真机、多音频端点或权限时如实记录 `Unsupported`。
3. **AI 分析与测量事实严格分离**：
   - 原始测量文件（`report.json`、`run_evidence.json`、`run_metadata.json`、`run_summary.json`）生成后**只读不可改**。
   - 可直接复算和交叉核对原始样本。不得把 A/A 对照、Light 冒烟、单目标测量或旧协议证据宣称为版本回归结论。

## 2. 按任务选择命令

下表省略可执行文件名 `SonicRoute.BenchmarkLab`。按需查看 [AI-GUIDE.md](AI-GUIDE.md) 的参数和样例。

| 目标 | 做法 |
|---|---|
| 只读已有报告 | `report --input <dir> --summary --json` 看摘要，`report read <dir>` 查完整视图。不要附加 `--csv` 或 `--format csv`，也不要只传 `report --input <dir>`，这些形式会写文件。无需重测、评审或保存基线 |
| 新测量或版本比较 | 先 `capabilities --target <exe> --json` 探测，再以实际参数 `plan --target <exe> … --json` 核对前置条件、耗时和桌面影响。用 `run` 或 `compare` 写入新目录，读取摘要和异常样本。优先按 `--feature` 或 `--scenario` 选择范围，`--profile full` 仅用于发布前或明确要求的全量测量 |
| 正式报告交付 | 根据原始证据在同目录编写 `ai-review.json`，核对 `ReportSha256` 和 `Status=complete`，再运行 `report --input <dir> --finalize --json`。需要 CSV 时才加 `--csv`。对外分享另用 `report share` 生成脱敏副本，发送须有授权 |
| 建立基线或补测 | 需要时用 `baseline save` 或 `baseline compare`。异常场景在新目录用 `--scenario <id>` 定向复测，保留原记录和不利结果 |

## 3. 退出码与 JSON 口径速查

- 所有 `--json` 输出均为字符串枚举 + UTF-8 原文（不转义中文），异常时返回 `{ "ExitCode", "ErrorType", "Error" }`；工具自检用 `verify --json`。
- 测量和比较的退出码为 `0`=PASS/MEASURED，`1`=REGRESSION_DETECTED/自检失败，`2`=参数/路径错误，`3`=执行错误，`4`=INCONCLUSIVE，`5`=UNSUPPORTED，`130`=安全取消（部分结果已保存）。读取报告返回 `0` 仅表示读取成功，结论看报告中的状态和证据。

## 4. 关键文件索引

- 完整 AI 实操指南与 JSON Schema：[AI-GUIDE.md](AI-GUIDE.md)
- 人工快速入门与可视化控制台：[README.md](README.md)
- 测量方法论、统计口径与协议规范：[TESTING.md](TESTING.md)
- 可执行配置与命令模板：[examples/commands.ps1](examples/commands.ps1)
- 隔离构建与自检脚本：[Invoke-IsolatedChecks.ps1](Invoke-IsolatedChecks.ps1)
