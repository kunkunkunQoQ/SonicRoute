# SonicRoute BenchmarkLab 2.0 常用命令模板（可按需设置环境变量后分段执行）
$ErrorActionPreference = 'Stop'

$LabRoot = Split-Path -Parent $PSScriptRoot
$LabExe  = Join-Path $LabRoot 'bin\Release\net8.0-windows\SonicRoute.BenchmarkLab.exe'
$Target  = if ($env:SONICROUTE_EXE) { $env:SONICROUTE_EXE } else { '.\path\to\SonicRoute.exe' }
$OldExe  = if ($env:SONICROUTE_BASELINE_EXE) { $env:SONICROUTE_BASELINE_EXE } else { '.\path\to\SonicRoute-baseline.exe' }

# 0. 在临时目录隔离构建工具本身（避免上层 global.json 干扰 .NET 8 SDK）
# Push-Location ([IO.Path]::GetTempPath())
# try { dotnet build (Join-Path $LabRoot 'SonicRoute.BenchmarkLab.csproj') -c Release --nologo } finally { Pop-Location }

# 1. 检测当前环境与场景支持能力（AI 入口第一步）
& $LabExe capabilities --target $Target --json

# 2. 列出全部场景（加 --no-probe 可跳过环境/目标哈希探针）
# & $LabExe scenarios --suite performance,stability,latency --no-probe --json

# 3. 预览测试计划（不启动被测程序）
# & $LabExe plan --target $Target --profile light --suite performance,stability,latency --json

# 4. 轻量日常性能测试
# & $LabExe run --target $Target --profile light --suite performance --csv --json

# 5. 全类别综合测试（性能 + 稳定性 + 延迟，输出 JSONL 实时进度到 stderr）
# & $LabExe run --target $Target --profile standard --suite performance,stability,latency --timeout 180 --csv --progress jsonl

# 6. 音频转发延迟专项、按功能组执行，或纯宿主探针（可省略 --target）
# & $LabExe run --target $Target --profile standard --suite latency --scenario audio_forwarding_latency --csv
# & $LabExe run --target $Target --profile standard --feature audio --csv --json
# & $LabExe run --scenario tool_self_overhead,network_transport_latency --json

# 7. 使用 JSON 配置文件执行（由配置文件定义 Profile 与 Suites，并用 --target 覆盖本地目标路径）
# & $LabExe run --target $Target --config (Join-Path $PSScriptRoot 'standard-all-suites.json')

# 8. 双版本 A/B 交替回归测试
# & $LabExe compare --baseline $OldExe --candidate $Target --profile standard --suite performance,latency --rounds 3 --csv --json

# 9. 保存、提升并管理历史基线
# & $LabExe run --target $OldExe --profile standard --suite performance --rounds 3 --save-baseline 'v200-std-baseline' --json
# & $LabExe baseline save 'v200-std-baseline' --from '.\benchmarks\run_xxx' --json
# & $LabExe baseline list --json
# & $LabExe baseline compare 'v200-std-baseline' --candidate $Target --profile standard --suite performance --rounds 3 --json

# 10. 查询任务状态 / 安全取消 / 工具自检
# & $LabExe status --json
# & $LabExe cancel --job <jobId> --json
# & $LabExe verify --json

# 11. 启动可视化测试控制台（人工操作界面，仅监听 127.0.0.1）
# & $LabExe ui

# 12. 输出紧凑 AI 摘要、校验 AI Review 并生成最终离线报告
# & $LabExe report summary '<报告目录>' --json
# & $LabExe report finalize '<报告目录>' --csv --json
