using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SonicRoute.Core
{
    public sealed class DiagnosticCounterSnapshot
    {
        public string Category { get; }
        public long TotalCount { get; }
        public int LastHResult { get; }
        public string LastExceptionType { get; }
        public string LastMessage { get; }
        public DateTime FirstSeenUtc { get; }
        public DateTime LastSeenUtc { get; }

        public DiagnosticCounterSnapshot(string category, long totalCount, int lastHResult,
            string lastExceptionType, string lastMessage, DateTime firstSeenUtc, DateTime lastSeenUtc)
        {
            Category = category;
            TotalCount = totalCount;
            LastHResult = lastHResult;
            LastExceptionType = lastExceptionType;
            LastMessage = lastMessage;
            FirstSeenUtc = firstSeenUtc;
            LastSeenUtc = lastSeenUtc;
        }
    }

    /// <summary>Error-triggered, bounded diagnostics. No open stream, worker or timer at idle.</summary>
    public static class ExceptionDiagnostics
    {
        private const long MaxLogBytes = 1024 * 1024;
        private const int MaxEntryChars = 32768;
        private const int MaxTrackedCategories = 256;
        private const int MaxExportLogTailBytes = 64 * 1024;
        private static readonly object Gate = new();
        private static readonly ConcurrentDictionary<string, CounterEntry> Counters = new(StringComparer.Ordinal);
        private static int _installed;
        [ThreadStatic] private static bool _writing;
        public static string LogPath => Path.Combine(AppDataRoot.DirectoryPath, "Logs", "diagnostics.log");
        public static string? LastWrittenPath { get; private set; }

        private sealed class CounterEntry
        {
            public readonly object Sync = new();
            public long TotalCount;
            public long SuppressedSinceLastLog;
            public long LastLoggedTimestamp;
            public int LastHResult;
            public string LastExceptionType = "";
            public string LastMessage = "";
            public DateTime FirstSeenUtc;
            public DateTime LastSeenUtc;
        }

        public static void InstallProcessHandlers()
        {
            if (Interlocked.Exchange(ref _installed, 1) != 0) return;
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Record(e.IsTerminating ? "Unhandled.Terminating" : "Unhandled", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) => Record("Task.Unobserved", e.Exception);
        }

        /// <summary>
        /// Records a potentially high-frequency exception into a bounded in-memory counter and
        /// writes to diagnostics.log at most once per <paramref name="logIntervalSeconds"/> per category.
        /// Zero background threads or timers.
        /// </summary>
        public static void RecordRateLimited(string category, Exception? error = null, int logIntervalSeconds = 60)
        {
            if (string.IsNullOrWhiteSpace(category)) category = "Unknown";
            CounterEntry? entry;
            if (!Counters.TryGetValue(category, out entry))
            {
                if (Counters.Count >= MaxTrackedCategories)
                {
                    // Fall back to overflow bucket so unbounded category keys can never leak memory.
                    category = "Overflow";
                    entry = Counters.GetOrAdd(category, static _ => new CounterEntry());
                }
                else
                {
                    entry = Counters.GetOrAdd(category, static _ => new CounterEntry());
                }
            }

            long nowStamp = Stopwatch.GetTimestamp();
            long minIntervalTicks = Math.Max(1, logIntervalSeconds) * Stopwatch.Frequency;
            bool shouldLog = false;
            long totalSnapshot;
            long suppressedSnapshot = 0;
            int hr = error?.HResult ?? 0;
            string exType = error?.GetType().Name ?? "Diagnostic";
            string exMsg = SafeMessage(error);

            lock (entry.Sync)
            {
                DateTime utcNow = DateTime.UtcNow;
                if (entry.TotalCount == 0) entry.FirstSeenUtc = utcNow;
                entry.LastSeenUtc = utcNow;
                entry.TotalCount++;
                totalSnapshot = entry.TotalCount;
                entry.LastHResult = hr;
                entry.LastExceptionType = exType;
                entry.LastMessage = exMsg;

                if (entry.LastLoggedTimestamp == 0 || nowStamp - entry.LastLoggedTimestamp >= minIntervalTicks)
                {
                    shouldLog = true;
                    suppressedSnapshot = entry.SuppressedSinceLastLog;
                    entry.SuppressedSinceLastLog = 0;
                    entry.LastLoggedTimestamp = nowStamp;
                }
                else
                {
                    entry.SuppressedSinceLastLog++;
                }
            }

            if (shouldLog)
            {
                string summary = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "count={0} suppressed={1} hr=0x{2:X8} {3}: {4}",
                    totalSnapshot, suppressedSnapshot, hr, exType, exMsg);
                RecordLine("RateLimited." + category, summary);
            }
        }

        public static IReadOnlyList<DiagnosticCounterSnapshot> GetCounterSnapshots()
        {
            var list = new List<DiagnosticCounterSnapshot>(Counters.Count);
            foreach (var pair in Counters)
            {
                var entry = pair.Value;
                lock (entry.Sync)
                {
                    if (entry.TotalCount <= 0) continue;
                    list.Add(new DiagnosticCounterSnapshot(
                        pair.Key,
                        entry.TotalCount,
                        entry.LastHResult,
                        entry.LastExceptionType,
                        entry.LastMessage,
                        entry.FirstSeenUtc,
                        entry.LastSeenUtc));
                }
            }
            list.Sort(static (a, b) =>
            {
                int cmp = b.TotalCount.CompareTo(a.TotalCount);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Category, b.Category);
            });
            return list;
        }

        public static string FormatCounterSummary()
        {
            var snapshots = GetCounterSnapshots();
            var sb = new StringBuilder();
            sb.AppendLine("=== Rate-Limited Diagnostic Counters ===");
            if (snapshots.Count == 0)
            {
                sb.AppendLine("(none)");
                return sb.ToString();
            }
            foreach (var item in snapshots)
            {
                sb.Append("- ").Append(item.Category)
                  .Append(": count=").Append(item.TotalCount)
                  .Append(" hr=0x").Append(item.LastHResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(" last=").Append(item.LastSeenUtc.ToString("o"))
                  .Append(" [").Append(item.LastExceptionType).Append("] ")
                  .AppendLine(item.LastMessage);
            }
            return sb.ToString();
        }

        public static string BuildDiagnosticExportText(string? runtimeAudioSummary = null)
        {
            var sb = new StringBuilder(4096);
            sb.AppendLine("=== SonicRoute Diagnostic Report ===");
            sb.Append("GeneratedUtc: ").AppendLine(DateTime.UtcNow.ToString("o"));
            sb.Append("OSVersion: ").AppendLine(Environment.OSVersion.VersionString);
            sb.Append("Is64BitProcess: ").AppendLine(Environment.Is64BitProcess ? "true" : "false");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(runtimeAudioSummary))
            {
                sb.AppendLine("=== Active Audio & Routing Diagnostics ===");
                sb.AppendLine(runtimeAudioSummary!.TrimEnd());
                sb.AppendLine();
            }

            sb.AppendLine(FormatCounterSummary().TrimEnd());
            sb.AppendLine();

            sb.AppendLine("=== Recent Diagnostics Log ===");
            string? logTail = TryReadLogTail();
            sb.AppendLine(string.IsNullOrEmpty(logTail) ? "(no diagnostics.log entries)" : logTail!.TrimEnd());
            return sb.ToString();
        }

        public static void ExportDiagnostics(string destinationPath, string? runtimeAudioSummary = null)
        {
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("Destination path is required.", nameof(destinationPath));
            string full = Path.GetFullPath(destinationPath);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string content = BuildDiagnosticExportText(runtimeAudioSummary);
            string temp = full + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, content, new UTF8Encoding(false));
                if (File.Exists(full)) File.Replace(temp, full, null);
                else File.Move(temp, full);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        public static void ResetCountersForTests() => Counters.Clear();

        public static void Record(string stage, Exception? error)
        {
            string detail;
            try { detail = error?.ToString() ?? "No exception details available."; }
            catch { detail = "Exception details unavailable."; }
            RecordLine(stage, detail);
        }

        private static void RecordLine(string stage, string detail)
        {
            if (_writing) return;
            _writing = true;
            try
            {
                if (detail.Length > MaxEntryChars) detail = detail.Substring(0, MaxEntryChars) + "\n[truncated]";
                string entry = DateTime.UtcNow.ToString("o") + " [" + stage + "] " + detail + Environment.NewLine;
                string? preferred = null;
                try { preferred = LogPath; } catch { }
                if ((preferred == null || !TryWrite(preferred, entry))
                    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY")))
                    TryWrite(Path.Combine(Path.GetTempPath(), "SonicRoute", "diagnostics.log"), entry);
            }
            catch { /* Diagnostics must not replace the original failure. */ }
            finally { _writing = false; }
        }

        private static string SafeMessage(Exception? error)
        {
            if (error == null) return "";
            try
            {
                string msg = error.Message ?? "";
                if (msg.Length > 240) msg = msg.Substring(0, 240) + "...";
                return msg.Replace('\r', ' ').Replace('\n', ' ').Trim();
            }
            catch { return ""; }
        }

        private static string? TryReadLogTail()
        {
            try
            {
                string path = LogPath;
                if (!File.Exists(path)) return null;
                lock (Gate)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long len = stream.Length;
                    if (len <= 0) return null;
                    int toRead = (int)Math.Min(len, MaxExportLogTailBytes);
                    if (len > toRead) stream.Seek(len - toRead, SeekOrigin.Begin);
                    byte[] bytes = new byte[toRead];
                    int offset = 0;
                    while (offset < toRead)
                    {
                        int n = stream.Read(bytes, offset, toRead - offset);
                        if (n <= 0) break;
                        offset += n;
                    }
                    return Encoding.UTF8.GetString(bytes, 0, offset);
                }
            }
            catch { return null; }
        }

        private static bool TryWrite(string path, string entry)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (File.Exists(path) && new FileInfo(path).Length >= MaxLogBytes)
                    {
                        string previous = path + ".1";
                        if (File.Exists(previous)) File.Delete(previous);
                        File.Move(path, previous);
                    }
                    File.AppendAllText(path, entry, new UTF8Encoding(false));
                    LastWrittenPath = path;
                }
                return true;
            }
            catch { return false; }
        }
    }
}
