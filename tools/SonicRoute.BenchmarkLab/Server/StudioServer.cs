using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Engine;
using SonicRoute.BenchmarkLab.Reporting;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab.Server;

/// <summary>
/// Loopback-only (127.0.0.1) interactive Visual Studio server for BenchmarkLab 2.0.
/// Shares the exact same C# engine, capability detector, scenario registry, job manager,
/// baseline store, and report model as the CLI. Zero background daemon when exited.
/// </summary>
public sealed class StudioServer : IDisposable
{
    private const int MaxRequestBodyBytes = 256 * 1024;
    private const long MaxReportReadBytes = 50L * 1024 * 1024;
    private const int MaxSseClients = 16;
    private const int MaxSseQueueCapacity = 128;

    private static readonly string StudioCsp =
        "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none';";

    private sealed record SseClient(Channel<string> Channel, CancellationTokenSource Cts, DateTime ConnectedUtc);
    private sealed class PayloadTooLargeException(string message) : Exception(message);

    private readonly HttpListener _listener = new();
    private readonly string _workspaceRoot;
    private readonly string _toolRoot;
    private readonly bool _hasExplicitWorkspace;
    private readonly string _token;
    private readonly byte[] _tokenBytes;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<string, SseClient> _sseClients = new();
    private readonly ConcurrentDictionary<string, byte> _sessionOutputDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _activeJobLock = new();
    private readonly string _eventListenerId;
    private string? _activeJobId;
    private Task? _activeJobTask;
    private CancellationTokenSource? _activeCancellation;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/";
    internal string SessionToken => _token;

    public StudioServer(int port = 0, string? workspaceRoot = null)
    {
        _hasExplicitWorkspace = !string.IsNullOrWhiteSpace(workspaceRoot)
            && CapabilityDetector.IsSafeLocalTargetPath(workspaceRoot)
            && Directory.Exists(workspaceRoot);
        _workspaceRoot = CapabilityDetector.ResolveWorkspaceRoot(workspaceRoot);
        _toolRoot = CapabilityDetector.ResolveToolRoot(_workspaceRoot);
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _tokenBytes = Encoding.UTF8.GetBytes(_token);
        Port = port > 0 ? port : FindAvailablePort();
        _listener.Prefixes.Add(BaseUrl);
        _eventListenerId = JobManager.RegisterEventListener(BroadcastSse);
    }

    public async Task RunAsync(bool openBrowser, CancellationToken externalToken, bool quiet = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _shutdownCts.Token);
        _listener.Start();
        if (!quiet)
        {
            Console.WriteLine($"SonicRoute BenchmarkLab 2.0 Studio listening on {BaseUrl}");
            Console.WriteLine($"Workspace: {_workspaceRoot}");
            Console.WriteLine("Press Ctrl+C (or click 'Exit Studio' in the UI) to stop.");
        }

        if (openBrowser) TryOpenBrowser(BaseUrl);

        using var stopReg = linked.Token.Register(() =>
        {
            try { if (_listener.IsListening) _listener.Stop(); } catch { }
        });

        try
        {
            while (!linked.Token.IsCancellationRequested)
            {
                var ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(ctx, linked.Token));
            }
        }
        catch (HttpListenerException) { }
        catch (ObjectDisposedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            try { _shutdownCts.Cancel(); } catch { }
            await CancelAndWaitActiveJobAsync().ConfigureAwait(false);
            StopAllSse();
            try { if (_listener.IsListening) _listener.Stop(); } catch { }
        }
    }

    private async Task CancelAndWaitActiveJobAsync()
    {
        Task? runningTask;
        string? runningId;
        lock (_activeJobLock)
        {
            runningTask = _activeJobTask;
            runningId = _activeJobId;
            _activeCancellation?.Cancel();
        }

        if (!string.IsNullOrEmpty(runningId))
        {
            try { JobManager.RequestCancel(runningId); } catch { }
        }

        if (runningTask != null && !runningTask.IsCompleted)
        {
            try { await runningTask.ConfigureAwait(false); } catch { }
        }
    }

    private IReadOnlyList<string> GetAllowedOutputRoots()
    {
        var raw = new[]
        {
            Path.Combine(_toolRoot, "benchmarks"),
            Path.Combine(_workspaceRoot, "tools", "SonicRoute.BenchmarkLab", "benchmarks"),
            Path.Combine(_workspaceRoot, "tools", "BenchmarkLab", "benchmarks"),
            Path.Combine(_workspaceRoot, "benchmarks")
        };

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in raw)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (seen.Add(full)) unique.Add(full);
        }
        return unique;
    }

    private IReadOnlyList<string> GetAllowedReportRoots()
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                if (seen.Add(full)) unique.Add(full);
            }
            catch { }
        }

        foreach (string r in GetAllowedOutputRoots()) Add(r);
        Add(Path.Combine(AppContext.BaseDirectory, "benchmarks"));
        foreach (string sessionDir in _sessionOutputDirs.Keys) Add(sessionDir);

        return unique;
    }

    private static bool HasParentTraversalSegment(string rawPath)
    {
        foreach (string seg in rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..") return true;
        }
        return false;
    }

    private static bool IsUncOrDevicePath(string rawPath)
    {
        string trimmed = rawPath.TrimStart();
        return trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal);
    }

    private static bool IsPathWithinRoot(string fullPath, string fullRoot, bool allowExactRoot)
    {
        string normPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        string normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullRoot));
        if (string.Equals(normPath, normRoot, StringComparison.OrdinalIgnoreCase))
            return allowExactRoot;
        return normPath.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePointInAncestors(string fullPath)
    {
        for (string? current = Path.GetFullPath(fullPath); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) || File.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
        }
        return false;
    }

    private bool TryValidateReportDirectory(string? rawDir, out string fullDir, out int statusCode, out string error)
    {
        fullDir = string.Empty;
        statusCode = 400;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(rawDir))
        {
            error = "Missing required 'dir' parameter.";
            return false;
        }

        if (IsUncOrDevicePath(rawDir) || HasParentTraversalSegment(rawDir))
        {
            statusCode = 403;
            error = "Forbidden: invalid report directory path.";
            return false;
        }

        try
        {
            fullDir = Path.GetFullPath(rawDir);
        }
        catch (Exception ex)
        {
            statusCode = 400;
            error = "Invalid report directory path: " + ex.Message;
            return false;
        }

        string resolvedDir = fullDir;
        bool allowed = GetAllowedReportRoots().Any(root => IsPathWithinRoot(resolvedDir, root, allowExactRoot: true));
        if (!allowed)
        {
            statusCode = 403;
            error = "Forbidden: report directory is outside allowed benchmark roots.";
            return false;
        }

        if (HasReparsePointInAncestors(fullDir))
        {
            statusCode = 403;
            error = "Forbidden: symbolic links or junctions are not allowed in report paths.";
            return false;
        }

        if (!Directory.Exists(fullDir))
        {
            statusCode = 404;
            error = "Report directory not found.";
            return false;
        }

        string compareJson = Path.Combine(fullDir, "report.json");
        string runEvidence = Path.Combine(fullDir, "run_evidence.json");
        string runMeta = Path.Combine(fullDir, "run_metadata.json");
        string runSummary = Path.Combine(fullDir, "run_summary.json");

        bool isCompare = File.Exists(compareJson);
        bool isRun = !isCompare && File.Exists(runEvidence) && File.Exists(runMeta) && File.Exists(runSummary);
        if (!isCompare && !isRun)
        {
            statusCode = 400;
            error = "Directory does not contain a valid BenchmarkLab report signature (report.json or run_evidence.json + run_metadata.json + run_summary.json).";
            return false;
        }

        string viewJsonPath = Path.Combine(fullDir, "report-view.json");
        if (File.Exists(viewJsonPath))
        {
            if ((File.GetAttributes(viewJsonPath) & FileAttributes.ReparsePoint) != 0)
            {
                statusCode = 403;
                error = "Forbidden: symbolic link detected inside report directory.";
                return false;
            }
            if (new FileInfo(viewJsonPath).Length > MaxReportReadBytes)
            {
                statusCode = 413;
                error = "Report view cache exceeds the 50 MB server read limit.";
                return false;
            }
        }

        var filesToCheck = isCompare
            ? new[] { compareJson, Path.Combine(fullDir, "ai-review.json"), Path.Combine(fullDir, "ai-review-log.jsonl") }
            : new[] { runEvidence, runMeta, runSummary, Path.Combine(fullDir, "ai-review.json"), Path.Combine(fullDir, "ai-review-log.jsonl") };

        long totalBytes = 0;
        foreach (string f in filesToCheck)
        {
            if (!File.Exists(f)) continue;
            if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0)
            {
                statusCode = 403;
                error = "Forbidden: symbolic link detected inside report directory.";
                return false;
            }
            totalBytes += new FileInfo(f).Length;
            if (totalBytes > MaxReportReadBytes)
            {
                statusCode = 413;
                error = "Report evidence exceeds the 50 MB server read limit.";
                return false;
            }
        }

        statusCode = 200;
        return true;
    }

    private string ValidateAndNormalizeOutputDirectory(string? rawOutput, string jobId)
    {
        var allowedRoots = GetAllowedOutputRoots();
        string defaultBenchmarksRoot = _hasExplicitWorkspace
            ? Path.Combine(_workspaceRoot, "benchmarks")
            : Path.Combine(_toolRoot, "benchmarks");
        if (string.IsNullOrWhiteSpace(rawOutput))
            return Path.Combine(defaultBenchmarksRoot, jobId);

        if (IsUncOrDevicePath(rawOutput) || HasParentTraversalSegment(rawOutput))
            throw new ArgumentException("OutputDirectory must be a safe path inside an allowed benchmarks root without '..' or UNC prefixes.");

        string candidate = Path.IsPathRooted(rawOutput)
            ? Path.GetFullPath(rawOutput)
            : Path.GetFullPath(Path.Combine(defaultBenchmarksRoot, rawOutput));

        if (!allowedRoots.Any(root => IsPathWithinRoot(candidate, root, allowExactRoot: false)))
            throw new ArgumentException("OutputDirectory must be a child folder inside an allowed benchmarks directory.");

        if (HasReparsePointInAncestors(candidate))
            throw new ArgumentException("OutputDirectory cannot traverse symbolic links or junctions.");

        if (Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any())
            throw new ArgumentException("Use a fresh output directory; existing evidence is not overwritten.");

        return candidate;
    }

    private bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        return string.Equals(host, $"127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, $"localhost:{Port}", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedOrigin(HttpListenerRequest req)
    {
        string? secFetchSite = req.Headers["Sec-Fetch-Site"];
        if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase))
            return false;

        string? origin = req.Headers["Origin"];
        if (string.IsNullOrEmpty(origin))
            return true;

        return string.Equals(origin, $"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin, $"http://localhost:{Port}", StringComparison.OrdinalIgnoreCase);
    }

    private bool TokensMatch(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        byte[] provided = Encoding.UTF8.GetBytes(candidate);
        return provided.Length == _tokenBytes.Length
            && CryptographicOperations.FixedTimeEquals(provided, _tokenBytes);
    }

    private static void ApplyCommonSecurityHeaders(HttpListenerResponse res, bool isSse = false)
    {
        res.Headers["Cache-Control"] = isSse ? "no-cache, no-store" : "no-store";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["X-Frame-Options"] = "DENY";
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken token)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        try
        {
            ApplyCommonSecurityHeaders(res);

            // Prevent DNS rebinding and cross-site requests on all routes
            if (!IsAllowedHost(req.Headers["Host"]))
            {
                await WriteJsonSafeAsync(res, 403, new { error = "Forbidden: invalid Host header." }, token).ConfigureAwait(false);
                return;
            }

            if (!IsAllowedOrigin(req))
            {
                await WriteJsonSafeAsync(res, 403, new { error = "Forbidden: cross-site request blocked." }, token).ConfigureAwait(false);
                return;
            }

            // Serve Studio SPA
            if (req.HttpMethod == "GET" && path == "/")
            {
                byte[] html = Encoding.UTF8.GetBytes(HtmlReporter.CreateStudioDocument(_token));
                res.StatusCode = 200;
                res.ContentType = "text/html; charset=utf-8";
                res.Headers["Content-Security-Policy"] = StudioCsp;
                res.ContentLength64 = html.Length;
                await res.OutputStream.WriteAsync(html, token).ConfigureAwait(false);
                res.Close();
                return;
            }

            // Require per-session token on ALL /api/* endpoints.
            // Only GET /api/events may authenticate via ?token= because EventSource cannot set custom headers.
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                bool allowQueryToken = req.HttpMethod == "GET" && path.Equals("/api/events", StringComparison.OrdinalIgnoreCase);
                string? providedToken = req.Headers["X-BenchmarkLab-Token"] ?? (allowQueryToken ? req.QueryString["token"] : null);
                if (!TokensMatch(providedToken))
                {
                    await WriteJsonSafeAsync(res, 401, new { error = "Unauthorized: missing or invalid session token." }, token).ConfigureAwait(false);
                    return;
                }
            }

            if (req.HttpMethod == "GET" && path == "/api/events")
            {
                await HandleSseAsync(res, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/capabilities")
            {
                string? target = req.QueryString["target"];
                if (!string.IsNullOrWhiteSpace(target) && !CapabilityDetector.IsSafeLocalTargetPath(target))
                {
                    await WriteJsonSafeAsync(res, 400, new { error = "Invalid target path: UNC, device, or unsafe paths are rejected." }, token).ConfigureAwait(false);
                    return;
                }
                bool desktop = string.Equals(req.QueryString["desktop"], "true", StringComparison.OrdinalIgnoreCase);
                var report = await CapabilityDetector.DetectAsync(target, _workspaceRoot, desktop, token).ConfigureAwait(false);
                await WriteJsonSafeAsync(res, 200, report, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/scenarios")
            {
                var list = ScenarioRegistry.GetAll().Select(s => new
                {
                    s.Id, s.Name, s.Description,
                    Category = s.Category.ToString(),
                    Module = s.Module.ToString(),
                    DesktopImpact = s.DesktopImpact.ToString(),
                    Methodology = s.Methodology.ToString(),
                    s.RequiredCapabilities, s.Tags, s.Parameters,
                    LightDuration = s.GetDurationSeconds(BenchmarkTier.Quick),
                    StandardDuration = s.GetDurationSeconds(BenchmarkTier.Standard),
                    FullDuration = s.GetDurationSeconds(BenchmarkTier.Endurance)
                }).ToList();
                await WriteJsonSafeAsync(res, 200, list, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/plan")
            {
                var cfg = await ReadBodyJsonAsync<BenchmarkRunConfig>(req, token).ConfigureAwait(false);
                if (cfg.AaControl) cfg.Command = "compare";
                if (!string.IsNullOrWhiteSpace(cfg.Target) && !CapabilityDetector.IsSafeLocalTargetPath(cfg.Target))
                    throw new ArgumentException("Invalid target path: UNC, device, or unsafe paths are rejected.");
                if (!string.IsNullOrWhiteSpace(cfg.Candidate) && !CapabilityDetector.IsSafeLocalTargetPath(cfg.Candidate))
                    throw new ArgumentException("Invalid candidate path: UNC, device, or unsafe paths are rejected.");
                if (!string.IsNullOrWhiteSpace(cfg.Baseline) && !CapabilityDetector.IsSafeLocalTargetPath(cfg.Baseline))
                    throw new ArgumentException("Invalid baseline path or name: UNC, device, or unsafe paths are rejected.");

                var plan = await BenchmarkExecutionService.BuildPlanAsync(cfg, true, token, _workspaceRoot).ConfigureAwait(false);
                BaselineRecommendation? baselineRecommendation = null;
                string? baselineMessage = null;
                if (string.Equals(plan.Mode, "run", StringComparison.OrdinalIgnoreCase))
                {
                    if (plan.Rounds >= 5
                        && !string.IsNullOrWhiteSpace(cfg.Target)
                        && string.IsNullOrWhiteSpace(cfg.GenericArgs)
                        && string.IsNullOrWhiteSpace(cfg.SaveBaseline)
                        && plan.Preconditions.Count > 0
                        && plan.Preconditions.All(p => p.Status == "Supported"))
                        baselineRecommendation = BaselineStore.FindCompatible(
                            cfg.Target, plan.Protocol, SystemEnvironmentInfo.CaptureCurrent(),
                            plan.Rounds, cfg.BaselineMaxAgeDays);

                    baselineMessage = baselineRecommendation is null
                        ? "暂无可直接对比的历史基线（需要同电脑、同配置且测满 5 轮以上的记录），本次将生成单版本报告。"
                        : $"找到可对比的历史基线：{baselineRecommendation.Version}（{baselineRecommendation.Name}）。使用它对比时只需运行当前版本，无需重跑旧版。";
                }
                await WriteJsonSafeAsync(res, 200, new
                {
                    plan,
                    cliCommand = cfg.BuildCliCommand(),
                    baselineRecommendation,
                    baselineMessage
                }, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/jobs/start")
            {
                var cfg = await ReadBodyJsonAsync<BenchmarkRunConfig>(req, token).ConfigureAwait(false);
                bool isCompare = string.Equals(cfg.Command, "compare", StringComparison.OrdinalIgnoreCase) || cfg.AaControl;
                if (isCompare) cfg.Command = "compare";
                string jobId = JobManager.NewJobId(isCompare ? "compare" : "run");
                cfg.OutputDirectory = ValidateAndNormalizeOutputDirectory(cfg.OutputDirectory, jobId);

                // Validate options, scenarios, targets, generic_process safety, and save-baseline synchronously BEFORE returning 202
                var (scenarios, profile, _, execOpts, _) = BenchmarkExecutionService.ResolveRequest(cfg, preview: false, isCompare: isCompare);
                bool usesStoredBaseline = ValidateTargetsUpfront(cfg, isCompare, scenarios);

                string? alreadyRunningId = null;
                lock (_activeJobLock)
                {
                    if (_activeJobId != null && _activeJobTask != null && !_activeJobTask.IsCompleted)
                    {
                        alreadyRunningId = _activeJobId;
                    }
                    else
                    {
                        _activeJobId = jobId;
                        _sessionOutputDirs[cfg.OutputDirectory] = 0;

                        // Persist initial Pending status BEFORE returning 202 so immediate GET /api/jobs never races with Task.Run startup
                        int sidesPerRound = !isCompare ? 1 : (cfg.AaControl || !usesStoredBaseline ? 2 : 1);
                        var pendingRecord = new JobStatusRecord
                        {
                            JobId = jobId,
                            Command = isCompare ? "compare" : "run",
                            State = JobState.Pending,
                            Target = (isCompare ? cfg.Candidate : cfg.Target) ?? string.Empty,
                            Baseline = isCompare && !cfg.AaControl ? cfg.Baseline : null,
                            Profile = profile.ToString(),
                            Suites = cfg.Suites is { Count: > 0 } ? new List<string>(cfg.Suites) : scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
                            Scenarios = scenarios.Select(s => s.Id).ToList(),
                            OutputDirectory = cfg.OutputDirectory,
                            CliCommand = cfg.BuildCliCommand(),
                            TotalRounds = execOpts.Rounds,
                            TotalSteps = execOpts.Rounds * scenarios.Count * sidesPerRound,
                            CurrentPhase = "Preparing"
                        };
                        JobManager.SaveJob(pendingRecord);

                        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                        _activeCancellation = cancellation;
                        _activeJobTask = Task.Run(() => ExecuteJobBackgroundAsync(cfg, isCompare, jobId, cancellation.Token));
                    }
                }

                if (alreadyRunningId != null)
                {
                    await WriteJsonSafeAsync(res, 409, new
                    {
                        error = $"Another benchmark job ('{alreadyRunningId}') is already running. Cancel it or wait until it finishes.",
                        activeJobId = alreadyRunningId
                    }, token).ConfigureAwait(false);
                    return;
                }

                await WriteJsonSafeAsync(res, 202, new { jobId, outputDirectory = cfg.OutputDirectory, cliCommand = cfg.BuildCliCommand() }, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/jobs")
            {
                await WriteJsonSafeAsync(res, 200, JobManager.ListJobs(60), token).ConfigureAwait(false);
                return;
            }

            const string cancelPrefix = "/api/jobs/";
            const string cancelSuffix = "/cancel";
            if (req.HttpMethod == "POST"
                && path.StartsWith(cancelPrefix, StringComparison.OrdinalIgnoreCase)
                && path.EndsWith(cancelSuffix, StringComparison.OrdinalIgnoreCase))
            {
                if (path.Length <= cancelPrefix.Length + cancelSuffix.Length)
                {
                    await WriteJsonSafeAsync(res, 400, new { error = "Missing job ID in cancel endpoint." }, token).ConfigureAwait(false);
                    return;
                }
                string id = Uri.UnescapeDataString(path[cancelPrefix.Length..^cancelSuffix.Length]).Trim();
                if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || id.Contains('\\') || id.Contains("..", StringComparison.Ordinal))
                {
                    await WriteJsonSafeAsync(res, 400, new { error = "Invalid job ID." }, token).ConfigureAwait(false);
                    return;
                }
                bool local = false;
                lock (_activeJobLock)
                {
                    if (_activeJobId == id && _activeCancellation != null)
                    {
                        _activeCancellation.Cancel();
                        local = true;
                    }
                }
                var (signaled, message) = local ? (true, "Cancellation requested.") : JobManager.RequestCancel(id);
                await WriteJsonSafeAsync(res, signaled ? 200 : 404, new { signaled, message }, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/history")
            {
                await WriteJsonSafeAsync(res, 200, ReportCatalog.Scan(GetAllowedReportRoots()), token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/report")
            {
                string? dir = req.QueryString["dir"];
                if (!TryValidateReportDirectory(dir, out string fullDir, out int errCode, out string errMsg))
                {
                    await WriteJsonSafeAsync(res, errCode, new { error = errMsg }, token).ConfigureAwait(false);
                    return;
                }

                // Pure in-memory read-only view JSON — ZERO disk writes on GET!
                string viewJson = ReviewPublisher.BuildReadOnlyViewJson(fullDir);
                byte[] bytes = Encoding.UTF8.GetBytes(viewJson);
                res.StatusCode = 200;
                res.ContentType = "application/json; charset=utf-8";
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
                res.Close();
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/report/publish")
            {
                var body = await ReadBodyJsonAsync<PublishReportRequest>(req, token).ConfigureAwait(false);
                if (!TryValidateReportDirectory(body.Dir, out string fullDir, out int errCode, out string errMsg))
                {
                    await WriteJsonSafeAsync(res, errCode, new { error = errMsg }, token).ConfigureAwait(false);
                    return;
                }

                var published = ReviewPublisher.Publish(fullDir, finalize: body.Finalize, exportCsv: body.ExportCsv);
                await WriteJsonSafeAsync(res, 200, published, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/baselines")
            {
                await WriteJsonSafeAsync(res, 200, BaselineStore.ListAll(), token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path.StartsWith("/api/baselines/", StringComparison.OrdinalIgnoreCase))
            {
                string name = Uri.UnescapeDataString(path["/api/baselines/".Length..]).Trim();
                if (!IsValidStoredBaselineName(name))
                {
                    await WriteJsonSafeAsync(res, 400, new { error = "Invalid baseline name." }, token).ConfigureAwait(false);
                    return;
                }
                var baseline = BaselineStore.Load(name, allowFilePath: false);
                if (baseline == null)
                {
                    await WriteJsonSafeAsync(res, 404, new { error = $"Baseline '{name}' not found." }, token).ConfigureAwait(false);
                    return;
                }
                await WriteJsonSafeAsync(res, 200, baseline, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "DELETE" && path.StartsWith("/api/baselines/", StringComparison.OrdinalIgnoreCase))
            {
                string name = Uri.UnescapeDataString(path["/api/baselines/".Length..]).Trim();
                if (!IsValidStoredBaselineName(name))
                {
                    await WriteJsonSafeAsync(res, 400, new { error = "Invalid baseline name." }, token).ConfigureAwait(false);
                    return;
                }
                bool deleted = BaselineStore.Delete(name);
                await WriteJsonSafeAsync(res, deleted ? 200 : 404, new { deleted, name }, token).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/shutdown")
            {
                await WriteJsonSafeAsync(res, 200, new { ok = true, message = "Shutting down Studio server." }, token).ConfigureAwait(false);
                try { _shutdownCts.Cancel(); } catch { }
                return;
            }

            await WriteJsonSafeAsync(res, 404, new { error = "Endpoint not found." }, token).ConfigureAwait(false);
        }
        catch (PayloadTooLargeException ex)
        {
            await WriteJsonSafeAsync(res, 413, new { error = ex.Message }, token).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteJsonSafeAsync(res, 400, new { error = "Malformed JSON request body: " + ex.Message }, token).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteJsonSafeAsync(res, 400, new { error = ex.Message }, token).ConfigureAwait(false);
        }
        catch (FileNotFoundException ex)
        {
            await WriteJsonSafeAsync(res, 404, new { error = ex.Message }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { res.Abort(); } catch { }
        }
        catch (Exception ex)
        {
            await WriteJsonSafeAsync(res, 500, new { error = ex.Message }, token).ConfigureAwait(false);
        }
    }

    private static bool IsValidStoredBaselineName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        if (trimmed is "." or "..") return false;
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains("..", StringComparison.Ordinal))
            return false;
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        return true;
    }

    private static void ValidateGenericProcessSafetyUpfront(IReadOnlyList<IBenchmarkScenario> scenarios, string executablePath, string role)
    {
        if (!scenarios.Any(s => s.Id.Equals("generic_process", StringComparison.OrdinalIgnoreCase)))
            return;

        var info = CapabilityDetector.InspectTarget(executablePath);
        if (info.IsSonicRoute)
            throw new ArgumentException($"Refusing to run unisolated 'generic_process' against SonicRoute {role} '{Path.GetFileName(executablePath)}': generic_process would touch production %LocalAppData%\\SonicRoute or collide with running instances. Use isolated SonicRoute scenarios instead.");
    }

    private static bool ValidateTargetsUpfront(BenchmarkRunConfig cfg, bool isCompare, IReadOnlyList<IBenchmarkScenario> scenarios)
    {
        bool requiresTarget = scenarios.Any(s => s.RequiresTargetExecutable);

        if (!isCompare)
        {
            if (string.IsNullOrWhiteSpace(cfg.Target))
            {
                if (requiresTarget)
                    throw new ArgumentException("Missing required option '--target <path>'.");
                if (!string.IsNullOrWhiteSpace(cfg.SaveBaseline))
                    throw new ArgumentException("Option '--save-baseline' requires '--target <path>'.");
                return false;
            }
            if (!CapabilityDetector.IsSafeLocalTargetPath(cfg.Target))
                throw new ArgumentException("Target path is not a safe local executable path.");
            if (!File.Exists(cfg.Target))
                throw new FileNotFoundException("Target executable not found.", cfg.Target);
            ValidateGenericProcessSafetyUpfront(scenarios, cfg.Target, "target");

            if (!string.IsNullOrWhiteSpace(cfg.SaveBaseline))
            {
                if (!IsValidStoredBaselineName(cfg.SaveBaseline))
                    throw new ArgumentException("Invalid baseline name: " + cfg.SaveBaseline);
                if (BaselineStore.Load(cfg.SaveBaseline, allowFilePath: false) != null)
                    throw new ArgumentException("Baseline capture already exists; choose a new immutable name: " + cfg.SaveBaseline.Trim());
            }
            return false;
        }

        if (string.IsNullOrWhiteSpace(cfg.Candidate))
        {
            if (requiresTarget)
                throw new ArgumentException("Missing required option '--candidate <path>'.");
        }
        else
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(cfg.Candidate))
                throw new ArgumentException("Candidate path is not a safe local executable path.");
            if (!File.Exists(cfg.Candidate))
                throw new FileNotFoundException("Candidate executable not found.", cfg.Candidate);
            ValidateGenericProcessSafetyUpfront(scenarios, cfg.Candidate, "candidate");
        }

        if (!cfg.AaControl)
        {
            if (string.IsNullOrWhiteSpace(cfg.Baseline))
            {
                if (requiresTarget)
                    throw new ArgumentException("Missing required option '--baseline <path|name>'.");
                return false;
            }

            // Always block UNC, Win32 device, wildcard, and unsafe paths BEFORE probing BaselineStore or File.Exists
            if (!CapabilityDetector.IsSafeLocalTargetPath(cfg.Baseline))
                throw new ArgumentException("Baseline path is neither a saved baseline name nor a safe local executable path.");

            if (IsValidStoredBaselineName(cfg.Baseline) && BaselineStore.Load(cfg.Baseline, allowFilePath: false) != null)
                return true;

            if (!File.Exists(cfg.Baseline))
                throw new FileNotFoundException("Baseline executable or saved baseline not found.", cfg.Baseline);

            if (cfg.Baseline.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                if (BaselineStore.Load(cfg.Baseline, allowFilePath: true) == null)
                    throw new ArgumentException("Baseline JSON file is not a valid BenchmarkLab StoredBaseline.");
                return true;
            }

            ValidateGenericProcessSafetyUpfront(scenarios, cfg.Baseline, "baseline");
        }

        return false;
    }

    private async Task ExecuteJobBackgroundAsync(BenchmarkRunConfig cfg, bool isCompare, string jobId, CancellationToken token)
    {
        try
        {
            if (isCompare)
                await BenchmarkExecutionService.ExecuteCompareAsync(cfg, null, false, token, jobId, _workspaceRoot).ConfigureAwait(false);
            else
                await BenchmarkExecutionService.ExecuteRunAsync(cfg, null, false, token, jobId, _workspaceRoot).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var rec = JobManager.LoadJob(jobId);
            if (rec != null && rec.State is JobState.Pending or JobState.Running)
            {
                JobManager.MutateAndSave(rec, r =>
                {
                    r.State = r.CompletedSteps > 0 ? JobState.Partial : JobState.Canceled;
                    r.CurrentPhase = "Done";
                    r.ExitCode ??= 130;
                    r.Verdict ??= r.State == JobState.Partial ? "PARTIAL_CANCELED" : "CANCELED";
                    r.CompletedUtc ??= DateTime.UtcNow;
                });
            }
        }
        catch (Exception ex)
        {
            var rec = JobManager.LoadJob(jobId) ?? new JobStatusRecord
            {
                JobId = jobId,
                Command = isCompare ? "compare" : "run",
                Target = (isCompare ? cfg.Candidate : cfg.Target) ?? string.Empty,
                Baseline = isCompare ? cfg.Baseline : null,
                OutputDirectory = cfg.OutputDirectory ?? string.Empty
            };
            JobManager.MutateAndSave(rec, r =>
            {
                if (r.State is not (JobState.Canceled or JobState.Partial))
                {
                    r.State = JobState.Failed;
                    r.ErrorMessage = ex.Message;
                    r.CurrentPhase = "Done";
                    r.ExitCode ??= 3;
                    r.CompletedUtc = DateTime.UtcNow;
                }
            });
        }
        finally
        {
            lock (_activeJobLock)
            {
                if (string.Equals(_activeJobId, jobId, StringComparison.OrdinalIgnoreCase))
                {
                    _activeJobId = null;
                    _activeCancellation?.Dispose();
                    _activeCancellation = null;
                }
            }
        }
    }

    private void ProbeExistingSseClients()
    {
        if (_sseClients.IsEmpty) return;
        foreach (var kv in _sseClients)
        {
            if (!kv.Value.Channel.Writer.TryWrite(": sync\n\n"))
            {
                _sseClients.TryRemove(kv.Key, out _);
            }
        }
    }

    private async Task HandleSseAsync(HttpListenerResponse res, CancellationToken token)
    {
        // Event-driven dead-socket flush (zero idle timers): prompt existing idle loops to write a comment frame so closed tabs self-remove
        ProbeExistingSseClients();
        if (_sseClients.Count >= MaxSseClients)
        {
            try { await Task.Delay(30, token).ConfigureAwait(false); } catch { }
            while (_sseClients.Count >= MaxSseClients)
            {
                var oldest = _sseClients.OrderBy(kv => kv.Value.ConnectedUtc).FirstOrDefault();
                if (oldest.Key == null) break;
                if (_sseClients.TryRemove(oldest.Key, out var evicted))
                {
                    evicted.Channel.Writer.TryComplete();
                    try { evicted.Cts.Cancel(); } catch { }
                }
            }
        }

        string id = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxSseQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var client = new SseClient(channel, clientCts, DateTime.UtcNow);
        if (!_sseClients.TryAdd(id, client))
        {
            await WriteJsonSafeAsync(res, 503, new { error = "Unable to register SSE stream." }, token).ConfigureAwait(false);
            return;
        }

        ApplyCommonSecurityHeaders(res, isSse: true);
        res.StatusCode = 200;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.SendChunked = true;

        try
        {
            byte[] hello = Encoding.UTF8.GetBytes("event: connected\ndata: {\"ok\":true}\n\n");
            await res.OutputStream.WriteAsync(hello, clientCts.Token).ConfigureAwait(false);
            await res.OutputStream.FlushAsync(clientCts.Token).ConfigureAwait(false);

            await foreach (string frame in channel.Reader.ReadAllAsync(clientCts.Token).ConfigureAwait(false))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(frame);
                await res.OutputStream.WriteAsync(bytes, clientCts.Token).ConfigureAwait(false);
                await res.OutputStream.FlushAsync(clientCts.Token).ConfigureAwait(false);
            }
        }
        catch { }
        finally
        {
            _sseClients.TryRemove(id, out _);
            channel.Writer.TryComplete();
            try { res.Close(); } catch { }
        }
    }

    private void BroadcastSse(string eventType, object payload)
    {
        if (_sseClients.IsEmpty) return;
        string serialized;
        try { serialized = JsonSerializer.Serialize(payload, BenchmarkJson.CompactOptions); }
        catch { return; }

        string frame = $"event: {eventType}\ndata: {serialized}\n\n";
        foreach (var kv in _sseClients)
        {
            if (!kv.Value.Channel.Writer.TryWrite(frame))
            {
                _sseClients.TryRemove(kv.Key, out _);
            }
        }
    }

    private void StopAllSse()
    {
        foreach (var kv in _sseClients.ToArray())
        {
            _sseClients.TryRemove(kv.Key, out _);
            kv.Value.Channel.Writer.TryComplete();
            try { kv.Value.Cts.Cancel(); } catch { }
        }
    }

    private static async Task<T> ReadBodyJsonAsync<T>(HttpListenerRequest req, CancellationToken token)
    {
        if (req.ContentLength64 > MaxRequestBodyBytes)
            throw new PayloadTooLargeException($"Request body exceeds {MaxRequestBodyBytes} bytes limit.");

        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        while (true)
        {
            int read = await req.InputStream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxRequestBodyBytes)
                throw new PayloadTooLargeException($"Request body exceeds {MaxRequestBodyBytes} bytes limit.");
            ms.Write(buffer, 0, read);
        }

        string body = (req.ContentEncoding ?? Encoding.UTF8).GetString(ms.ToArray());
        if (string.IsNullOrWhiteSpace(body))
            throw new ArgumentException("Empty JSON request body.");

        return JsonSerializer.Deserialize<T>(body, BenchmarkJson.DefaultOptions)
            ?? throw new ArgumentException("Invalid JSON request body.");
    }

    private static async Task WriteJsonSafeAsync(HttpListenerResponse res, int statusCode, object payload, CancellationToken token)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, BenchmarkJson.CompactOptions));
            res.StatusCode = statusCode;
            res.ContentType = "application/json; charset=utf-8";
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
            res.Close();
        }
        catch
        {
            try { res.Abort(); } catch { }
        }
    }

    private static int FindAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    public void Dispose()
    {
        JobManager.UnregisterEventListener(_eventListenerId);
        try { _shutdownCts.Cancel(); } catch { }
        StopAllSse();
        try { if (_listener.IsListening) _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        _shutdownCts.Dispose();
    }

    private sealed class PublishReportRequest
    {
        public string? Dir { get; set; }
        public bool Finalize { get; set; }
        public bool ExportCsv { get; set; }
    }
}
