using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SonicRoute.BenchmarkLab.Core;

public enum JobState
{
    Pending,
    Running,
    Completed,
    Failed,
    Canceled,
    Partial
}

public sealed class LiveMetricPoint
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public double? CpuPercentPerCore { get; set; }
    public double PrivateMb { get; set; }
    public double WorkingSetMb { get; set; }
    public int Handles { get; set; }
    public int Threads { get; set; }
}

public sealed class JobStatusRecord
{
    public string JobId { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty; // run | compare
    public JobState State { get; set; } = JobState.Pending;
    public int OwnerPid { get; set; }
    public DateTime OwnerProcessStartUtc { get; set; }
    public bool ProcessAlive { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; set; }

    public string Target { get; set; } = string.Empty;
    public string? Baseline { get; set; }
    public string Profile { get; set; } = string.Empty;
    public List<string> Suites { get; set; } = new();
    public List<string> Scenarios { get; set; } = new();
    public string OutputDirectory { get; set; } = string.Empty;
    public string CliCommand { get; set; } = string.Empty;

    public int TotalSteps { get; set; }
    public int CompletedSteps { get; set; }
    public double ProgressPercent => TotalSteps > 0 ? Math.Round(Math.Clamp((double)CompletedSteps / TotalSteps * 100.0, 0, 100), 1) : 0;
    public int CurrentRound { get; set; }
    public int TotalRounds { get; set; }
    public string CurrentScenario { get; set; } = string.Empty;
    public string CurrentSide { get; set; } = string.Empty;
    public string CurrentPhase { get; set; } = string.Empty; // Preparing | Warmup | Measuring | Cooldown | Reporting | Done
    public int? ExitCode { get; set; }
    public string? Verdict { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ReportHtmlPath { get; set; }
    public LiveMetricPoint? LatestMetric { get; set; }
    public List<string> RecentLogs { get; set; } = new();
}

/// <summary>
/// Deterministic lease owning an active job's linked CancellationTokenSource,
/// cross-process named EventWaitHandle, and ThreadPool RegisteredWaitHandle.
/// Guarantees zero kernel handle leaks whether the job succeeds, fails, or cancels.
/// </summary>
public sealed class JobCancellationLease : IDisposable
{
    private readonly string _jobId;
    private readonly CancellationTokenSource _cts;
    private readonly EventWaitHandle? _cancelEvent;
    private readonly RegisteredWaitHandle? _registeredWait;
    private readonly Action<string, CancellationTokenSource> _onDisposeRemove;
    private int _disposed;

    internal JobCancellationLease(
        string jobId,
        CancellationTokenSource cts,
        EventWaitHandle? cancelEvent,
        RegisteredWaitHandle? registeredWait,
        Action<string, CancellationTokenSource> onDisposeRemove)
    {
        _jobId = jobId;
        _cts = cts;
        _cancelEvent = cancelEvent;
        _registeredWait = registeredWait;
        _onDisposeRemove = onDisposeRemove;
    }

    public CancellationToken Token => _cts.Token;
    public bool IsCancellationRequested => _cts.IsCancellationRequested;

    public void Cancel()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _onDisposeRemove(_jobId, _cts); } catch { }
        try { _registeredWait?.Unregister(null); } catch { }
        try { _cancelEvent?.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>
/// Unified job tracking &amp; cross-process safe cancellation manager shared by CLI and Studio UI.
/// Uses atomic JSON files under state/jobs/ and named Windows EventWaitHandle for zero-polling cancellation.
/// </summary>
public static class JobManager
{
    private static readonly ConcurrentDictionary<string, CancellationTokenSource> InProcessCts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Action<string, object>> EventSubscribers = new();
    private static readonly object[] JobLocks = Enumerable.Range(0, 32).Select(_ => new object()).ToArray();
    private static readonly DateTime CurrentProcessStartUtc = CaptureCurrentProcessStartUtc();

    private static DateTime CaptureCurrentProcessStartUtc()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            return p.StartTime.ToUniversalTime();
        }
        catch { return DateTime.UtcNow; }
    }

    public static string StateDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR");
            string root = !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir
                : Path.Combine(BenchmarkJson.ResolveDefaultStateRoot(), "jobs");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string NewJobId(string prefix = "job") =>
        $"{prefix}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";

    public static string CancelEventName(string jobId) =>
        $"Local\\SonicRoute.BenchmarkLab.Cancel.{SanitizeObjectName(jobId)}";

    public static string RegisterEventListener(Action<string, object> callback)
    {
        string id = Guid.NewGuid().ToString("N");
        EventSubscribers[id] = callback;
        return id;
    }

    public static void UnregisterEventListener(string id) => EventSubscribers.TryRemove(id, out _);

    public static void PublishEvent(string eventType, object payload)
    {
        foreach (var sub in EventSubscribers.Values)
        {
            try { sub(eventType, payload); } catch { }
        }
    }

    public static JobCancellationLease CreateJobCancellation(string jobId, CancellationToken parentToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        EventWaitHandle? evt = null;
        RegisteredWaitHandle? reg = null;

        try
        {
            InProcessCts[jobId] = linked;
            // Cross-process named EventWaitHandle so `SonicRoute.BenchmarkLab cancel --job <id>` works cleanly.
            evt = new EventWaitHandle(false, EventResetMode.ManualReset, CancelEventName(jobId));
            reg = ThreadPool.RegisterWaitForSingleObject(evt, (_, timedOut) =>
            {
                if (!timedOut)
                {
                    try { linked.Cancel(); } catch (ObjectDisposedException) { } catch { }
                }
            }, null, -1, executeOnlyOnce: true);

            return new JobCancellationLease(jobId, linked, evt, reg, static (id, cts) =>
            {
                InProcessCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(id, cts));
            });
        }
        catch
        {
            InProcessCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(jobId, linked));
            try { reg?.Unregister(null); } catch { }
            try { evt?.Dispose(); } catch { }
            try { linked.Dispose(); } catch { }
            throw;
        }
    }

    public static void AppendLog(JobStatusRecord record, string line)
    {
        lock (GetJobLock(record.JobId))
        {
            record.RecentLogs.Add(line);
            if (record.RecentLogs.Count > 120)
                record.RecentLogs.RemoveRange(0, record.RecentLogs.Count - 120);
        }
    }

    public static void UpdateLatest(JobStatusRecord record, LiveMetricPoint point)
    {
        lock (GetJobLock(record.JobId)) record.LatestMetric = point;
    }

    public static void MutateAndSave(JobStatusRecord record, Action<JobStatusRecord> mutate)
    {
        JobStatusRecord snapshot;
        lock (GetJobLock(record.JobId))
        {
            mutate(record);
            snapshot = PrepareAndSnapshotLocked(record);
            PersistSnapshot(snapshot);
        }
        PublishEvent("job_status", snapshot);
    }

    public static void SaveJob(JobStatusRecord record)
    {
        JobStatusRecord snapshot;
        lock (GetJobLock(record.JobId))
        {
            snapshot = PrepareAndSnapshotLocked(record);
            PersistSnapshot(snapshot);
        }
        PublishEvent("job_status", snapshot);
    }

    public static JobStatusRecord? LoadJob(string jobId)
    {
        string path = Path.Combine(StateDirectory, $"{SanitizeFileName(jobId)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            var rec = JsonSerializer.Deserialize<JobStatusRecord>(File.ReadAllText(path), BenchmarkJson.DefaultOptions);
            if (rec != null) RefreshLiveness(rec, path);
            return rec;
        }
        catch { return null; }
    }

    public static List<JobStatusRecord> ListJobs(int maxCount = 50)
    {
        var list = new List<JobStatusRecord>();
        if (!Directory.Exists(StateDirectory)) return list;
        foreach (string file in Directory.EnumerateFiles(StateDirectory, "*.json"))
        {
            try
            {
                var rec = JsonSerializer.Deserialize<JobStatusRecord>(File.ReadAllText(file), BenchmarkJson.DefaultOptions);
                if (rec != null)
                {
                    RefreshLiveness(rec, file);
                    list.Add(rec);
                }
            }
            catch { }
        }
        return list.OrderByDescending(j => j.StartedUtc).Take(maxCount).ToList();
    }

    public static (bool Signaled, string Message) RequestCancel(string jobId)
    {
        bool signaled = false;
        if (InProcessCts.TryGetValue(jobId, out var cts))
        {
            try { cts.Cancel(); signaled = true; } catch (ObjectDisposedException) { } catch { }
        }

        try
        {
            if (EventWaitHandle.TryOpenExisting(CancelEventName(jobId), out var evt))
            {
                using (evt) evt.Set();
                signaled = true;
            }
        }
        catch { }

        var job = LoadJob(jobId);
        if (job == null && !signaled)
            return (false, $"Job '{jobId}' not found.");

        if (signaled)
            return (true, $"Cancellation signal sent to job '{jobId}'. Owned test processes and sandboxes will be cleaned safely.");

        if (job != null && !job.ProcessAlive)
            return (false, $"Job '{jobId}' is no longer running (state={job.State}).");

        return (false, $"Unable to signal cancellation to job '{jobId}'.");
    }

    private static object GetJobLock(string jobId) =>
        JobLocks[StringComparer.OrdinalIgnoreCase.GetHashCode(jobId) & (JobLocks.Length - 1)];

    private static JobStatusRecord PrepareAndSnapshotLocked(JobStatusRecord record)
    {
        record.UpdatedUtc = DateTime.UtcNow;
        record.OwnerPid = Environment.ProcessId;
        record.OwnerProcessStartUtc = CurrentProcessStartUtc;
        record.ProcessAlive = record.State is JobState.Pending or JobState.Running;
        if (record.RecentLogs.Count > 120)
            record.RecentLogs.RemoveRange(0, record.RecentLogs.Count - 120);
        return CloneRecord(record);
    }

    private static JobStatusRecord CloneRecord(JobStatusRecord src) => new()
    {
        JobId = src.JobId,
        Command = src.Command,
        State = src.State,
        OwnerPid = src.OwnerPid,
        OwnerProcessStartUtc = src.OwnerProcessStartUtc,
        ProcessAlive = src.ProcessAlive,
        StartedUtc = src.StartedUtc,
        UpdatedUtc = src.UpdatedUtc,
        CompletedUtc = src.CompletedUtc,
        Target = src.Target,
        Baseline = src.Baseline,
        Profile = src.Profile,
        Suites = new List<string>(src.Suites),
        Scenarios = new List<string>(src.Scenarios),
        OutputDirectory = src.OutputDirectory,
        CliCommand = src.CliCommand,
        TotalSteps = src.TotalSteps,
        CompletedSteps = src.CompletedSteps,
        CurrentRound = src.CurrentRound,
        TotalRounds = src.TotalRounds,
        CurrentScenario = src.CurrentScenario,
        CurrentSide = src.CurrentSide,
        CurrentPhase = src.CurrentPhase,
        ExitCode = src.ExitCode,
        Verdict = src.Verdict,
        ErrorMessage = src.ErrorMessage,
        ReportHtmlPath = src.ReportHtmlPath,
        LatestMetric = src.LatestMetric == null ? null : new LiveMetricPoint
        {
            TimestampUtc = src.LatestMetric.TimestampUtc,
            ElapsedSeconds = src.LatestMetric.ElapsedSeconds,
            CpuPercentPerCore = src.LatestMetric.CpuPercentPerCore,
            PrivateMb = src.LatestMetric.PrivateMb,
            WorkingSetMb = src.LatestMetric.WorkingSetMb,
            Handles = src.LatestMetric.Handles,
            Threads = src.LatestMetric.Threads
        },
        RecentLogs = new List<string>(src.RecentLogs)
    };

    private static void PersistSnapshot(JobStatusRecord snapshot, string? explicitPath = null)
    {
        string path = explicitPath ?? Path.Combine(StateDirectory, $"{SanitizeFileName(snapshot.JobId)}.json");
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(snapshot, BenchmarkJson.DefaultOptions);
            File.WriteAllText(tmp, json);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(15 * (attempt + 1));
                }
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"Job status persistence failed: {e.Message}"); }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    private static void RefreshLiveness(JobStatusRecord rec, string? filePath)
    {
        if (rec.State is not (JobState.Running or JobState.Pending))
        {
            rec.ProcessAlive = false;
            return;
        }

        if (rec.OwnerPid <= 0)
        {
            rec.ProcessAlive = false;
        }
        else
        {
            try
            {
                using var proc = Process.GetProcessById(rec.OwnerPid);
                bool alive = !proc.HasExited;
                if (alive && rec.OwnerProcessStartUtc != default)
                {
                    try
                    {
                        DateTime actualStartUtc = proc.StartTime.ToUniversalTime();
                        if (Math.Abs((actualStartUtc - rec.OwnerProcessStartUtc).TotalSeconds) > 2.0)
                            alive = false; // PID was reused by a different process
                    }
                    catch
                    {
                        alive = false;
                    }
                }
                rec.ProcessAlive = alive;
            }
            catch { rec.ProcessAlive = false; }
        }

        if (!rec.ProcessAlive && rec.State is JobState.Running or JobState.Pending)
        {
            rec.State = JobState.Failed;
            rec.UpdatedUtc = DateTime.UtcNow;
            rec.CompletedUtc ??= rec.UpdatedUtc;
            rec.ErrorMessage ??= "Owner process exited unexpectedly before finalizing job state.";
            if (!string.IsNullOrEmpty(filePath))
                PersistSnapshot(CloneRecord(rec), filePath);
        }
    }

    private static string SanitizeFileName(string id) =>
        Path.GetInvalidFileNameChars().Aggregate(id ?? string.Empty, (curr, ch) => curr.Replace(ch, '_'));

    private static string SanitizeObjectName(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "unnamed";
        var sb = new StringBuilder(Math.Min(id.Length, 120));
        foreach (char c in id)
        {
            if (sb.Length >= 120) break;
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '.' or '_' or '-')
                sb.Append(c);
            else
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "unnamed";
    }
}
