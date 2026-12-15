# SonicRoute BenchmarkLab 2.2

AI 优先、同时支持人工可视化操作的 **SonicRoute 综合性能、稳定性、延迟测试与版本回归平台**。位于仓库 `tools/SonicRoute.BenchmarkLab`（亦支持独立目录运行），通过自带 `Directory.Build.props` / `Directory.Build.targets` 完全独立于主应用构建配置，可统一测试 Native AOT Full/Lite、Beta、WPF、Legacy 及任意 Windows 可执行目标。

## 直接使用

双击 [开始测试.cmd](开始测试.cmd)，确认自动选中的运行版或切换版本，点击「开始测试」。快速模式默认采集 3 轮启动、空闲与 10 条规则负载。监控页直接给出资源读数、延迟、有效样本与异常，完整报告和原始证据自动保存在本机。

启动数字从创建进程前计至确认规则管道应答。首次和重复启动均使用新配置，系统文件缓存状态未知。数字转发偏移、真实会话音量回读、后台窗口消息往返分开报告。声学延迟和屏幕首帧需要额外设备。测量边界、误差和复核方法见 [TESTING.md](TESTING.md)。

原 `target_absent` 映射到相同的 `rules_scaling_10`，不会再重复加载。工具空载开销可单独选 `tool_self_overhead`，每次运行还会自动校时并核对系统计数器。2.0 原始文件仍可查阅，不能直接参与 2.1+ 的回归判定。

## 核心能力

- **正交测试体系**：测试强度（`Light` / `Standard` / `Full` / `Custom`）与测试范围（`Performance` / `Stability` / `Latency`）完全解耦，支持任意组合、功能组快捷选择（`--feature`）以及单场景/单模块专项测试（31 个已注册场景，完整兼容 1.2 全部历史场景 ID）。
- **真机与底层探针（零第三方依赖）**：
  - Win32 进程高精度指标：端点累计 CPU、CPU Cycles、私有内存、工作集、窗口峰值工作集、私有工作集、句柄、线程、GDI/USER 对象、进程 I/O 和按场景启用的每进程套接字计数。
  - SonicRoute 2.00+ 隔离诊断管道（`NativeControl` + `SONICROUTE_CANDIDATE_METRICS=1`）：真实 GC 分配率 / 托管堆 / Gen0-2 / UI 消息分发 / 音频转发 `MirrorStatus` / 退出 `ExitReceipt`（COM / 订阅 / MTA 泄漏核验）。
  - 纯 C# WASAPI 音频测试源与回采探针：自动枚举端点、隔离音频源音量真回读（`ISimpleAudioVolume`）、基于源端和目标端 WASAPI 回采标记的数字转发偏移与多输出到达偏差。
  - 纯 C# 只读 ADB / 网络探测：绝不启动或重启共享 ADB，支持 ADB RTT、抖动、失败计数和基于设备单次读数、宿主往返中点与量化分辨率的时钟偏移估算。
- **AI 优先 CLI**：`capabilities`、`scenarios`、`plan`、`run`、`compare`/`ab`、`baseline`（含 `save`/`compare`）、`status`、`cancel`、`report`（含 `summary`/`read`/`finalize`/`rebuild`）、`verify`、`ui`。全部支持 `--key=value`、子命令 `--help`、字符串枚举 UTF-8 JSON、紧凑 AI 摘要、结构化错误对象、配置文件、稳定退出码和取消时部分结果保留。
- **人工可视化控制台（本地 Studio）**：运行 `SonicRoute.BenchmarkLab ui` 启动仅监听 `127.0.0.1` 的本地控制台，共享同一套测试引擎，提供 6 大视图（测试控制台、环境与设备、实时监控、历史记录、版本与基线、结果报告），支持深浅色模式与一键复制等效 CLI 命令。
- **离线综合报告与完整 CSV**：单文件离线 `report.html`（零外部 CDN/联网）+ `report.json` + `report.md` + `ai-summary.json` + 最多 8 张规范 CSV 表 + 不可变 `ai-review.json` 评审工作流。

## 对外分享报告

```powershell
& $Lab report share "<原报告目录>" --json
& $Lab report share "<原报告目录>" --output "<新分享目录>" --json
```

省略 `--output` 只在终端预览；指定时只生成 `share-report.json`、`share-report.md`、`share-report.html`。分享版保留核心数字、测量口径和原判定，不包含硬件/账户信息、绝对路径、目标哈希、精确时间或自由备注。已有本地报告和基线原样保留；`SourceReportSha256` 仅用于识别来源证据，分享 JSON 自己的摘要另列为 `ShareJsonSha256`。

## Windows 双击启动

- 双击 `Open-BenchmarkLab.cmd`：用本机 .NET SDK 增量构建，再打开本地 Studio。不自动开始测试。关闭网页里的「退出 Studio」或在命令窗口按 Ctrl+C 可停止。
- 首页默认快速测试：确认被测版本后点「开始测试」。运行中可安全取消，结束后在监控页先看本次结果，完整报告按需打开。其他模式与设置仍保留。
- 双击 `Check-BenchmarkLab.cmd`：仅自检报告、统计和采样，不连接被测 SonicRoute、音频设备或 Android；控制台保留结果和实际退出码。
- 已安装 .NET 8 x64 SDK 时，目录名含中文或空格也可用。终端自动化可先设 `BENCHMARKLAB_NO_PAUSE=1` 跳过自检完成或启动失败时的暂停。运行入口使用 Release 的 `.exe`，而非 `dotnet <DLL>`。

## 运行环境与构建

- 工具运行时：`.NET 8 SDK / Runtime (x64)`（可测试 `.NET 10 Native AOT`、WPF、`Legacy net48` 及任意原生目标）。
- 可选浏览器验证：`Node.js 22+` 与 `Microsoft Edge`（自动探测 `Program Files (x86)`、`Program Files` 与 `EDGE_PATH`）。

```powershell
# 从 tools/SonicRoute.BenchmarkLab 目录隔离构建 Release（在临时目录执行以规避上层 global.json）
Push-Location ([IO.Path]::GetTempPath())
try {
    dotnet build "<repo-root>\tools\SonicRoute.BenchmarkLab\SonicRoute.BenchmarkLab.csproj" -c Release --nologo
}
finally {
    Pop-Location
}

# 运行隔离自检（工具测试 + Viewer 数据测试，临时目录位于 %TEMP%\SonicRoute.BenchmarkLab.Checks）
.\Invoke-IsolatedChecks.ps1 -Mode Light

# 含无头 Edge 浏览器界面验证
.\Invoke-IsolatedChecks.ps1 -Mode Full
```

## 快速入门

```powershell
$Lab    = ".\bin\Release\net8.0-windows\SonicRoute.BenchmarkLab.exe"
$Exe    = ".\path\to\SonicRoute.exe"
$OldExe = ".\path\to\SonicRoute-baseline.exe"

# 1. 启动可视化测试控制台（人工操作推荐）
& $Lab ui

# 2. 查看本机环境与场景能力矩阵（可用 --help 查看任一子命令参数）
& $Lab capabilities --target $Exe
& $Lab run --help

# 3. 预览测试计划（不启动目标）
& $Lab plan --target $Exe --profile light --suite performance,latency --json

# 4. 执行轻量性能测试（省略 --profile 时默认 standard 后台安全性能套件）
& $Lab run --target $Exe --profile light --suite performance --csv

# 5. 执行性能 + 稳定性 + 延迟组合测试
& $Lab run --target $Exe --profile standard --suite performance,stability,latency --csv

# 6. 单场景、功能组或纯宿主探针（tool_self_overhead / network_transport_latency / android_transport_latency 可省略 --target）
& $Lab run --target $Exe --profile standard --suite latency --scenario audio_forwarding_latency --csv
& $Lab run --target $Exe --profile standard --feature audio --timeout 180 --csv
& $Lab run --scenario tool_self_overhead,network_transport_latency --json

# 7. 使用 JSON 配置文件执行（由配置文件自身指定 Profile 与 Suites）
& $Lab run --target $Exe --config .\examples\standard-all-suites.json

# 8. 双版本 A/B 回归对比与历史基线
& $Lab compare --baseline $OldExe --candidate $Exe --profile standard --suite performance,latency --rounds 3 --csv
& $Lab baseline save "v200-baseline" --from ".\benchmarks\run_xxx" --json
& $Lab baseline compare "v200-baseline" --candidate $Exe --profile standard --suite performance --rounds 3 --json

# 9. 查询进度 / 安全取消
& $Lab status
& $Lab cancel --job <jobId>

# 10. 输出紧凑 AI 摘要、校验 AI Review 并生成最终离线报告
& $Lab report summary "<报告目录>" --json
& $Lab report finalize "<报告目录>" --csv --json
```

## 目录结构

```text
tools/SonicRoute.BenchmarkLab/
├── AGENTS.md                   # AI 代理入口规范与铁律
├── AI-GUIDE.md                 # AI 代理完整实操手册与 JSON Schema
├── README.md                   # 人工使用与快速入门
├── TESTING.md                  # 测量方法、延迟口径、统计规则与退出码
├── Directory.Build.props       # 独立 MSBuild 边界（隔绝主仓库产品版本/输出重定向）
├── Directory.Build.targets     # 独立 MSBuild 边界（隔绝主仓库产品校验目标）
├── Invoke-IsolatedChecks.ps1   # 隔离构建、自检与浏览器验证脚本
├── SonicRoute.BenchmarkLab.csproj
├── Program.cs                  # AI 优先 CLI 入口
├── Core/                       # 指标模型、监控器、能力检测、任务与取消管理
├── Engine/                     # CLI 与 GUI 共享测试调度执行引擎
├── Helpers/                    # 纯 C# WASAPI / Android ADB / NativeControl 探针
├── Scenarios/                  # 31 个性能、稳定性、延迟场景与隔离沙箱
├── Comparison/                 # A/B 交替执行器、统计回归评估、t/Welch 区间
├── Storage/                    # 基线存储 (Schema v5) 与历史报告目录索引
├── Reporting/                  # HTML / JSON / Markdown / CSV / AI Review 发布器
├── Server/                     # 本地 127.0.0.1 Studio 可视化控制台 HTTP+SSE 服务
├── Viewer/                     # 离线报告 & 6 视图 Studio 前端资源
├── Verification/               # 自检套件与无头 Edge 浏览器检查
└── examples/                   # 可直接适配运行的 JSON 配置与 PowerShell 示例
```
