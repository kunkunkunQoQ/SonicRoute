using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Helpers;

namespace SonicRoute.BenchmarkLab.Scenarios;

public sealed class SonicRouteSandbox : IDisposable
{
    public string SandboxPath { get; }
    public string InstanceId { get; } = "Bench_" + Guid.NewGuid().ToString("N");
    public Dictionary<string, string> EnvironmentVariables { get; } = new();
    public bool ReadinessVerified => _verifiedProcessId.HasValue;
    public bool NativeControlAvailable { get; private set; }
    public string MissingTarget => "SRBenchMissing_" + InstanceId;
    public string? ResolvedEdition => _resolvedEdition;

    private readonly Dictionary<int, string> _ruleIds = new();
    private readonly OwnedTestDirectory _ownedDirectory;
    private readonly string _userSid;
    private readonly int _sessionId;
    private bool _disposed;
    private int _revision;
    private int? _verifiedProcessId;
    private string _lastRuleName = "";
    private volatile string? _resolvedEdition;
    private string? _cachedExePath;
    private string[]? _cachedEditionCandidates;

    public SonicRouteSandbox(string? customBasePath = null, bool enableCandidateMetrics = true, bool experimentalEndpointLoopback = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        _userSid = identity.User?.Value ?? throw new InvalidOperationException("Unable to determine current Windows user SID.");
        using var currentProcess = Process.GetCurrentProcess();
        _sessionId = currentProcess.SessionId;

        _ownedDirectory = new OwnedTestDirectory("Bench", customBasePath, InstanceId);
        SandboxPath = _ownedDirectory.DirectoryPath;
        Directory.CreateDirectory(Path.Combine(SandboxPath, "Automation"));
        EnvironmentVariables["SONICROUTE_DATA_DIRECTORY"] = SandboxPath;
        EnvironmentVariables["SONICROUTE_INSTANCE_ID"] = InstanceId;
        EnvironmentVariables["SONICROUTE_DISABLE_DEFAULT_HOTKEYS"] = "1";
        EnvironmentVariables["SONICROUTE_CANDIDATE_ROOT"] = null!;
        EnvironmentVariables["SONICROUTE_CANDIDATE_ID"] = null!;
        EnvironmentVariables["SONICROUTE_TEST_ADB_LOOPBACK_PORT"] = null!;
        if (enableCandidateMetrics) EnvironmentVariables["SONICROUTE_CANDIDATE_METRICS"] = "1";

        WriteConfig(new
        {
            Language = "en-US",
            AutoStart = false,
            AutoStartStore = false,
            // Compatibility with older targets. Current builds read StartPanelOnStart.
            StartMinimized = true,
            StartPanelOnStart = false,
            AutoCheckUpdates = false,
            ThemeMode = "light",
            Accent = "blue",
            ExperimentalMode = true,
            ExperimentalEndpointLoopback = experimentalEndpointLoopback,
            ExecutionHistoryEnabled = true,
            BackgroundPollingFallbackEnabled = false,
            TrayWheelPaused = true,
            Hotkeys = new Dictionary<string, string>()
        });
    }

    public SonicRouteControlClient CreateControlClient(string executablePath) => new(InstanceId, executablePath);

    public void ResetReadiness()
    {
        _verifiedProcessId = null;
        NativeControlAvailable = false;
    }

    public void MarkNativeControlAvailable() => NativeControlAvailable = true;

    public void WriteConfig(object configObject) =>
        File.WriteAllText(Path.Combine(SandboxPath, "config.json"), JsonSerializer.Serialize(configObject, BenchmarkJson.DefaultOptions));

    public void WriteConfigRaw(string rawJson)
    {
        string dst = Path.Combine(SandboxPath, "config.json");
        string tmp = dst + ".tmp";
        File.WriteAllText(tmp, rawJson, new UTF8Encoding(false));
        File.Move(tmp, dst, overwrite: true);
    }

    public void WriteRawRuleFile(string fileName, string rawJson)
    {
        string directory = Path.Combine(SandboxPath, "Automation");
        Directory.CreateDirectory(directory);
        string safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
            throw new ArgumentException("Invalid rule filename.", nameof(fileName));
        string dst = Path.Combine(directory, safeName);
        string tmp = dst + ".tmp";
        File.WriteAllText(tmp, rawJson, new UTF8Encoding(false));
        File.Move(tmp, dst, overwrite: true);
    }

    public void PopulateRules(int count, string triggerAppName = "SRBenchAbsentTarget", int triggerType = 1, int delayMs = 0, string? hotkey = null)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        string directory = Path.Combine(SandboxPath, "Automation");
        foreach (int key in _ruleIds.Keys.Where(i => i > count).ToArray())
        {
            string file = Path.Combine(directory, $"Benchmark_Rule_{key:D4}.json");
            if (File.Exists(file)) File.Delete(file);
            _ruleIds.Remove(key);
        }
        _revision++;
        int firstKey = 9;
        if (hotkey != null && int.TryParse(hotkey[(hotkey.LastIndexOf('F') + 1)..], out var parsed) && parsed is >= 9 and <= 12) firstKey = parsed;
        for (int i = 1; i <= count; i++)
        {
            if (!_ruleIds.ContainsKey(i)) _ruleIds[i] = Guid.NewGuid().ToString("N");
            _lastRuleName = $"Benchmark Rule {i:D4} revision {_revision:D4}";
            var rule = new
            {
                Id = _ruleIds[i],
                Name = _lastRuleName,
                Enabled = true,
                Trigger = triggerType,
                TriggerApp = Path.GetFileNameWithoutExtension(triggerAppName),
                Hotkey = triggerType == 0 ? $"Ctrl+Alt+Shift+F{9 + (firstKey - 9 + i - 1) % 4}" : "",
                ScheduleMode = 1,
                ScheduleTime = DateTime.Now.AddMinutes(10 + i + _revision % 5).ToString("HH:mm", CultureInfo.InvariantCulture),
                Action = 4,
                TargetApp = MissingTarget,
                Volume = 50,
                DelayMs = delayMs,
                Actions = new[] { new { Action = 4, TargetApp = MissingTarget, Volume = 50, DelayMs = delayMs } }
            };
            string destination = Path.Combine(directory, $"Benchmark_Rule_{i:D4}.json");
            string temporary = destination + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(rule, BenchmarkJson.DefaultOptions));
            File.Move(temporary, destination, overwrite: true);
        }
    }

    public string LastRuleName => _lastRuleName;

    public async Task<string?> RequestRuleAsync(ProcessMonitor monitor, string selector, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var pipe = await ConnectEditionPipeAsync(monitor, timeout.Token).ConfigureAwait(false);
        if (!NativeMethods.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != monitor.ProcessId)
            throw new InvalidDataException("Readiness endpoint does not belong to the owned target process.");
        byte[] request = Encoding.UTF8.GetBytes(selector);
        await pipe.WriteAsync(BitConverter.GetBytes(request.Length), timeout.Token).ConfigureAwait(false);
        await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
        byte[] prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, timeout.Token).ConfigureAwait(false);
        int size = BitConverter.ToInt32(prefix);
        if (size < 1 || size > 16384) throw new InvalidDataException("Invalid readiness reply.");
        byte[] reply = new byte[size];
        await pipe.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(reply);
        return document.RootElement.GetProperty("Code").GetString();
    }

    private string[] ResolveEditionCandidates(string executablePath)
    {
        if (_resolvedEdition != null) return [_resolvedEdition];
        if (_cachedEditionCandidates != null && string.Equals(_cachedExePath, executablePath, StringComparison.OrdinalIgnoreCase))
            return _cachedEditionCandidates;

        string? description = null;
        try { description = FileVersionInfo.GetVersionInfo(executablePath).FileDescription; } catch { }
        string fileName = Path.GetFileName(executablePath);
        _cachedExePath = executablePath;
        _cachedEditionCandidates = description?.Contains("Legacy", StringComparison.OrdinalIgnoreCase) == true
            || fileName.Contains("Legacy", StringComparison.OrdinalIgnoreCase)
            ? ["Legacy"]
            : description?.Contains("Lite", StringComparison.OrdinalIgnoreCase) == true
                || fileName.Contains("Lite", StringComparison.OrdinalIgnoreCase)
                ? ["Lite"]
                : string.Equals(description?.Trim(), "SonicRoute", StringComparison.OrdinalIgnoreCase)
                    ? ["Full"]
                    : ["Full", "Lite"];
        return _cachedEditionCandidates;
    }

    private async Task<NamedPipeClientStream> ConnectEditionPipeAsync(ProcessMonitor monitor, CancellationToken timeoutToken)
    {
        string[] candidates = ResolveEditionCandidates(monitor.Process.StartInfo.FileName);

        while (true)
        {
            timeoutToken.ThrowIfCancellationRequested();
            if (monitor.Process.HasExited)
                throw new InvalidOperationException($"Target process (PID {monitor.ProcessId}) exited before pipe readiness (exit code {monitor.Process.ExitCode}).");

            int sliceMs = candidates.Length == 1 ? 20 : 15;
            foreach (string candidate in candidates)
            {
                string pipeName = $"SonicRoute.RuleCommand.{InstanceId}_{candidate}.{_sessionId}.{_userSid}";
                var candidatePipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await candidatePipe.ConnectAsync(sliceMs, timeoutToken).ConfigureAwait(false);
                    _resolvedEdition = candidate;
                    return candidatePipe;
                }
                catch (TimeoutException) { candidatePipe.Dispose(); }
                catch { candidatePipe.Dispose(); throw; }
            }
        }
    }

    public async Task VerifyReadyAsync(ProcessMonitor monitor, CancellationToken token)
    {
        if (_verifiedProcessId == monitor.ProcessId) return;
        try
        {
            if (await RequestRuleAsync(monitor, "Benchmark_Missing_" + Guid.NewGuid().ToString("N"), token).ConfigureAwait(false) != "rule_not_found")
                throw new InvalidDataException("Isolated endpoint did not confirm readiness.");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Isolated SonicRoute command readiness was not confirmed. Automatic SonicRoute scenarios require v1.25+ isolation support; older clients or a mutex collision cannot be reported as a valid run.", error);
        }
        _verifiedProcessId = monitor.ProcessId;
    }

    public async Task<HostStatusSnapshot?> TryProbeNativeStatusAsync(SonicRouteControlClient control, ProcessMonitor monitor, CancellationToken token)
    {
        var (status, _) = await control.TryGetStatusAsync(monitor.ProcessId, token, 1500).ConfigureAwait(false);
        if (status != null && status.Pid == monitor.ProcessId
            && string.Equals(Path.TrimEndingDirectorySeparator(status.DataDirectory), Path.TrimEndingDirectorySeparator(SandboxPath), StringComparison.OrdinalIgnoreCase))
        {
            NativeControlAvailable = true;
            return status;
        }
        return null;
    }

    public static void AttachGcTelemetry(ProcessMetricSummary summary, HostStatusSnapshot? start, HostStatusSnapshot? end)
    {
        if (start == null || end == null) return;
        if (!start.CountersPresent || !end.CountersPresent || start.Pid <= 0 || start.Pid != end.Pid ||
            start.Allocated < 0 || end.Allocated < start.Allocated || end.Gen0 < start.Gen0 || end.Gen1 < start.Gen1 ||
            end.Gen2 < start.Gen2 || end.Messages < start.Messages || end.Dispatches < start.Dispatches ||
            end.TimerFires < start.TimerFires || end.SystemEvents < start.SystemEvents ||
            start.RequestQpc <= 0 || start.ResponseQpc < start.RequestQpc || end.RequestQpc <= start.ResponseQpc ||
            end.ResponseQpc < end.RequestQpc)
        {
            summary.ManagedMemoryNotes = "Unmeasured: incomplete/reset NativeControl counters or invalid QPC brackets.";
            return;
        }
        double min = (end.RequestQpc - start.ResponseQpc) / (double)Stopwatch.Frequency;
        double max = (end.ResponseQpc - start.RequestQpc) / (double)Stopwatch.Frequency;
        double duration = (min + max) / 2;
        long allocDelta = end.Allocated - start.Allocated;
        summary.GcTelemetry = new GcTelemetrySummary
        {
            Available = true,
            Source = "NativeControl.status",
            WindowSeconds = duration,
            BoundaryUncertaintyMs = (max - min) * 500,
            StartAllocatedBytes = start.Allocated,
            EndAllocatedBytes = end.Allocated,
            AllocatedBytesPerSecond = allocDelta / duration,
            StartManagedHeapBytes = start.ManagedHeap,
            EndManagedHeapBytes = end.ManagedHeap,
            LastGcHeapBytes = end.LastGcHeap,
            Gen0CollectionsDelta = end.Gen0 - start.Gen0,
            Gen1CollectionsDelta = end.Gen1 - start.Gen1,
            Gen2CollectionsDelta = end.Gen2 - start.Gen2,
            UiMessagesDelta = end.Messages - start.Messages,
            UiDispatchesDelta = end.Dispatches - start.Dispatches,
            TimerFiresDelta = end.TimerFires - start.TimerFires,
            SystemEventsDelta = end.SystemEvents - start.SystemEvents
        };
        summary.ManagedMemoryNotes = $"Measured via NativeControl.status: Allocated Δ={allocDelta:N0} B ({allocDelta / duration / 1024:F1} KB/s), ManagedHeap={end.ManagedHeap / 1024.0 / 1024.0:F2} MB, GC Δ(0/1/2)={summary.GcTelemetry.Gen0CollectionsDelta}/{summary.GcTelemetry.Gen1CollectionsDelta}/{summary.GcTelemetry.Gen2CollectionsDelta}.";
    }

    public async Task<ExitReceiptSnapshot?> ShutdownCleanlyAsync(SonicRouteControlClient? control, ProcessMonitor monitor, CancellationToken token)
    {
        if (control != null && NativeControlAvailable && !monitor.Process.HasExited && !token.IsCancellationRequested)
        {
            bool clean = await control.TryRequestCleanExitAsync(monitor.Process, token, 5000).ConfigureAwait(false);
            if (clean && monitor.Process.HasExited && monitor.Process.ExitCode == 0) return SonicRouteControlClient.ReadExitReceipt(SandboxPath, monitor.ProcessId);
        }
        monitor.Kill();
        monitor.WaitForExit(3000);
        return null;
    }

    public async Task<bool> VerifyReloadAsync(ProcessMonitor monitor, CancellationToken token)
    {
        if (_lastRuleName.Length == 0) return false;
        var code = await RequestRuleAsync(monitor, _lastRuleName, token).ConfigureAwait(false);
        return code == "step_failed";
    }

    public JsonElement[] ReadHistory()
    {
        string directory = Path.Combine(SandboxPath, "ExecutionHistory");
        if (!Directory.Exists(directory)) return Array.Empty<JsonElement>();
        var entries = new List<JsonElement>();
        foreach (string file in Directory.EnumerateFiles(directory, "*.jsonl", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("RuleId", out var id) && _ruleIds.Values.Contains(id.GetString()))
                        entries.Add(doc.RootElement.Clone());
                }
                catch (JsonException) { }
            }
        }
        return entries.ToArray();
    }

    public object CaptureEvidence() => new
    {
        ReadinessVerified,
        NativeControlAvailable,
        Rules = Directory.GetFiles(Path.Combine(SandboxPath, "Automation"), "*.json").Select(File.ReadAllText).ToArray(),
        History = ReadHistory()
    };

    public string CreateProbeExecutable(string? prefix = null)
    {
        string directory = Path.Combine(SandboxPath, "probe_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(directory);
        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory))
            if (new[] { ".exe", ".dll", ".json", ".config" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        string stem = (prefix ?? "SRB_") + InstanceId[6..] + "_" + Guid.NewGuid().ToString("N")[..4];
        string probe = Path.Combine(directory, stem + ".exe");
        File.Move(Path.Combine(directory, "SonicRoute.BenchmarkLab.exe"), probe);
        return probe;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ownedDirectory.Dispose();
    }
}
