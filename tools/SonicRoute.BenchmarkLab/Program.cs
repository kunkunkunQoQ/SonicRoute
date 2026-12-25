using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Engine;
using SonicRoute.BenchmarkLab.Reporting;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Server;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.FirstOrDefault() == "__worker")
            return await Verification.SelfVerification.RunWorkerAsync(args.Skip(1).ToArray()).ConfigureAwait(false);

        if (args.Length == 0)
        {
            PrintHelp();
            return 0;
        }
        if (IsHelpFlag(args[0]) || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            if (args[0].Equals("help", StringComparison.OrdinalIgnoreCase) && args.Length >= 2 && !args[1].StartsWith('-'))
                PrintCommandHelp(args[1].ToLowerInvariant());
            else
                PrintHelp();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        var remainingArgs = args.Skip(1).ToArray();
        bool wantsJson = WantsJsonOutput(remainingArgs);

        if (HasTopLevelHelp(remainingArgs))
        {
            PrintCommandHelp(command);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;

        try
        {
            return command switch
            {
                "capabilities" => await ExecuteCapabilitiesAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "scenarios" => await ExecuteScenariosAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "plan" => await ExecutePlanAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "run" => await ExecuteRunCommandAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "compare" or "ab" => await ExecuteCompareCommandAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "baseline" => await ExecuteBaselineAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                "status" => ExecuteStatus(remainingArgs),
                "cancel" => ExecuteCancel(remainingArgs),
                "report" => ExecuteReport(remainingArgs),
                "verify" or "selftest" => await ExecuteVerifyAsync(remainingArgs).ConfigureAwait(false),
                "ui" or "studio" or "gui" => await ExecuteStudioAsync(remainingArgs, cancellation.Token).ConfigureAwait(false),
                _ => ShowUnknownCommand(command, wantsJson)
            };
        }
        catch (OperationCanceledException)
        {
            const string msg = "Canceled; owned test processes are being released.";
            if (wantsJson) WriteJsonError(130, "Canceled", msg);
            else Console.Error.WriteLine(msg);
            return 130;
        }
        catch (ArgumentException ex)
        {
            if (wantsJson) WriteJsonError(2, "ArgumentError", ex.Message);
            else Console.Error.WriteLine($"[Argument Error] {ex.Message}");
            return 2;
        }
        catch (FileNotFoundException ex)
        {
            if (wantsJson) WriteJsonError(2, "FileNotFound", ex.Message);
            else Console.Error.WriteLine($"[File Not Found] {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            if (wantsJson) WriteJsonError(3, ex.GetType().Name, ex.Message);
            else Console.Error.WriteLine($"[Execution Error] {ex.Message}\n{ex.StackTrace}");
            return 3;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static bool IsHelpFlag(string arg) =>
        arg.Equals("--help", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("-h", StringComparison.OrdinalIgnoreCase)
        || arg == "/?";

    private static bool HasTopLevelHelp(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--args", StringComparison.OrdinalIgnoreCase))
            {
                i++; // skip value passed to target executable
                continue;
            }
            if (a.StartsWith("--args=", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsHelpFlag(a)) return true;
            if (i == 0 && a.Equals("help", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool WantsJsonOutput(string[] args)
    {
        bool wantsJson = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith('-')) continue;
            string option = a.TrimStart('-');
            if (option.Equals("args", StringComparison.OrdinalIgnoreCase)) { i++; continue; }

            int equals = option.IndexOf('=');
            if (equals < 0)
            {
                if (option.Equals("json", StringComparison.OrdinalIgnoreCase)) wantsJson = true;
            }
            else if (option.AsSpan(0, equals).Equals("json", StringComparison.OrdinalIgnoreCase)
                && TryParseFlagValue(option[(equals + 1)..], out bool enabled))
            {
                wantsJson = enabled;
            }
        }
        return wantsJson;
    }

    private static bool TryParseFlagValue(string value, out bool enabled)
    {
        enabled = value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1"
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
        return enabled || value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0"
            || value.Equals("no", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteJsonError(int exitCode, string errorType, string message)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ExitCode = exitCode,
            ErrorType = errorType,
            Error = message
        }, BenchmarkJson.DefaultOptions));
    }

    private static int ShowUnknownCommand(string command, bool wantsJson)
    {
        string msg = $"Unknown command: '{command}'. Use 'help' or '--help' for usage.";
        if (wantsJson) WriteJsonError(2, "UnknownCommand", msg);
        else Console.Error.WriteLine(msg);
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine(@"================================================================================");
        Console.WriteLine(@"  SonicRoute BenchmarkLab 2.1 - AI 优先 & 可视化综合测试与回归平台");
        Console.WriteLine(@"================================================================================");
        Console.WriteLine(@"用法: SonicRoute.BenchmarkLab <command> [options]");
        Console.WriteLine(@"      SonicRoute.BenchmarkLab <command> --help   查看单个子命令详细参数");
        Console.WriteLine();
        Console.WriteLine(@"核心命令:");
        Console.WriteLine(@"  capabilities    检测宿主环境、音频端点、ADB/Android 设备及场景支持能力");
        Console.WriteLine(@"  scenarios       列出所有已注册场景、类别、方法论、参数与前置条件");
        Console.WriteLine(@"  plan            预览测试计划、预计耗时、桌面影响与环境支持状态（不启动目标）");
        Console.WriteLine(@"  run             执行单目标性能/稳定性/延迟测试（支持保存基线与部分结果保留）");
        Console.WriteLine(@"  compare, ab     执行 A/A、A/B 或历史基线对比测试与统计回归分析");
        Console.WriteLine(@"  baseline        管理历史基线 (list | show <name> | save <name> --from <dir> | compare <name> | delete <name>)");
        Console.WriteLine(@"  status          查询运行中或历史测试任务状态、进度及阶段 [--job <id>] [--all] [--json]");
        Console.WriteLine(@"  cancel          安全取消运行中的测试任务 (--job <id> | --all) [--json]");
        Console.WriteLine(@"  report          生成/读取/摘要/封口报告 (summary|read|finalize|rebuild <dir> 或 --input <dir>)");
        Console.WriteLine(@"  verify          验证工具计算、协议、延迟统计、沙箱清理与原生进程生命周期 [--json]");
        Console.WriteLine(@"  ui, studio      启动本地可视化测试控制台与报告工作台 (仅监听 127.0.0.1)");
        Console.WriteLine();
        Console.WriteLine(@"统一测试维度（范围与强度正交组合，均支持 --key value 与 --key=value）:");
        Console.WriteLine(@"  --profile <light|standard|full|custom>     测试强度（默认 standard，后台安全）");
        Console.WriteLine(@"  --suite / --category <performance,stability,latency|all>");
        Console.WriteLine(@"                                             测试范围（逗号组合，亦兼容 quick/standard/endurance/automation）");
        Console.WriteLine(@"  --scenario <id[,id...]>                    指定单个或多个子场景 ID");
        Console.WriteLine(@"  --feature <name[,name...]>                 按功能组快捷选场景（audio, forwarding, ui, rules, android 等）");
        Console.WriteLine(@"  --module <all|general|ui|audio|automation|hotkey|forwarding|android|network|self>");
        Console.WriteLine(@"  --config <benchmark.json>                  从 JSON 配置文件加载完整测试定义");
        Console.WriteLine(@"  --mode <targeted|light|full>               兼容旧版 1.2 模式（不可与 --profile 同时使用）");
        Console.WriteLine();
        Console.WriteLine(@"目标与环境参数:");
        Console.WriteLine(@"  --target <exe>                             单目标测试可执行文件路径");
        Console.WriteLine(@"  --baseline <exe|name>  --candidate <exe>   对比基线（文件或历史基线名）与候选版本");
        Console.WriteLine(@"  --aa                                       A/A 同版本对照（使用 --candidate 作为双侧）");
        Console.WriteLine(@"  --save-baseline <name>  --output <dir>     保存不可变基线名称 / 指定全新输出目录");
        Console.WriteLine(@"  --device <adb-serial>   --host <ip[:port]> 指定 Android 设备或网络探测目标");
        Console.WriteLine(@"  --args <text>           --workspace <dir>  通用目标附加参数 / 显式工作区根目录");
        Console.WriteLine();
        Console.WriteLine(@"细粒度控制与门限参数:");
        Console.WriteLine(@"  --rounds <n>  --duration <sec>  --warmup <sec>  --interval <20..1000ms>  --timeout <5..86400s>");
        Console.WriteLine(@"  --iterations <n>  --concurrency <n>  --load-scale <n>  --rule-count <n>");
        Console.WriteLine(@"  --threshold-cpu <%>  --threshold-mem <%>  --threshold-latency <%>  --baseline-max-age-days <days>");
        Console.WriteLine();
        Console.WriteLine(@"输出与交互开关:");
        Console.WriteLine(@"  --allow-desktop-interaction                显式授权窗口/前台/热键类桌面交互场景");
        Console.WriteLine(@"  --csv                                      导出完整 CSV 数据集（runs/timeseries/latency/stability）");
        Console.WriteLine(@"  --progress-jsonl | --progress jsonl        向 stderr 输出实时 JSONL 进度事件");
        Console.WriteLine(@"  --no-probe                                 在 scenarios / plan 中跳过目标与环境探针");
        Console.WriteLine(@"  --json  --quiet (-q)                       结构化 JSON 输出（字符串枚举，UTF-8 不转义）/ 静默模式");
        Console.WriteLine();
        Console.WriteLine(@"退出码: 0=PASS/完成  1=REGRESSION/自检失败  2=参数/路径错误  3=执行失败  4=不确定  5=不支持  130=安全取消");
    }

    private static void PrintCommandHelp(string command)
    {
        switch (command)
        {
            case "capabilities":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab capabilities [--target <exe>] [--workspace <dir>] [--allow-desktop-interaction] [--json]");
                Console.WriteLine(@"说明: 探测宿主 CPU/OS、WASAPI 音频端点、只读 ADB 设备、本地 Edge、已发现目标与 31 个场景前置状态。");
                break;
            case "scenarios":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab scenarios [--suite|--category <spec>] [--module <mod>] [--target <exe>] [--workspace <dir>] [--allow-desktop-interaction] [--no-probe] [--json]");
                Console.WriteLine(@"说明: 列出注册场景及参数规范。传入 --no-probe 可跳过环境/目标探针直接返回目录。");
                break;
            case "plan":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab plan [--target <exe> | --baseline <exe|name> --candidate <exe> | --aa --candidate <exe>]");
                Console.WriteLine(@"      [--profile <light|standard|full|custom>] [--suite|--category <spec>] [--scenario <ids>] [--feature <names>]");
                Console.WriteLine(@"      [--module <mod>] [--config <file>] [--rounds <n>] [--duration <sec>] [--warmup <sec>] [--interval <ms>]");
                Console.WriteLine(@"      [--timeout <sec>] [--iterations <n>] [--concurrency <n>] [--load-scale <n>] [--rule-count <n>]");
                Console.WriteLine(@"      [--allow-desktop-interaction] [--no-probe] [--workspace <dir>] [--json]");
                Console.WriteLine(@"说明: 预览测试执行序列、预计耗时与场景支持矩阵，绝不启动被测目标。");
                break;
            case "run":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab run [--target <exe>] [options]");
                Console.WriteLine(@"选项: [--profile <light|standard|full|custom>] [--suite|--category <performance,stability,latency|all>]");
                Console.WriteLine(@"      [--scenario <ids>] [--feature <names>] [--module <mod>] [--config <file>] [--mode <targeted|light|full>]");
                Console.WriteLine(@"      [--rounds <n>] [--duration <sec>] [--warmup <sec>] [--interval <20..1000>] [--timeout <5..86400>]");
                Console.WriteLine(@"      [--iterations <n>] [--concurrency <n>] [--load-scale <n>] [--rule-count <n>]");
                Console.WriteLine(@"      [--device <serial>] [--host <ip[:port]>] [--args <text>] [--workspace <dir>]");
                Console.WriteLine(@"      [--save-baseline <name>] [--output <fresh-dir>] [--allow-desktop-interaction]");
                Console.WriteLine(@"      [--csv] [--progress-jsonl | --progress jsonl] [--json] [--quiet|-q]");
                Console.WriteLine(@"说明: 仅传 --target 时默认使用 profile=standard 与后台安全的 performance 套件；纯宿主/探针场景（tool_self_overhead、network_transport_latency、android_transport_latency）可省略 --target。");
                break;
            case "compare":
            case "ab":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab compare (--baseline <exe|name> | --aa) --candidate <exe> [options]");
                Console.WriteLine(@"选项: [--profile <light|standard|full|custom>] [--suite|--category <performance,stability,latency|all>]");
                Console.WriteLine(@"      [--scenario <ids>] [--feature <names>] [--module <mod>] [--config <file>] [--mode <targeted|light|full>]");
                Console.WriteLine(@"      [--rounds <n>] [--duration <sec>] [--warmup <sec>] [--interval <20..1000>] [--timeout <5..86400>]");
                Console.WriteLine(@"      [--iterations <n>] [--concurrency <n>] [--load-scale <n>] [--rule-count <n>]");
                Console.WriteLine(@"      [--threshold-cpu <%>] [--threshold-mem <%>] [--threshold-latency <%>] [--baseline-max-age-days <days>]");
                Console.WriteLine(@"      [--device <serial>] [--host <ip[:port]>] [--args <text>] [--workspace <dir>]");
                Console.WriteLine(@"      [--output <fresh-dir>] [--allow-desktop-interaction] [--csv] [--progress-jsonl | --progress jsonl] [--json] [--quiet|-q]");
                Console.WriteLine(@"说明: 执行交替 A/B、A/A 对照或历史基线对比，输出统一 ExecutionOutcome JSON 与离线报告。");
                break;
            case "baseline":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab baseline <subcommand> [options]");
                Console.WriteLine(@"子命令:");
                Console.WriteLine(@"  baseline list [--json]                             列出所有已存不可变基线");
                Console.WriteLine(@"  baseline show <name> [--json]                      查看指定基线详情");
                Console.WriteLine(@"  baseline save <name> --from <runDir> [--json]      将已有单目标运行目录提升为不可变历史基线");
                Console.WriteLine(@"  baseline compare <name> --candidate <exe> [...]    使用该历史基线对比候选版本（等同 compare --baseline <name>）");
                Console.WriteLine(@"  baseline delete <name> [--json]                    删除历史基线（不存在时退出码为 2）");
                break;
            case "status":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab status [--job <jobId>] [--all] [--json]");
                Console.WriteLine(@"说明: 查询运行中或历史任务状态、实时指标与进度。");
                break;
            case "cancel":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab cancel (--job <jobId> | --all) [--json]");
                Console.WriteLine(@"说明: 向正在运行的任务发送跨进程安全取消信号，清理自建进程并保留部分结果。");
                break;
            case "report":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab report --input <dir> [--summary | --read | --finalize] [--csv] [--format csv] [--json]");
                Console.WriteLine(@"      SonicRoute.BenchmarkLab report <summary|read|finalize|rebuild|share> <dir> [--csv] [--json]");
                Console.WriteLine(@"      SonicRoute.BenchmarkLab report share <dir> [--output <fresh-dir>] [--json]");
                Console.WriteLine(@"模式说明:");
                Console.WriteLine(@"  --summary / summary   输出紧凑 AI 摘要（去除 Timeseries/SamplesMs/样板注释，保留关键指标、延迟分段、稳定性斜率与 ReportSha256）");
                Console.WriteLine(@"  --read    / read      只读输出 report-view.json（不写盘；可附加 --csv 导出 CSV）");
                Console.WriteLine(@"  --finalize / finalize 校验 ai-review.json（Status=complete）并生成最终离线 report.html/report.md/ai-summary.json");
                Console.WriteLine(@"  (默认)    / rebuild   重建离线报告、review-context.json 与待填 ai-review.json");
                break;
            case "verify":
            case "selftest":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab verify [--feature <list>] [--target <exe>] [--output <fresh-dir>] [--json]");
                Console.WriteLine(@"支持 --feature: " + string.Join(", ", Verification.SelfVerification.Features));
                Console.WriteLine(@"说明: 运行工具自身指标计算、统计区间、延迟、稳定性、报告不可变性、沙箱与进程生命周期自检。");
                break;
            case "ui":
            case "studio":
            case "gui":
                Console.WriteLine(@"用法: SonicRoute.BenchmarkLab ui [--port <0..65535>] [--no-open] [--workspace <dir>]");
                Console.WriteLine(@"说明: 启动仅监听 127.0.0.1 的本地可视化测试控制台（--port 0 为自动分配端口）。");
                break;
            default:
                PrintHelp();
                break;
        }
    }

    private static async Task<int> ExecuteCapabilitiesAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        var report = await CapabilityDetector.DetectAsync(
            opts.GetValueOrDefault("target"),
            opts.GetValueOrDefault("workspace"),
            opts.ContainsKey("allow-desktop-interaction"),
            token).ConfigureAwait(false);

        if (opts.ContainsKey("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(report, BenchmarkJson.DefaultOptions));
            return 0;
        }

        Console.WriteLine($"BenchmarkLab {report.ToolVersion} Capabilities ({report.Environment.MachineName})");
        Console.WriteLine($"OS: {report.Environment.OperatingSystem} (Build {report.Environment.OsBuild}) | CPU: {report.Environment.CpuModel} ({report.Environment.LogicalProcessorCount} cores) | RAM: {report.Environment.TotalPhysicalMemoryMb} MB");
        if (report.Target != null)
            Console.WriteLine($"Target: {report.Target.FileName} v{report.Target.Version} [{report.Target.Edition}] Exists={report.Target.Exists} NativeAot={report.Target.IsNativeAotLikely} ControlIPC={report.Target.SupportsNativeControlLikely}");
        Console.WriteLine();
        Console.WriteLine("Capabilities:");
        foreach (var cap in report.Capabilities)
            Console.WriteLine($"  [{(cap.Available ? "OK" : "--")}] {cap.Id,-24} {cap.Name} — {cap.Details}");
        Console.WriteLine();
        Console.WriteLine($"Audio Endpoints: {report.AudioEndpoints.Count(e => e.Flow == "Render")} Render, {report.AudioEndpoints.Count(e => e.Flow == "Capture")} Capture");
        Console.WriteLine($"ADB Devices: {report.Android.Devices.Count} (Authorized: {report.Android.Devices.Count(d => d.IsAuthorized)})");
        Console.WriteLine($"Discovered Workspace Targets: {report.DiscoveredTargets.Count}");
        foreach (var t in report.DiscoveredTargets.Take(8))
            Console.WriteLine($"  - {t.Label}: {t.Path}");
        return 0;
    }

    private static async Task<int> ExecuteScenariosAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        var all = ScenarioRegistry.GetAll().AsEnumerable();

        if (opts.ContainsKey("suite") && opts.ContainsKey("category"))
            throw new ArgumentException("Use either --suite or --category, not both.");

        if (opts.TryGetValue("suite", out var suiteSpec) || opts.TryGetValue("category", out suiteSpec))
        {
            if (ScenarioRegistry.IsCategorySuiteSpec(suiteSpec!))
            {
                var cats = ScenarioRegistry.ParseCategorySuiteSpec(suiteSpec!);
                all = all.Where(s => cats.Contains(s.Category));
            }
            else
            {
                var suiteScenarios = ScenarioRegistry.GetScenariosForSuite(
                    suiteSpec!,
                    BenchmarkModule.All,
                    TestProfile.Full,
                    includeDesktop: true,
                    includeExternalHardware: true);
                var suiteIds = suiteScenarios.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                all = all.Where(s => suiteIds.Contains(s.Id));
            }
        }
        if (opts.TryGetValue("module", out var mod))
        {
            if (!Enum.TryParse<BenchmarkModule>(mod, true, out var parsedMod) || !Enum.IsDefined(parsedMod))
                throw new ArgumentException($"Unknown module '{mod}'. Supported: {string.Join(", ", Enum.GetNames<BenchmarkModule>().Select(n => n.ToLowerInvariant()))}.");
            if (parsedMod != BenchmarkModule.All)
                all = all.Where(s => s.Module == parsedMod);
        }

        var list = all.ToList();
        bool noProbe = opts.ContainsKey("no-probe");
        CapabilityReport? caps = !noProbe && (opts.ContainsKey("target") || opts.ContainsKey("json"))
            ? await CapabilityDetector.DetectAsync(
                opts.GetValueOrDefault("target"),
                opts.GetValueOrDefault("workspace"),
                allowDesktopInteraction: opts.ContainsKey("allow-desktop-interaction"),
                token: token).ConfigureAwait(false)
            : null;

        if (opts.ContainsKey("json"))
        {
            var payload = list.Select(s => new
            {
                s.Id, s.Name, s.Description,
                Category = s.Category.ToString(),
                Module = s.Module.ToString(),
                DesktopImpact = s.DesktopImpact.ToString(),
                Methodology = s.Methodology.ToString(),
                s.RequiredCapabilities, s.Tags, s.Parameters,
                DefaultDurations = new
                {
                    Light = s.GetDurationSeconds(BenchmarkTier.Quick),
                    Standard = s.GetDurationSeconds(BenchmarkTier.Standard),
                    Full = s.GetDurationSeconds(BenchmarkTier.Endurance)
                },
                Precondition = caps != null ? CapabilityDetector.EvaluateScenario(s, caps, opts.ContainsKey("allow-desktop-interaction")) : null
            });
            Console.WriteLine(JsonSerializer.Serialize(payload, BenchmarkJson.DefaultOptions));
            return 0;
        }

        Console.WriteLine($"Registered BenchmarkLab 2.1 scenarios ({list.Count} total):");
        Console.WriteLine();
        Console.WriteLine($"{"ID",-30} {"Category",-12} {"Module",-11} {"Method",-20} {"Name"}");
        Console.WriteLine(new string('-', 110));
        foreach (var s in list)
        {
            Console.WriteLine($"{s.Id,-30} {s.Category,-12} {s.Module,-11} {s.Methodology,-20} {s.Name}");
            Console.WriteLine($"  └ {s.Description}");
            if (s.RequiredCapabilities.Count > 0)
                Console.WriteLine($"    Requires: {string.Join(", ", s.RequiredCapabilities)}");
        }
        return 0;
    }

    private static async Task<int> ExecutePlanAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        NormalizeScopeAliasesAndValidateMode(opts, isCompare: opts.ContainsKey("candidate") || opts.ContainsKey("baseline") || opts.ContainsKey("aa"));
        var cfg = BuildConfigFromOptions(opts, defaultCommand: (opts.ContainsKey("candidate") || opts.ContainsKey("baseline") || opts.ContainsKey("aa")) ? "compare" : "run");
        var plan = await BenchmarkExecutionService.BuildPlanAsync(
            cfg,
            detectCapabilities: !opts.ContainsKey("no-probe"),
            token: token,
            workspaceRoot: opts.GetValueOrDefault("workspace")).ConfigureAwait(false);

        if (opts.ContainsKey("json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(plan, BenchmarkJson.DefaultOptions));
            return 0;
        }

        Console.WriteLine($"BenchmarkLab 2.1 Plan: mode={plan.Mode}, profile={plan.Profile}, categories=[{string.Join(",", plan.Categories)}], rounds={plan.Rounds}, launches={plan.TargetLaunchCount}");
        Console.WriteLine($"Estimated: measure {plan.MeasurementSeconds:F1}s + warmup {plan.WarmupSeconds:F1}s + cooldown {plan.CooldownSeconds:F1}s = {plan.PlannedSecondsExcludingStartupReadinessAndWorkloadOverruns:F1}s");
        foreach (var p in plan.Preconditions)
            Console.WriteLine($"  [{p.Status,-12}] {p.ScenarioId,-28} ({p.Category}) — {p.Reason}");
        foreach (var run in plan.Runs)
            Console.WriteLine($"{run.Order,3}. round {run.Round} {run.Side,-9} [{run.Category,-11}] {run.ScenarioId}: warmup {run.WarmupSeconds:F1}s, measure {run.DurationSeconds:F1}s");
        foreach (string warning in plan.Warnings) Console.WriteLine("Note: " + warning);
        return 0;
    }

    private static async Task<int> ExecuteRunCommandAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        NormalizeScopeAliasesAndValidateMode(opts, isCompare: false);
        var cfg = BuildConfigFromOptions(opts, defaultCommand: "run");
        bool jsonOnly = opts.ContainsKey("json");
        bool quiet = opts.ContainsKey("quiet") || opts.ContainsKey("q");
        bool progressJsonl = ResolveProgressJsonl(opts);

        Action<string>? logger = jsonOnly || quiet ? null : Console.WriteLine;
        var outcome = await BenchmarkExecutionService.ExecuteRunAsync(
            cfg,
            logger,
            progressJsonl,
            token,
            workspaceRoot: opts.GetValueOrDefault("workspace")).ConfigureAwait(false);

        EnsureOutcomeSummaryPopulated(outcome);

        if (jsonOnly)
            Console.WriteLine(JsonSerializer.Serialize(outcome, BenchmarkJson.DefaultOptions));
        else if (!quiet)
        {
            Console.WriteLine($"JobId:  {outcome.JobId}");
            Console.WriteLine($"Status: {outcome.Status} (exit={outcome.ExitCode})");
            Console.WriteLine($"Report: {outcome.ReportHtmlPath}");
            Console.WriteLine($"JSON:   {outcome.PrimaryJsonPath}");
            Console.WriteLine($"Review: {outcome.ReviewFilePath}");
        }
        return outcome.ExitCode;
    }

    private static async Task<int> ExecuteCompareCommandAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        NormalizeScopeAliasesAndValidateMode(opts, isCompare: true);
        var cfg = BuildConfigFromOptions(opts, defaultCommand: "compare");
        bool jsonOnly = opts.ContainsKey("json");
        bool quiet = opts.ContainsKey("quiet") || opts.ContainsKey("q");
        bool progressJsonl = ResolveProgressJsonl(opts);

        Action<string>? logger = jsonOnly || quiet ? null : Console.WriteLine;
        var outcome = await BenchmarkExecutionService.ExecuteCompareAsync(
            cfg,
            logger,
            progressJsonl,
            token,
            workspaceRoot: opts.GetValueOrDefault("workspace")).ConfigureAwait(false);

        EnsureOutcomeSummaryPopulated(outcome);

        if (jsonOnly)
            Console.WriteLine(JsonSerializer.Serialize(outcome, BenchmarkJson.DefaultOptions));
        else if (!quiet)
        {
            Console.WriteLine();
            Console.WriteLine(outcome.AiSummaryMarkdown ?? $"Status: {outcome.Status}\nReport: {outcome.ReportHtmlPath}");
        }
        return outcome.ExitCode;
    }

    private static void EnsureOutcomeSummaryPopulated(ExecutionOutcome outcome)
    {
        if (outcome.Summary != null) return;

        if (!string.IsNullOrWhiteSpace(outcome.AiSummaryJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(outcome.AiSummaryJson);
                outcome.Summary = doc.RootElement.Clone();
                return;
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(outcome.OutputDirectory))
        {
            string summaryFile = Path.Combine(outcome.OutputDirectory, "ai-summary.json");
            if (File.Exists(summaryFile))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(summaryFile, Encoding.UTF8));
                    outcome.Summary = doc.RootElement.Clone();
                }
                catch { }
            }
        }
    }

    private static async Task<int> ExecuteBaselineAsync(string[] args, CancellationToken token)
    {
        if (args.Length == 0)
        {
            PrintCommandHelp("baseline");
            return 0;
        }

        string sub = args[0].ToLowerInvariant();
        var subArgs = args.Skip(1).ToArray();
        bool json = WantsJsonOutput(subArgs);

        if (sub == "list")
        {
            var opts = ParseBaselineOptions(subArgs, allowPositionalCount: 0);
            json = opts.ContainsKey("json");
            var baselines = BaselineStore.ListAll();
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(baselines, BenchmarkJson.DefaultOptions));
                return 0;
            }
            Console.WriteLine($"Found {baselines.Count} stored baseline(s):");
            foreach (var b in baselines)
                Console.WriteLine($"  - '{b.Name}' (Target: {Path.GetFileName(b.TargetPath)} v{b.Version}, Schema: v{b.SchemaVersion}, Saved: {b.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC, Scenarios: {b.Scenarios.Count})");
            return 0;
        }

        if (sub == "show")
        {
            var (opts, positional) = ParseBaselineOptionsWithPositionals(subArgs, maxPositionals: 1);
            json = opts.ContainsKey("json");
            string name = positional.ElementAtOrDefault(0) ?? opts.GetValueOrDefault("name")
                ?? throw new ArgumentException("baseline show requires <name>.");
            var b = BaselineStore.Load(name);
            if (b == null)
            {
                string msg = $"Baseline '{name}' not found.";
                if (json) WriteJsonError(2, "NotFound", msg);
                else Console.Error.WriteLine(msg);
                return 2;
            }
            Console.WriteLine(JsonSerializer.Serialize(b, BenchmarkJson.DefaultOptions));
            return 0;
        }

        if (sub == "delete")
        {
            var (opts, positional) = ParseBaselineOptionsWithPositionals(subArgs, maxPositionals: 1);
            json = opts.ContainsKey("json");
            string name = positional.ElementAtOrDefault(0) ?? opts.GetValueOrDefault("name")
                ?? throw new ArgumentException("baseline delete requires <name>.");
            bool deleted = BaselineStore.Delete(name);
            if (json)
            {
                if (deleted)
                    Console.WriteLine(JsonSerializer.Serialize(new { Name = name, Deleted = true }, BenchmarkJson.DefaultOptions));
                else
                    Console.WriteLine(JsonSerializer.Serialize(new { Name = name, Deleted = false, ExitCode = 2, ErrorType = "NotFound", Error = $"Baseline '{name}' not found." }, BenchmarkJson.DefaultOptions));
            }
            else
            {
                if (deleted) Console.WriteLine($"Deleted baseline '{name}'.");
                else Console.Error.WriteLine($"Baseline '{name}' not found.");
            }
            return deleted ? 0 : 2;
        }

        if (sub == "save")
        {
            var (opts, positional) = ParseBaselineOptionsWithPositionals(subArgs, maxPositionals: 1);
            json = opts.ContainsKey("json");
            string name = positional.ElementAtOrDefault(0) ?? opts.GetValueOrDefault("name")
                ?? throw new ArgumentException("baseline save requires <name> --from <runDir>.");
            string fromDir = opts.GetValueOrDefault("from") ?? opts.GetValueOrDefault("input")
                ?? throw new ArgumentException("baseline save requires --from <runDir>.");

            var saved = PromoteRunDirectoryToBaseline(name, fromDir);
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    saved.Name,
                    saved.SavedUtc,
                    saved.TargetPath,
                    saved.Version,
                    saved.ExeSha256,
                    saved.SchemaVersion,
                    ScenariosCount = saved.Scenarios.Count,
                    SourceDirectory = Path.GetFullPath(fromDir)
                }, BenchmarkJson.DefaultOptions));
            }
            else
            {
                Console.WriteLine($"Saved immutable baseline '{saved.Name}' from '{Path.GetFullPath(fromDir)}' ({saved.Scenarios.Count} scenario(s)).");
            }
            return 0;
        }

        if (sub == "compare")
        {
            if (subArgs.Length == 0 || subArgs[0].StartsWith('-'))
                throw new ArgumentException("baseline compare requires <name> followed by --candidate <exe> [compare options].");
            string baselineName = subArgs[0];
            var rest = subArgs.Skip(1).ToArray();
            if (rest.Any(a => a.Equals("--baseline", StringComparison.OrdinalIgnoreCase) || a.StartsWith("--baseline=", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Do not pass --baseline when using 'baseline compare <name>'.");
            if (rest.Any(a => a.Equals("--aa", StringComparison.OrdinalIgnoreCase) || a.StartsWith("--aa=", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Do not pass --aa when using 'baseline compare <name>'.");
            var forwarded = new string[rest.Length + 2];
            forwarded[0] = "--baseline";
            forwarded[1] = baselineName;
            Array.Copy(rest, 0, forwarded, 2, rest.Length);
            return await ExecuteCompareCommandAsync(forwarded, token).ConfigureAwait(false);
        }

        throw new ArgumentException($"Unknown baseline subcommand '{sub}'. Use 'list', 'show <name>', 'save <name> --from <runDir>', 'compare <name> --candidate <exe>', or 'delete <name>'.");
    }

    private static StoredBaseline PromoteRunDirectoryToBaseline(string name, string runDirectory)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Baseline name cannot be empty.");
        if (!CapabilityDetector.IsSafeLocalTargetPath(runDirectory))
            throw new ArgumentException("Invalid or unsafe run directory path: " + runDirectory);

        string dir = Path.GetFullPath(runDirectory);
        if (!Directory.Exists(dir))
            throw new FileNotFoundException("Run directory not found.", dir);
        RejectReparsePoints(dir);

        string evidencePath = Path.Combine(dir, "run_evidence.json");
        string metaPath = Path.Combine(dir, "run_metadata.json");
        string summaryPath = Path.Combine(dir, "run_summary.json");
        if (!File.Exists(evidencePath) || !File.Exists(metaPath) || !File.Exists(summaryPath))
            throw new ArgumentException("baseline save --from requires a single-target run directory containing run_evidence.json, run_metadata.json, and run_summary.json.");
        RejectReparsePoints(evidencePath);
        RejectReparsePoints(metaPath);
        RejectReparsePoints(summaryPath);

        var evidence = JsonSerializer.Deserialize<List<ScenarioResult>>(File.ReadAllText(evidencePath, Encoding.UTF8), BenchmarkJson.DefaultOptions)
            ?? throw new ArgumentException("Invalid run_evidence.json.");
        var summaries = JsonSerializer.Deserialize<Dictionary<string, ProcessMetricSummary>>(File.ReadAllText(summaryPath, Encoding.UTF8), BenchmarkJson.DefaultOptions)
            ?? throw new ArgumentException("Invalid run_summary.json.");
        using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
        var meta = metaDoc.RootElement;

        if (!meta.TryGetProperty("PartialResult", out var prEl) || prEl.ValueKind != JsonValueKind.False)
            throw new ArgumentException("Cannot save a partial/canceled run as a stored baseline.");
        if (!meta.TryGetProperty("SourceFilesUnchanged", out var suEl) || suEl.ValueKind != JsonValueKind.True)
            throw new ArgumentException("Cannot save a run whose target files changed during execution as a stored baseline.");

        if (evidence.Count == 0 || summaries.Count == 0)
            throw new ArgumentException("Run directory contains no scenario evidence to promote.");
        if (!meta.TryGetProperty("Rounds", out var count) || !count.TryGetInt32(out int rounds) || rounds < 1
            || evidence.Any(r => !r.Success || r.ExecutionState != ScenarioExecutionState.Completed || !r.Metrics.MeasurementValid
                || r.Metrics.ProcessExitedDuringMeasurement || (!RegressionEvaluator.IsEnvironmentProbeScenario(r.ScenarioId)
                    && (!r.Metrics.HasProcessCounters || r.Metrics.SamplingQuality?.SuitableForComparison != true
                        || r.Metrics.SampleCount != r.Timeseries.Count || r.Metrics.SampleCount < 3)))
            || evidence.GroupBy(r => r.ScenarioId).Any(g => g.Count() != rounds))
            throw new ArgumentException("Baseline requires all scheduled rounds with verified workloads and usable counter evidence.");

        var eligibleEvidence = evidence;
        var filteredSummaries = evidence.GroupBy(r => r.ScenarioId)
            .ToDictionary(g => g.Key, g => BenchmarkRunner.AverageSummaries(g.Select(r => r.Metrics).ToList()));

        string target = meta.TryGetProperty("Target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
        string profile = meta.TryGetProperty("Profile", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() ?? "" : "";
        string tier = meta.TryGetProperty("Tier", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? tiEl.GetString() ?? "" : "";
        int sampleIntervalMs = meta.TryGetProperty("SampleIntervalMs", out var siEl) && siEl.ValueKind == JsonValueKind.Number && siEl.TryGetInt32(out int si) ? si : 200;
        double? requestedDuration = meta.TryGetProperty("RequestedDurationSeconds", out var rdEl) && rdEl.ValueKind == JsonValueKind.Number && rdEl.TryGetDouble(out double rd) ? rd : null;
        string sourceJobId = meta.TryGetProperty("JobId", out var jEl) && jEl.ValueKind == JsonValueKind.String ? jEl.GetString() ?? "" : "";

        var protocol = meta.TryGetProperty("Protocol", out var protoEl) && protoEl.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<MeasurementProtocol>(protoEl.GetRawText(), BenchmarkJson.DefaultOptions)
            : null;
        var targetFiles = meta.TryGetProperty("TargetFiles", out var tfEl) && tfEl.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(tfEl.GetRawText(), BenchmarkJson.DefaultOptions) ?? new()
            : new Dictionary<string, string>();
        if (!meta.TryGetProperty("Environment", out var envEl) || envEl.ValueKind != JsonValueKind.Object
            || !HasHistoricalEnvironment(envEl))
            throw new ArgumentException("Cannot save a stored baseline without the original measurement environment.");
        SystemEnvironmentInfo env;
        try
        {
            env = envEl.Deserialize<SystemEnvironmentInfo>(BenchmarkJson.DefaultOptions)
                ?? throw new ArgumentException("Cannot save a stored baseline without the original measurement environment.");
        }
        catch (JsonException)
        {
            throw new ArgumentException("Cannot save a stored baseline with invalid measurement environment data.");
        }

        if (protocol == null || !protocol.IsCompatibleWith(protocol) || protocol.SampleIntervalMs != sampleIntervalMs
            || !protocol.Scenarios.Keys.ToHashSet().SetEquals(filteredSummaries.Keys)
            || env.CapturedUtc == default || env.Calibration?.Consistent != true || env.AudioDevicesUnchanged == false)
            throw new ArgumentException("Missing or inconsistent protocol, scenario coverage, measurement time or calibration.");

        if (!targetFiles.TryGetValue("executable", out var exeSha) || exeSha == null || exeSha.Length != 64
            || !exeSha.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Cannot save a stored baseline without the historical executable SHA-256 in TargetFiles.");

        string version = eligibleEvidence.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.TargetVersion))?.TargetVersion
            ?? (meta.TryGetProperty("TargetVersion", out var versionEl) && versionEl.ValueKind == JsonValueKind.String
                ? versionEl.GetString() ?? "" : "");

        var latRounds = eligibleEvidence.Where(r => r.Latency != null)
            .GroupBy(r => r.ScenarioId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Latency!).ToList());
        var stabRounds = eligibleEvidence.Where(r => r.Stability != null)
            .GroupBy(r => r.ScenarioId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Stability!).ToList());

        var stored = new StoredBaseline
        {
            SchemaVersion = 5,
            Name = name,
            SavedUtc = DateTime.UtcNow,
            Protocol = protocol,
            Profile = profile,
            Tier = tier,
            SampleIntervalMs = sampleIntervalMs,
            RequestedDurationSeconds = requestedDuration,
            TargetPath = target,
            TargetFiles = targetFiles,
            ExeSha256 = exeSha,
            Version = version,
            Environment = env,
            Scenarios = filteredSummaries,
            Rounds = eligibleEvidence.GroupBy(r => r.ScenarioId).ToDictionary(g => g.Key, g => g.Select(r => r.Metrics).ToList()),
            LatencyRounds = latRounds,
            StabilityRounds = stabRounds,
            LatencyReports = latRounds.ToDictionary(kv => kv.Key, kv => ComparisonRunner.AggregateLatencyReports(kv.Value)!),
            StabilityReports = stabRounds.ToDictionary(kv => kv.Key, kv => ComparisonRunner.AggregateStabilityReports(kv.Value)!),
            Metadata = new Dictionary<string, object>
            {
                ["PromotedFromDirectory"] = dir,
                ["SourceJobId"] = sourceJobId
            }
        };

        BaselineStore.Save(name, stored);
        return stored;
    }

    private static bool HasHistoricalEnvironment(JsonElement environment)
    {
        foreach (string key in new[] { "MachineName", "OsVersion", "OsArchitecture", "ProcessArchitecture", "CpuModel" })
        {
            if (!environment.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(value.GetString())
                || value.GetString()!.Trim().StartsWith("Unknown", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return environment.TryGetProperty("LogicalProcessorCount", out var cores) && cores.ValueKind == JsonValueKind.Number
            && cores.TryGetInt32(out int count) && count > 0
            && environment.TryGetProperty("OsBuild", out var osBuild) && osBuild.ValueKind == JsonValueKind.Number
            && osBuild.TryGetInt32(out int build) && build > 0
            && environment.TryGetProperty("TotalPhysicalMemoryMb", out var memory) && memory.ValueKind == JsonValueKind.Number
            && memory.TryGetInt64(out long totalMemory) && totalMemory > 0;
    }

    private static void RejectReparsePoints(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            if ((Directory.Exists(current) || File.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException("Linked/reparse-point paths are not supported: " + current);
            }
        }
    }

    private static int ExecuteStatus(string[] args)
    {
        var opts = ParseOptions(args);
        bool json = opts.ContainsKey("json");
        if (opts.TryGetValue("job", out var jobId))
        {
            var job = JobManager.LoadJob(jobId);
            if (job == null)
            {
                string msg = $"Job '{jobId}' not found.";
                if (json) WriteJsonError(2, "NotFound", msg);
                else Console.Error.WriteLine(msg);
                return 2;
            }
            if (json) Console.WriteLine(JsonSerializer.Serialize(job, BenchmarkJson.DefaultOptions));
            else PrintJobSummary(job);
            return 0;
        }

        var jobs = JobManager.ListJobs(opts.ContainsKey("all") ? 100 : 15);
        if (json) { Console.WriteLine(JsonSerializer.Serialize(jobs, BenchmarkJson.DefaultOptions)); return 0; }
        if (jobs.Count == 0) { Console.WriteLine("No recorded BenchmarkLab jobs."); return 0; }
        Console.WriteLine($"{"JobId",-30} {"Cmd",-8} {"State",-10} {"Progress",-9} {"Phase",-11} {"Scenario"}");
        Console.WriteLine(new string('-', 95));
        foreach (var j in jobs)
            Console.WriteLine($"{j.JobId,-30} {j.Command,-8} {j.State,-10} {j.ProgressPercent,6:F1}%   {j.CurrentPhase,-11} {j.CurrentScenario}");
        return 0;
    }

    private static void PrintJobSummary(JobStatusRecord j)
    {
        Console.WriteLine($"JobId:    {j.JobId} ({j.Command})");
        Console.WriteLine($"State:    {j.State} (Alive={j.ProcessAlive}, ExitCode={j.ExitCode?.ToString() ?? "running"})");
        Console.WriteLine($"Progress: {j.CompletedSteps}/{j.TotalSteps} ({j.ProgressPercent:F1}%) | Round {j.CurrentRound}/{j.TotalRounds} | Phase={j.CurrentPhase} | Scenario={j.CurrentScenario}");
        Console.WriteLine($"Output:   {j.OutputDirectory}");
        if (!string.IsNullOrEmpty(j.ReportHtmlPath)) Console.WriteLine($"Report:   {j.ReportHtmlPath}");
        if (!string.IsNullOrEmpty(j.ErrorMessage)) Console.WriteLine($"Error:    {j.ErrorMessage}");
    }

    private static int ExecuteCancel(string[] args)
    {
        var opts = ParseOptions(args);
        bool json = opts.ContainsKey("json");
        if (opts.ContainsKey("all"))
        {
            var running = JobManager.ListJobs().Where(j => j.State is JobState.Running or JobState.Pending && j.ProcessAlive).ToList();
            var outcomes = running.Select(j =>
            {
                var r = JobManager.RequestCancel(j.JobId);
                return new { j.JobId, r.Signaled, r.Message };
            }).ToList();
            if (json) Console.WriteLine(JsonSerializer.Serialize(outcomes, BenchmarkJson.DefaultOptions));
            else Console.WriteLine($"Signaled cancellation for {outcomes.Count(o => o.Signaled)} running job(s).");
            return 0;
        }

        if (!opts.TryGetValue("job", out var jobId) || string.IsNullOrWhiteSpace(jobId))
            throw new ArgumentException("cancel requires --job <jobId> or --all.");

        var (signaled, message) = JobManager.RequestCancel(jobId);
        if (json)
        {
            if (signaled)
                Console.WriteLine(JsonSerializer.Serialize(new { JobId = jobId, Signaled = true, Message = message }, BenchmarkJson.DefaultOptions));
            else
                Console.WriteLine(JsonSerializer.Serialize(new { JobId = jobId, Signaled = false, Message = message, ExitCode = 2, ErrorType = "CancelFailed", Error = message }, BenchmarkJson.DefaultOptions));
        }
        else Console.WriteLine(message);
        return signaled ? 0 : 2;
    }

    private static int ExecuteReport(string[] args)
    {
        var opts = ParseReportOptions(args);
        if (!opts.TryGetValue("input", out var input) || string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("report requires --input <report directory> (or 'report <summary|read|finalize|rebuild|share> <dir>').");

        if (opts.ContainsKey("share"))
        {
            if (opts.ContainsKey("read") || opts.ContainsKey("summary") || opts.ContainsKey("finalize")
                || opts.ContainsKey("csv") || opts.ContainsKey("format"))
                throw new ArgumentException("Use 'report share' separately; it does not rebuild local files or export raw CSV.");
            if (!CapabilityDetector.IsSafeLocalTargetPath(input))
                throw new ArgumentException("Use a safe, local source directory for the shared report.");
            ShareReportWriter.Write(input, opts.GetValueOrDefault("output"), opts.ContainsKey("json"));
            return 0;
        }
        if (opts.ContainsKey("output"))
            throw new ArgumentException("report --output is only supported by 'report share'.");

        bool isRead = opts.ContainsKey("read");
        bool isSummary = opts.ContainsKey("summary");
        bool isFinalize = opts.ContainsKey("finalize");

        if (isRead && isFinalize)
            throw new ArgumentException("Cannot combine --read and --finalize.");
        if (isSummary && isFinalize)
            throw new ArgumentException("Cannot combine --summary and --finalize.");
        if (isRead && isSummary)
            throw new ArgumentException("Choose either --read or --summary, not both.");

        bool exportCsv = opts.ContainsKey("csv") || (opts.TryGetValue("format", out var fmt) && fmt.Contains("csv", StringComparison.OrdinalIgnoreCase));
        if (!CapabilityDetector.IsSafeLocalTargetPath(input))
            throw new ArgumentException("Invalid or unsafe report directory path: " + input);
        string dir = Path.GetFullPath(input);

        if (isSummary)
        {
            var digest = AiSummaryFormatter.BuildCompactReportDigest(dir);
            if (exportCsv) CsvExporter.ExportFromDirectory(dir);
            if (opts.ContainsKey("json"))
                Console.WriteLine(JsonSerializer.Serialize(digest, BenchmarkJson.DefaultOptions));
            else
                Console.WriteLine(AiSummaryFormatter.FormatCompactDigestText(digest));
            return 0;
        }

        if (isRead)
        {
            string viewJson = ReviewPublisher.BuildReadOnlyViewJson(dir);
            if (exportCsv) CsvExporter.ExportFromDirectory(dir);
            Console.WriteLine(viewJson);
            return 0;
        }

        var result = ReviewPublisher.Publish(dir, finalize: isFinalize, exportCsv: exportCsv);
        if (opts.ContainsKey("json")) Console.WriteLine(JsonSerializer.Serialize(result, BenchmarkJson.DefaultOptions));
        else
        {
            Console.WriteLine($"Review:   {result.ReviewStatus} (revisions={result.Revisions})");
            Console.WriteLine($"Report:   {result.ReportUrl}");
            Console.WriteLine($"Markdown: {result.ReportMarkdown}");
            Console.WriteLine($"AI file:  {result.ReviewFile}");
            if (result.CsvFiles.Count > 0) Console.WriteLine($"CSV:      {string.Join(", ", result.CsvFiles)}");
        }
        return 0;
    }

    private static async Task<int> ExecuteVerifyAsync(string[] args)
    {
        var opts = ParseOptions(args);
        string? targetExe = opts.GetValueOrDefault("target");
        if (targetExe != null)
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(targetExe))
                throw new ArgumentException("Invalid or unsafe verification target path: " + targetExe);
            if (!File.Exists(targetExe))
                throw new FileNotFoundException("Explicit verification target not found.", targetExe);
        }
        string? evidenceDirectory = opts.GetValueOrDefault("output");
        if (evidenceDirectory != null)
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(evidenceDirectory))
                throw new ArgumentException("Invalid or unsafe output directory path: " + evidenceDirectory);
            BenchmarkExecutionService.CreateFreshOutputDirectory(evidenceDirectory);
        }
        string? featureArg = opts.GetValueOrDefault("feature");

        if (!opts.ContainsKey("json"))
            return await Verification.SelfVerification.RunAllAsync(targetExe, evidenceDirectory, featureArg).ConfigureAwait(false);

        var originalOut = Console.Out;
        var captured = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode;
        try
        {
            Console.SetOut(captured);
            exitCode = await Verification.SelfVerification.RunAllAsync(targetExe, evidenceDirectory, featureArg).ConfigureAwait(false);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        var checks = new List<VerifyCheckItem>();
        var notes = new List<string>();
        string? parsedFixture = null;

        using var reader = new StringReader(captured.ToString());
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("PASS ", StringComparison.Ordinal))
            {
                checks.Add(new VerifyCheckItem { Name = line[5..].Trim(), Passed = true });
            }
            else if (line.StartsWith("FAIL ", StringComparison.Ordinal))
            {
                string body = line[5..].Trim();
                int sep = body.IndexOf(": ", StringComparison.Ordinal);
                string checkName = sep >= 0 ? body[..sep].Trim() : body;
                string message = sep >= 0 ? body[(sep + 2)..].Trim() : "";
                checks.Add(new VerifyCheckItem { Name = checkName, Passed = false, Message = message });
            }
            else if (line.StartsWith("NOT TESTED ", StringComparison.Ordinal))
            {
                notes.Add(line.Trim());
            }
            else if (line.StartsWith("RESULT ", StringComparison.Ordinal))
            {
                int idx = line.IndexOf("reportFixture=", StringComparison.Ordinal);
                if (idx >= 0) parsedFixture = line[(idx + "reportFixture=".Length)..].Trim();
            }
            else if (line.StartsWith("BenchmarkLab ", StringComparison.Ordinal))
            {
                continue;
            }
            else if (checks.Count > 0 && !checks[^1].Passed)
            {
                checks[^1].Message = string.IsNullOrEmpty(checks[^1].Message)
                    ? line.Trim()
                    : checks[^1].Message + "\n" + line.Trim();
            }
        }

        int passed = checks.Count(c => c.Passed);
        int failed = checks.Count(c => !c.Passed);
        var selectedFeatures = string.IsNullOrWhiteSpace(featureArg)
            ? Verification.SelfVerification.Features
            : featureArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var payload = new
        {
            ExitCode = exitCode,
            Success = exitCode == 0,
            Passed = passed,
            Failed = failed,
            Total = checks.Count,
            Features = selectedFeatures,
            Target = targetExe,
            EvidenceDirectory = evidenceDirectory ?? parsedFixture,
            Checks = checks,
            Notes = notes
        };

        Console.WriteLine(JsonSerializer.Serialize(payload, BenchmarkJson.DefaultOptions));
        return exitCode;
    }

    private sealed class VerifyCheckItem
    {
        public string Name { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public string? Message { get; set; }
    }

    private static async Task<int> ExecuteStudioAsync(string[] args, CancellationToken token)
    {
        var opts = ParseOptions(args);
        int port = 0;
        if (opts.TryGetValue("port", out var pText))
        {
            if (!int.TryParse(pText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 0 || port > 65535)
                throw new ArgumentException($"--port must be an integer from 0 (auto) to 65535, got '{pText}'.");
        }
        bool openBrowser = !opts.ContainsKey("no-open");
        using var server = new StudioServer(port, opts.GetValueOrDefault("workspace"));
        await server.RunAsync(openBrowser, token).ConfigureAwait(false);
        return 0;
    }

    private static void NormalizeScopeAliasesAndValidateMode(Dictionary<string, string> opts, bool isCompare)
    {
        if (opts.ContainsKey("suite") && opts.ContainsKey("category"))
            throw new ArgumentException("Use either --suite or --category, not both.");
        if (opts.TryGetValue("category", out var cat))
        {
            opts["suite"] = cat;
            opts.Remove("category");
        }

        if (opts.ContainsKey("mode") && opts.ContainsKey("profile"))
            throw new ArgumentException("Use either --profile (v2.0) or legacy --mode, not both.");

        if (opts.ContainsKey("mode"))
        {
            TestModes.Apply(opts, isCompare: isCompare);
            // Legacy TestModes.Apply expands --feature into opts["scenario"]; remove --feature so config doesn't trigger a duplicate conflict downstream.
            if (opts.ContainsKey("scenario"))
                opts.Remove("feature");
        }
    }

    private static BenchmarkRunConfig BuildConfigFromOptions(Dictionary<string, string> opts, string defaultCommand)
    {
        if (opts.ContainsKey("aa") && opts.ContainsKey("baseline"))
            throw new ArgumentException("Use either --aa or --baseline, not both.");

        BenchmarkRunConfig cfg;
        if (opts.TryGetValue("config", out var configPath))
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(configPath))
                throw new ArgumentException("Invalid or unsafe configuration file path: " + configPath);
            cfg = BenchmarkRunConfig.Load(configPath);
        }
        else
        {
            cfg = new BenchmarkRunConfig { Command = defaultCommand };
        }

        if (string.IsNullOrWhiteSpace(cfg.Command)) cfg.Command = defaultCommand;
        if (opts.ContainsKey("aa"))
        {
            cfg.AaControl = true;
            cfg.Baseline = null;
        }
        if (opts.TryGetValue("baseline", out var b))
        {
            cfg.Baseline = b;
            cfg.AaControl = false;
        }
        if (cfg.AaControl && !string.IsNullOrWhiteSpace(cfg.Baseline))
            throw new ArgumentException("Configuration cannot specify both AaControl=true and Baseline.");

        if (opts.TryGetValue("candidate", out var c)) cfg.Candidate = c;
        if (opts.TryGetValue("target", out var t)) cfg.Target = t;
        if (opts.TryGetValue("profile", out var pr)) cfg.Profile = pr;
        if (opts.TryGetValue("suite", out var su))
            cfg.Suites = su.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        bool hasCliScenario = opts.TryGetValue("scenario", out var sc);
        bool hasCliFeature = opts.TryGetValue("feature", out var feat);
        if (hasCliScenario)
        {
            cfg.Scenarios = sc!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (!hasCliFeature) cfg.Features.Clear();
        }
        if (hasCliFeature)
        {
            cfg.Features = feat!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (!hasCliScenario) cfg.Scenarios.Clear();
        }
        if (opts.TryGetValue("module", out var mo)) cfg.Module = mo;
        if (opts.ContainsKey("rounds")) cfg.Rounds = IntegerOption(opts, "rounds", 1, 1000);
        if (opts.ContainsKey("duration")) cfg.DurationSeconds = NumberOption(opts, "duration", 0.5, 86400);
        if (opts.ContainsKey("warmup")) cfg.WarmupSeconds = NumberOption(opts, "warmup", 0, 3600);
        if (opts.ContainsKey("interval")) cfg.SampleIntervalMs = IntegerOption(opts, "interval", 20, 1000);
        if (opts.ContainsKey("timeout")) cfg.ScenarioTimeoutSeconds = IntegerOption(opts, "timeout", 5, 86400);
        if (opts.ContainsKey("iterations")) cfg.Iterations = IntegerOption(opts, "iterations", 1, 10000);
        if (opts.ContainsKey("concurrency")) cfg.Concurrency = IntegerOption(opts, "concurrency", 1, 64);
        if (opts.ContainsKey("load-scale")) cfg.LoadScale = IntegerOption(opts, "load-scale", 1, 100);
        if (opts.ContainsKey("rule-count")) cfg.RuleCount = IntegerOption(opts, "rule-count", 0, 5000);
        if (opts.TryGetValue("device", out var dev)) cfg.TargetDeviceSerial = dev;
        if (opts.TryGetValue("host", out var host)) cfg.TargetHost = host;
        if (opts.TryGetValue("source-endpoint", out var se)) cfg.SourceEndpoint = se;
        if (opts.TryGetValue("sink-endpoints", out var sk)) cfg.SinkEndpoints = sk;
        if (opts.ContainsKey("skip-reference-chain")) cfg.SkipReferenceChain = true;
        if (opts.ContainsKey("endpoint-loopback")) cfg.ExperimentalEndpointLoopback = true;
        if (opts.ContainsKey("in-source-loopback")) cfg.InSourceLoopback = true;
        if (opts.TryGetValue("args", out var ga)) cfg.GenericArgs = ga;
        if (opts.ContainsKey("allow-desktop-interaction")) cfg.AllowDesktopInteraction = true;
        if (opts.ContainsKey("csv")) cfg.ExportCsv = true;
        if (opts.TryGetValue("save-baseline", out var sb)) cfg.SaveBaseline = sb;
        if (opts.TryGetValue("output", out var od)) cfg.OutputDirectory = od;
        if (opts.ContainsKey("threshold-cpu")) cfg.ThresholdCpuPercent = NumberOption(opts, "threshold-cpu", 0.1, 1000);
        if (opts.ContainsKey("threshold-mem")) cfg.ThresholdMemPercent = NumberOption(opts, "threshold-mem", 0.1, 1000);
        if (opts.ContainsKey("threshold-latency")) cfg.ThresholdLatencyPercent = NumberOption(opts, "threshold-latency", 0.1, 1000);
        if (opts.ContainsKey("baseline-max-age-days")) cfg.BaselineMaxAgeDays = NumberOption(opts, "baseline-max-age-days", 0.01, 3650);

        if (opts.TryGetValue("mode", out var mode) && !opts.ContainsKey("profile"))
        {
            string modeLower = mode.Trim().ToLowerInvariant();
            cfg.Profile = modeLower switch
            {
                "light" => "light",
                "full" => "full",
                _ => "custom"
            };
        }
        else if (string.IsNullOrWhiteSpace(cfg.Profile))
        {
            // Default bare `run` / `compare` to Profile="standard" (background-safe `performance` suite)
            cfg.Profile = "standard";
        }

        return cfg;
    }

    private static bool ResolveProgressJsonl(Dictionary<string, string> opts)
    {
        bool progressJsonl = opts.ContainsKey("progress-jsonl");
        if (opts.TryGetValue("progress", out var progressMode))
        {
            if (progressMode.Equals("jsonl", StringComparison.OrdinalIgnoreCase))
                progressJsonl = true;
            else if (progressMode.Equals("none", StringComparison.OrdinalIgnoreCase)
                || progressMode.Equals("off", StringComparison.OrdinalIgnoreCase))
                progressJsonl = false;
            else
                throw new ArgumentException($"Unsupported --progress format '{progressMode}'. Supported: jsonl, none.");
        }
        return progressJsonl;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var flags = new HashSet<string>(
            ["quiet", "q", "json", "aa", "allow-desktop-interaction", "progress-jsonl", "csv", "all", "no-open", "open", "no-probe", "skip-reference-chain", "endpoint-loopback", "in-source-loopback"],
            StringComparer.OrdinalIgnoreCase);
        var values = new HashSet<string>(
            [
                "baseline", "candidate", "target", "profile", "suite", "category", "scenario", "module", "mode",
                "feature", "config", "rounds", "duration", "warmup", "baseline-max-age-days", "interval", "timeout",
                "iterations", "concurrency", "load-scale", "rule-count", "device", "host", "source-endpoint", "sink-endpoints",
                "threshold-cpu", "threshold-mem", "threshold-latency", "output", "save-baseline", "args", "job", "port", "workspace",
                "progress"
            ],
            StringComparer.OrdinalIgnoreCase);

        var (dict, positionals) = ParseArgsCore(args, flags, values, maxPositionals: 0);
        if (positionals.Count > 0)
            throw new ArgumentException("Unexpected argument: " + positionals[0]);
        return dict;
    }

    private static Dictionary<string, string> ParseReportOptions(string[] args)
    {
        var flags = new HashSet<string>(["json", "finalize", "read", "summary", "csv"], StringComparer.OrdinalIgnoreCase);
        var values = new HashSet<string>(["input", "format", "output"], StringComparer.OrdinalIgnoreCase);

        string? subAction = null;
        var rest = args;
        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            string candidate = args[0].ToLowerInvariant();
            if (candidate is "read" or "summary" or "finalize" or "rebuild" or "share")
            {
                subAction = candidate;
                rest = args.Skip(1).ToArray();
            }
        }

        var (dict, positionals) = ParseArgsCore(rest, flags, values, maxPositionals: 1);

        if (subAction == "read") dict["read"] = "true";
        else if (subAction == "summary") dict["summary"] = "true";
        else if (subAction == "finalize") dict["finalize"] = "true";
        else if (subAction == "share") dict["share"] = "true";
        else if (subAction == "rebuild" && (dict.ContainsKey("read") || dict.ContainsKey("summary") || dict.ContainsKey("finalize")))
            throw new ArgumentException("Cannot combine 'report rebuild' with --read, --summary, or --finalize.");

        if (positionals.Count > 0)
        {
            if (dict.ContainsKey("input"))
                throw new ArgumentException("Specify report directory either positionally or via --input, not both.");
            dict["input"] = positionals[0];
        }

        return dict;
    }

    private static Dictionary<string, string> ParseBaselineOptions(string[] args, int allowPositionalCount) =>
        ParseBaselineOptionsWithPositionals(args, allowPositionalCount).Options;

    private static (Dictionary<string, string> Options, List<string> Positionals) ParseBaselineOptionsWithPositionals(string[] args, int maxPositionals)
    {
        var flags = new HashSet<string>(["json"], StringComparer.OrdinalIgnoreCase);
        var values = new HashSet<string>(["from", "input", "name"], StringComparer.OrdinalIgnoreCase);
        return ParseArgsCore(args, flags, values, maxPositionals);
    }

    private static (Dictionary<string, string> Options, List<string> Positionals) ParseArgsCore(
        string[] args,
        HashSet<string> flags,
        HashSet<string> values,
        int maxPositionals)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionals = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal) || (arg.StartsWith("-", StringComparison.Ordinal) && arg.Length > 1))
            {
                string trimmed = arg.TrimStart('-');
                int eqIdx = trimmed.IndexOf('=');
                if (eqIdx >= 0)
                {
                    string key = trimmed[..eqIdx];
                    string inlineVal = trimmed[(eqIdx + 1)..];
                    if (flags.Contains(key))
                    {
                        if (!TryParseFlagValue(inlineVal, out bool enabled))
                            throw new ArgumentException($"Flag --{key} expects true or false, got '{inlineVal}'.");
                        if (enabled) dict[key] = "true";
                        else dict.Remove(key);
                        continue;
                    }
                    if (!values.Contains(key)) throw new ArgumentException("Unknown option: " + arg);
                    if (string.IsNullOrEmpty(inlineVal) && !key.Equals("args", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Missing value for --" + key);
                    dict[key] = inlineVal;
                    continue;
                }

                string optKey = trimmed;
                if (flags.Contains(optKey))
                {
                    dict[optKey] = "true";
                    continue;
                }
                if (!values.Contains(optKey))
                    throw new ArgumentException("Unknown option: " + arg);

                if (i + 1 < args.Length && (optKey.Equals("args", StringComparison.OrdinalIgnoreCase)
                    || !args[i + 1].StartsWith("-", StringComparison.Ordinal)
                    || (args[i + 1].Length > 1 && char.IsAsciiDigit(args[i + 1][1]))))
                {
                    dict[optKey] = args[i + 1];
                    i++;
                }
                else
                {
                    throw new ArgumentException("Missing value for " + arg);
                }
            }
            else if (positionals.Count < maxPositionals)
            {
                positionals.Add(arg);
            }
            else
            {
                throw new ArgumentException("Unexpected argument: " + arg);
            }
        }

        return (dict, positionals);
    }

    private static int IntegerOption(Dictionary<string, string> options, string name, int min, int max)
    {
        if (!int.TryParse(options[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new ArgumentException($"--{name} must be an integer from {min} to {max}.");
        return value;
    }

    private static double NumberOption(Dictionary<string, string> options, string name, double min, double max)
    {
        if (!double.TryParse(options[name], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value < min || value > max)
            throw new ArgumentException($"--{name} must be finite and between {min} and {max}.");
        return value;
    }
}
