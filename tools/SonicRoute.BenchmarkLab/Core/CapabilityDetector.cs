using System.Diagnostics;
using System.Security.Cryptography;
using SonicRoute.BenchmarkLab.Helpers;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Core;

public sealed class TargetBinaryInfo
{
    public string Path { get; set; } = string.Empty;
    public bool Exists { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Edition { get; set; } = "Unknown"; // Full | Lite | Legacy | Generic
    public bool IsSonicRoute { get; set; }
    public bool SupportsIsolation => IsSonicRoute && System.Version.TryParse(Version.Split('+')[0].Split('-')[0], out var v)
        && v >= new System.Version(1, 25);
    public bool IsNativeAotLikely { get; set; }
    public bool SupportsNativeControlLikely { get; set; }
    public bool SupportsPhoneFeatures { get; set; }
    public string Label { get; set; } = string.Empty;
    public bool IsUserProductionPath { get; set; }
    public string? Note { get; set; }
}

public sealed class CapabilityItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Available { get; set; }
    public string Details { get; set; } = string.Empty;
}

public sealed class ScenarioCapabilityStatus
{
    public string ScenarioId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string Status { get; set; } = "Supported"; // Supported | RequiresFlag | Unsupported
    public string Reason { get; set; } = string.Empty;
    public List<string> MissingCapabilities { get; set; } = new();
}

public sealed class CapabilityReport
{
    public string ToolVersion { get; set; } = MeasurementProtocol.CurrentToolVersion;
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public SystemEnvironmentInfo Environment { get; set; } = new();
    public TargetBinaryInfo? Target { get; set; }
    public List<AudioEndpointDescriptor> AudioEndpoints { get; set; } = new();
    public AndroidProbeSnapshot Android { get; set; } = new();
    public bool EdgeBrowserAvailable { get; set; }
    public bool InteractiveDesktopAvailable { get; set; }
    public List<CapabilityItem> Capabilities { get; set; } = new();
    public List<TargetBinaryInfo> DiscoveredTargets { get; set; } = new();
    public List<ScenarioCapabilityStatus> Scenarios { get; set; } = new();

    public bool HasCapability(string id) => Capabilities.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase) && c.Available);
}

public static class CapabilityDetector
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> IgnoredScanDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", "obj", "build", "cache", "worktrees", "node_modules", "state", "benchmarks", "baselines", "check-scratch", "check-runs", "nuget-packages", "dotnet-home", "toolchain"
    };

    private static readonly char[] TokenSeparators = ['-', '_', '.', ' '];

    public static async Task<CapabilityReport> DetectAsync(
        string? targetExe = null,
        string? workspaceRoot = null,
        bool allowDesktopInteraction = false,
        CancellationToken token = default,
        bool discoverTargets = true,
        IReadOnlyList<IBenchmarkScenario>? requested = null)
    {
        var env = SystemEnvironmentInfo.CaptureCurrent();
        bool audio = requested == null || requested.Any(s => SystemEnvironmentInfo.IsAudioScenario(s.Id)
            || s.RequiredCapabilities.Any(c => c.Contains("audio_", StringComparison.Ordinal)));
        bool adb = requested == null || requested.Any(s => s.RequiredCapabilities.Contains("adb_device"));
        var endpoints = audio ? WasapiAudioHarness.EnumerateEndpoints() : [];
        var android = adb ? await AndroidProbe.ProbeAdbAsync(token).ConfigureAwait(false) : new AndroidProbeSnapshot();
        var renderEndpoints = endpoints.Where(e => e.Flow == "Render").ToList();
        var captureEndpoints = endpoints.Where(e => e.Flow == "Capture").ToList();
        var authorizedAndroid = android.Devices.Where(d => d.IsAuthorized).ToList();

        TargetBinaryInfo? targetInfo = !string.IsNullOrWhiteSpace(targetExe) ? InspectTarget(targetExe, includeHash: requested == null) : null;
        var discovered = discoverTargets ? DiscoverWorkspaceTargets(ResolveWorkspaceRoot(workspaceRoot)) : [];

        bool interactiveDesktop = System.Environment.UserInteractive;
        string? edgePath = ResolveEdgePath();
        bool edgeAvailable = edgePath != null;

        var caps = new List<CapabilityItem>
        {
            new() { Id = "os_process_counters", Name = "系统资源监控", Available = true, Details = $"{env.OperatingSystem}（{env.LogicalProcessorCount} 线程）" },
            new() { Id = "process_loopback", Name = "按应用抓取音频", Available = env.SupportsProcessLoopback, Details = $"Windows Build {env.OsBuild}（需要 19041 或更高）" },
            new() { Id = "audio_render_endpoint", Name = "音频输出设备", Available = renderEndpoints.Count >= 1, Details = $"检测到 {renderEndpoints.Count} 个可用输出设备" },
            new() { Id = "multi_audio_endpoints", Name = "多个音频输出设备（2 个及以上）", Available = renderEndpoints.Count >= 2, Details = renderEndpoints.Count >= 2 ? $"检测到 {renderEndpoints.Count} 个可用输出设备，可测试多路转发" : "至少需要 2 个可用音频输出设备，才能测试多路音频转发" },
            new() { Id = "audio_capture_endpoint", Name = "音频输入 / 麦克风设备", Available = captureEndpoints.Count >= 1, Details = $"检测到 {captureEndpoints.Count} 个可用输入设备" },
            new() { Id = "desktop_interaction", Name = "桌面窗口与快捷键操作", Available = interactiveDesktop && allowDesktopInteraction, Details = !interactiveDesktop ? "当前不是桌面交互环境" : allowDesktopInteraction ? "已允许测试时操作窗口和快捷键" : "默认关闭；如需测试窗口切换或快捷键，请在高级设置中勾选允许" },
            new() { Id = "adb_server", Name = "手机调试服务 (ADB)", Available = android.AdbServerReachable, Details = android.AdbServerReachable ? $"已运行（{android.AdbServerVersion}）" : "未检测到运行中的 ADB 服务（不会自动启动）" },
            new() { Id = "adb_device", Name = "已连接的手机 (Android)", Available = authorizedAndroid.Count > 0, Details = authorizedAndroid.Count > 0 ? string.Join(", ", authorizedAndroid.Select(d => $"{d.Model}({d.Transport}/{d.Serial})")) : "未检测到已授权的手机" },
            new() { Id = "sonic_route_isolation", Name = "独立隔离运行", Available = targetInfo == null || targetInfo.SupportsIsolation, Details = targetInfo == null ? "未选择程序（默认支持 SonicRoute 1.25 及以上）" : !targetInfo.Exists ? (targetInfo.Note ?? "找不到该程序文件或路径不可用") : targetInfo.SupportsIsolation ? $"{targetInfo.Edition} v{targetInfo.Version}（使用独立目录，不影响日常配置）" : "无法确认该程序支持独立目录隔离运行" },
            new() { Id = "native_control_ipc", Name = "程序内部状态读取", Available = targetInfo == null || targetInfo.SupportsNativeControlLikely, Details = targetInfo == null ? "未选择程序（SonicRoute 2.00 及以上支持）" : targetInfo.SupportsNativeControlLikely ? "支持读取程序内部的内存回收与转发状态" : "该版本不支持读取内部状态，将只记录系统级资源占用" },
            new() { Id = "phone_edition", Name = "手机与投屏功能 (Full 版)", Available = targetInfo == null || targetInfo.SupportsPhoneFeatures, Details = targetInfo == null ? "需要 Full 完整版" : targetInfo.SupportsPhoneFeatures ? "Full 完整版（包含手机与投屏功能）" : $"当前为 {targetInfo.Edition} 版，不含手机功能" },
            new() { Id = "network_probe", Name = "局域网延迟测速", Available = true, Details = "支持测试局域网连接速度和波动" },
            new() { Id = "headless_browser", Name = "浏览器界面检查 (Edge)", Available = edgeAvailable, Details = edgeAvailable ? edgePath! : "未找到 Microsoft Edge" }
        };

        var report = new CapabilityReport
        {
            Environment = env,
            Target = targetInfo,
            AudioEndpoints = endpoints,
            Android = android,
            EdgeBrowserAvailable = edgeAvailable,
            InteractiveDesktopAvailable = interactiveDesktop,
            Capabilities = caps,
            DiscoveredTargets = discovered
        };

        foreach (var scenario in requested ?? ScenarioRegistry.GetAll())
        {
            var eval = EvaluateScenario(scenario, report, allowDesktopInteraction);
            report.Scenarios.Add(eval);
        }

        return report;
    }

    public static ScenarioCapabilityStatus EvaluateScenario(IBenchmarkScenario scenario, CapabilityReport report, bool allowDesktopInteraction)
    {
        var missing = new List<string>();
        bool needsDesktopFlag = false;

        foreach (string req in scenario.RequiredCapabilities)
        {
            if (req == "desktop_interaction")
            {
                if (!report.InteractiveDesktopAvailable) missing.Add("desktop_interaction");
                else if (!allowDesktopInteraction) needsDesktopFlag = true;
                continue;
            }
            if (!report.HasCapability(req))
                missing.Add(req);
        }

        string status;
        string reason;
        if (missing.Count > 0)
        {
            status = "Unsupported";
            var details = missing.Select(m => report.Capabilities.FirstOrDefault(c => c.Id == m)?.Details ?? m);
            reason = "暂不能运行：" + string.Join("；", details);
        }
        else if (needsDesktopFlag)
        {
            status = "RequiresFlag";
            reason = "会操作窗口或快捷键，需先在高级设置中勾选「允许操作桌面窗口和快捷键」";
        }
        else
        {
            status = "Supported";
            reason = "可以直接运行";
        }

        return new ScenarioCapabilityStatus
        {
            ScenarioId = scenario.Id,
            Name = scenario.Name,
            Category = scenario.Category.ToString(),
            Module = scenario.Module.ToString(),
            Status = status,
            Reason = reason,
            MissingCapabilities = missing
        };
    }

    public static bool IsSafeLocalTargetPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string trimmed = path.Trim();
        if (trimmed.IndexOf('\0') >= 0) return false;

        // Reject UNC (\\server\share, //server/share), Win32 device (\\.\, \\?\, //./, //?/), and NT native (\??\) paths
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;

        // Reject wildcard / invalid filename characters anywhere outside drive prefix (e.g. C:\)
        string withoutDrive = trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'
            ? trimmed[2..]
            : trimmed;
        if (withoutDrive.IndexOfAny(['*', '?', '<', '>', '"', '|', ':']) >= 0) return false;

        try
        {
            string full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
                return false;

            string stem = Path.GetFileNameWithoutExtension(full);
            if (!string.IsNullOrEmpty(stem) && ReservedDeviceNames.Contains(stem))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static TargetBinaryInfo InspectTarget(string path, string? label = null, bool includeHash = true)
    {
        if (!IsSafeLocalTargetPath(path))
        {
            return new TargetBinaryInfo
            {
                Path = path ?? string.Empty,
                Exists = false,
                FileName = string.Empty,
                Label = label ?? "Rejected target path",
                Edition = "Unknown",
                Note = "Rejected unsafe or non-local path (UNC, Win32 device, or invalid path characters are not probed)."
            };
        }

        string full = Path.GetFullPath(path.Trim());
        bool exists = File.Exists(full);
        var info = new TargetBinaryInfo
        {
            Path = full,
            Exists = exists,
            FileName = Path.GetFileName(full),
            Label = label ?? Path.GetFileName(full),
            IsUserProductionPath = IsInstalledProductionPath(full)
        };
        if (!exists)
        {
            info.Note = "Target executable does not exist on disk.";
            return info;
        }

        var fi = new FileInfo(full);
        info.SizeBytes = fi.Length;
        if (includeHash) try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(full);
            info.Sha256 = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch { }

        try
        {
            var vi = FileVersionInfo.GetVersionInfo(full);
            info.Version = !string.IsNullOrWhiteSpace(vi.FileVersion)
                ? vi.FileVersion
                : !string.IsNullOrWhiteSpace(vi.ProductVersion) ? vi.ProductVersion : "Unknown";
            string comments = vi.Comments ?? "";
            string productIdentity = (vi.FileDescription ?? "") + " " + (vi.ProductName ?? "");
            string desc = productIdentity + " " + info.FileName;
            // File names are discoverable, but a renamed executable is not a verified SonicRoute target.
            info.IsSonicRoute = productIdentity.Contains("SonicRoute", StringComparison.OrdinalIgnoreCase)
                && !productIdentity.Contains("BenchmarkLab", StringComparison.OrdinalIgnoreCase);

            bool hasManagedSidecar = File.Exists(Path.ChangeExtension(full, ".dll"))
                || File.Exists(Path.ChangeExtension(full, ".runtimeconfig.json"));
            string leafDirName = Path.GetFileName(Path.GetDirectoryName(full) ?? "");

            bool isLegacy = desc.Contains("Legacy", StringComparison.OrdinalIgnoreCase)
                || HasEditionToken(info.FileName, "Legacy")
                || HasEditionToken(leafDirName, "Legacy");

            bool isLite = desc.Contains("Lite", StringComparison.OrdinalIgnoreCase)
                || HasEditionToken(info.FileName, "Lite")
                || HasEditionToken(leafDirName, "Lite");

            if (!info.IsSonicRoute)
                info.Edition = "Generic";
            else if (isLegacy)
                info.Edition = "Legacy";
            else if (isLite)
                info.Edition = "Lite";
            else
                info.Edition = "Full";

            bool commentsHintNativeAot = comments.Contains("Native AOT", StringComparison.OrdinalIgnoreCase)
                || comments.Contains("NativeAOT", StringComparison.OrdinalIgnoreCase);
            bool verIsNativeEra = false;
            if (Version.TryParse(info.Version.Split('+')[0].Split('-')[0], out var parsedVer))
                verIsNativeEra = parsedVer >= new Version(1, 37, 0, 0);
            bool pathHintsNative = full.Contains("native-product", StringComparison.OrdinalIgnoreCase);

            info.IsNativeAotLikely = info.IsSonicRoute && !isLegacy && !hasManagedSidecar
                && (commentsHintNativeAot || verIsNativeEra || pathHintsNative);
            info.SupportsNativeControlLikely = info.IsSonicRoute && !isLegacy
                && (info.IsNativeAotLikely || pathHintsNative);
            info.SupportsPhoneFeatures = info.Edition == "Full";
        }
        catch { }

        return info;
    }

    public static string ResolveToolRoot(string? workspaceRoot = null)
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            try
            {
                var dir = new DirectoryInfo(start);
                for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "SonicRoute.BenchmarkLab.csproj")))
                        return dir.FullName;
                }
            }
            catch { }
        }

        string root = !string.IsNullOrWhiteSpace(workspaceRoot)
            ? workspaceRoot
            : ResolveWorkspaceRoot();
        if (!string.IsNullOrWhiteSpace(root))
        {
            foreach (string rel in new[] { Path.Combine("tools", "SonicRoute.BenchmarkLab"), Path.Combine("tools", "BenchmarkLab") })
            {
                string candidate = Path.Combine(root, rel);
                if (File.Exists(Path.Combine(candidate, "SonicRoute.BenchmarkLab.csproj")))
                    return Path.GetFullPath(candidate);
            }
        }

        return Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string ResolveWorkspaceRoot(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot) && IsSafeLocalTargetPath(explicitRoot) && Directory.Exists(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        foreach (string start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            try
            {
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, "tools", "SonicRoute.BenchmarkLab"))
                        || Directory.Exists(Path.Combine(dir.FullName, "tools", "BenchmarkLab"))
                        || Directory.Exists(Path.Combine(dir.FullName, ".git"))
                        || File.Exists(Path.Combine(dir.FullName, "SonicRoute.sln"))
                        || File.Exists(Path.Combine(dir.FullName, "SonicRoute.Native.slnx")))
                    {
                        return dir.FullName;
                    }
                }
            }
            catch { }
        }
        return Environment.CurrentDirectory;
    }

    public static List<TargetBinaryInfo> DiscoverWorkspaceTargets(string workspaceRoot)
    {
        var results = new List<TargetBinaryInfo>();
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int maxDiscovered = 64;

        // 1. High-signal well-known generic output layouts under workspaceRoot
        var priorityCandidates = new (string RelPath, string Label)[]
        {
            (@"运行版\SonicRoute.exe", "当前运行版"),
            (@"outputs\native-product-stable\candidate\Full-x64\SonicRoute.exe", "Stable Candidate Full x64"),
            (@"outputs\native-product-stable\candidate\Lite-x64\SonicRoute.exe", "Stable Candidate Lite x64"),
            (@"outputs\native-product\candidate\Full-x64\SonicRoute.exe", "Native AOT Candidate Full x64"),
            (@"outputs\native-product\candidate\Lite-x64\SonicRoute.exe", "Native AOT Candidate Lite x64"),
            (@"outputs\native-product\candidate-v3\Full-x64\SonicRoute.exe", "Native AOT Candidate-v3 Full x64"),
            (@"outputs\native-product\candidate-v3\Lite-x64\SonicRoute.exe", "Native AOT Candidate-v3 Lite x64"),
            (@"outputs\native-product-beta\candidate\Full-x64\SonicRoute.exe", "Beta Candidate Full x64"),
            (@"outputs\native-product-beta\candidate\Lite-x64\SonicRoute.exe", "Beta Candidate Lite x64")
        };

        foreach (var (rel, label) in priorityCandidates)
        {
            string full = Path.GetFullPath(Path.Combine(workspaceRoot, rel));
            if (File.Exists(full) && seen.Add(full))
                results.Add(InspectTarget(full, label, includeHash: false));
        }

        // 2. Bounded scan of generic relative build/artifact directories under workspaceRoot
        var scanRoots = new List<(string Dir, string Prefix, int MaxDepth)>
        {
            (Path.Combine(workspaceRoot, "outputs"), "outputs", 4),
            (Path.Combine(workspaceRoot, "artifacts"), "artifacts", 4),
            (Path.Combine(workspaceRoot, "bin", "Release"), "bin/Release", 3)
        };

        // 3. Optional user/environment-configured discovery directories (semicolon-separated)
        string? envDirs = System.Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_TARGET_DIRS");
        if (!string.IsNullOrWhiteSpace(envDirs))
        {
            foreach (string rawDir in envDirs.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!IsSafeLocalTargetPath(rawDir)) continue;
                string fullDir = Path.GetFullPath(rawDir);
                if (Directory.Exists(fullDir))
                    scanRoots.Add((fullDir, Path.GetFileName(fullDir.TrimEnd('\\', '/')), 3));
            }
        }

        foreach (var (dir, prefix, maxDepth) in scanRoots)
        {
            if (results.Count >= maxDiscovered) break;
            if (!Directory.Exists(dir)) continue;
            ScanExecutablesBounded(dir, workspaceRoot, prefix, maxDepth, seen, results, maxDiscovered);
        }

        return results;
    }

    private static void ScanExecutablesBounded(
        string currentDir,
        string workspaceRoot,
        string labelPrefix,
        int remainingDepth,
        HashSet<string> seen,
        List<TargetBinaryInfo> results,
        int maxDiscovered)
    {
        if (remainingDepth < 0 || results.Count >= maxDiscovered) return;
        try
        {
            if ((File.GetAttributes(currentDir) & FileAttributes.ReparsePoint) != 0)
                return;

            foreach (string exe in Directory.EnumerateFiles(currentDir, "SonicRoute*.exe", SearchOption.TopDirectoryOnly))
            {
                if (results.Count >= maxDiscovered) return;
                string fileName = Path.GetFileName(exe);
                if (fileName.Contains("BenchmarkLab", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".vshost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string full = Path.GetFullPath(exe);
                if (!seen.Add(full)) continue;

                string rel = full.StartsWith(workspaceRoot, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetRelativePath(workspaceRoot, full)
                    : Path.Combine(labelPrefix, Path.GetFileName(Path.GetDirectoryName(full) ?? ""), fileName);
                results.Add(InspectTarget(full, rel.Replace('\\', '/'), includeHash: false));
            }

            if (remainingDepth == 0) return;

            foreach (string sub in Directory.EnumerateDirectories(currentDir))
            {
                if (results.Count >= maxDiscovered) return;
                string name = Path.GetFileName(sub);
                if (IgnoredScanDirectories.Contains(name)
                    || name.Contains("BenchmarkLab", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                ScanExecutablesBounded(sub, workspaceRoot, labelPrefix, remainingDepth - 1, seen, results, maxDiscovered);
            }
        }
        catch { }
    }

    private static bool HasEditionToken(string segment, string token)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        string stem = segment.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(segment)
            : segment;
        foreach (string part in stem.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part, token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsInstalledProductionPath(string fullPath)
    {
        var roots = new List<string>();
        string pf = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        string pf86 = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(pf)) roots.Add(pf);
        if (!string.IsNullOrWhiteSpace(pf86)) roots.Add(pf86);
        if (!string.IsNullOrWhiteSpace(localAppData)) roots.Add(Path.Combine(localAppData, "Programs"));

        string? envProd = System.Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_PRODUCTION_DIRS");
        if (!string.IsNullOrWhiteSpace(envProd))
        {
            foreach (string d in envProd.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (IsSafeLocalTargetPath(d))
                    roots.Add(Path.GetFullPath(d));
            }
        }

        foreach (string root in roots)
        {
            string normalizedRoot = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return fullPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveEdgePath()
    {
        var candidates = new List<string>();
        string? envEdge = System.Environment.GetEnvironmentVariable("EDGE_PATH");
        if (!string.IsNullOrWhiteSpace(envEdge) && IsSafeLocalTargetPath(envEdge))
            candidates.Add(envEdge.Trim());

        string pf86 = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(pf86))
            candidates.Add(Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"));

        string pf = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(pf))
            candidates.Add(Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"));

        candidates.Add(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe");
        candidates.Add(@"C:\Program Files\Microsoft\Edge\Application\msedge.exe");

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }
}
