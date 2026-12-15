#if NET10_0_OR_GREATER
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SonicRoute.Core;

public static partial class ConfigService
{
    // Access under _writeLock while holding the per-profile writer lease.
    private static string? _diskConfig;
    private static bool _diskIncludesSharedChanges;

    private static void RememberDiskConfig(string? json, bool includesSharedChanges = false)
    {
        _diskConfig = json;
        _diskIncludesSharedChanges = includesSharedChanges;
    }

    // AtomicFile publishes by rename: a reader needs only one complete version, and
    // must not deny DELETE sharing while the sibling writer replaces the old one.
    private static string? ReadPublishedConfig(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // A busy writer is not a reason to exit the app. Read only a published version;
    // leave any backup, quarantine or legacy migration to a lease-owning startup.
    private static AppConfig LoadWhileProfileIsBusy()
    {
        AppConfig config;
        try
        {
            string? raw = ReadPublishedConfig(ConfigPath);
            RememberDiskConfig(raw);
            config = raw == null ? new AppConfig() :
                JsonSerializer.Deserialize(raw, ReadContract) ?? throw new JsonException("Expected settings.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            ExceptionDiagnostics.Record("Config.ReadDuringWrite", error);
            _savesBlocked = true; // Do not replace an unreadable original with defaults.
            bool recovered = false;
            config = new AppConfig();
            try
            {
                if (ReadPublishedConfig(BackupPath) is { } raw && JsonSerializer.Deserialize(raw, ReadContract) is { } backup)
                { config = backup; recovered = true; }
            }
            catch (Exception backupError) { ExceptionDiagnostics.Record("Config.BackupRead", backupError); }
            LoadWarning = new LoadWarningInfo(null, recovered, true);
        }
        config.NormalizeCollections();
        lock (_lock)
        {
            if (_cache != null) return _cache;
            CommitBaseline(_publishedSnapshot = config.Snapshot());
            return _cache = config;
        }
    }

    // The writer publishes all three values together only after its disk transaction.
    // Owner capture must never wait for the profile lease held by a pending save.
    private sealed record ExportBaseline(AppConfig? Checkpoint, string? Disk, bool Shared);
    private static ExportBaseline _exportBaseline = new(null, null, false);

    public static Func<AppConfig> CapturePortableSettings(AppConfig live)
    {
        var baseline = Volatile.Read(ref _exportBaseline);
        var snapshot = live.Snapshot();
        return () =>
        {
            string json = JsonSerializer.Serialize(snapshot, WriteContract);
            if (!MergeOtherEditionChanges(ref json, baseline.Checkpoint, baseline.Disk, baseline.Shared, out _))
                return snapshot;
            var merged = JsonSerializer.Deserialize(json, ReadContract) ?? throw new JsonException("Expected settings.");
            merged.NormalizeCollections();
            return merged;
        };
    }

    // Never serialize unrelated (possibly invalid) settings on an I/O failure.
    private static bool SamePlayback(AppConfig.PlaybackRoutes x, AppConfig.PlaybackRoutes y)
    {
        var context = PersistenceJsonContext.Default;
        return JsonElement.DeepEquals(JsonSerializer.SerializeToElement(x.Groups, context.AudioGroupArray),
                   JsonSerializer.SerializeToElement(y.Groups, context.AudioGroupArray)) &&
               JsonElement.DeepEquals(JsonSerializer.SerializeToElement(x.Pending ?? [], context.PendingPlaybackRouteArray),
                   JsonSerializer.SerializeToElement(y.Pending ?? [], context.PendingPlaybackRouteArray));
    }

    private static bool SamePlayback(JsonElement x, JsonElement y)
    {
        return Same(nameof(AppConfig.AudioGroups)) && Same(nameof(AppConfig.PendingPlaybackRoutes));
        bool Same(string name)
        {
            bool before = x.TryGetProperty(name, out var left), after = y.TryGetProperty(name, out var right);
            return before == after && (!before || JsonElement.DeepEquals(left, right));
        }
    }

    private static bool MergeOtherEditionChanges(ref string json, AppConfig? checkpoint, string? baseline, bool shared,
        out AppConfig.PlaybackRoutes? refresh)
    {
        refresh = null;
        string? latest = ReadPublishedConfig(ConfigPath);
        if (!shared && string.Equals(baseline, latest, StringComparison.Ordinal)) return false;
        if (checkpoint == null || latest == null)
            throw new SharedSettingsConflictException();

        // Top-level fields merge independently; ambiguous nested and list changes are rejected.
        var previous = JsonSerializer.SerializeToElement(checkpoint, WriteContract);
        var current = JsonSerializer.Deserialize(latest, ReadContract)
            ?? throw new JsonException("Expected settings.");
        current.NormalizeCollections();
        var disk = JsonSerializer.SerializeToElement(current, WriteContract);
        using var desired = JsonDocument.Parse(json);
        var desiredRoot = desired.RootElement;
        // Membership and a pending direct output are exclusive. Treat both JSON fields as
        // one edit: a concurrent handoff must not be merged under a different membership.
        if (!SamePlayback(previous, disk) && !SamePlayback(desiredRoot, disk))
        {
            refresh = current.ReadPlaybackRoutes();
            if (!SamePlayback(previous, desiredRoot))
                throw new SharedSettingsConflictException(refresh);
        }
        var fields = disk.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        var editedNames = previous.EnumerateObject().Select(p => p.Name)
            .Concat(desiredRoot.EnumerateObject().Select(p => p.Name)).Distinct(StringComparer.Ordinal);
        foreach (string name in editedNames)
        {
            var before = previous.TryGetProperty(name, out var oldValue);
            var after = desiredRoot.TryGetProperty(name, out var newValue);
            if (Same(before, oldValue, after, newValue)) continue;
            var exists = fields.TryGetValue(name, out var diskValue);
            if (!Same(exists, diskValue, before, oldValue) && !Same(exists, diskValue, after, newValue))
                throw new SharedSettingsConflictException(refresh);
            if (after) fields[name] = newValue; else fields.Remove(name);
        }

        if (fields.Count == desiredRoot.EnumerateObject().Count() &&
            desiredRoot.EnumerateObject().All(p => fields.TryGetValue(p.Name, out var value) && JsonElement.DeepEquals(p.Value, value)))
            return false;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new() { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var pair in fields)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        json = Encoding.UTF8.GetString(buffer.ToArray());
        return true;

        static bool Same(bool existsA, JsonElement a, bool existsB, JsonElement b) =>
            existsA == existsB && (!existsA || JsonElement.DeepEquals(a, b));
    }

    private sealed class SharedSettingsConflictException : IOException
    {
        internal AppConfig.PlaybackRoutes? CurrentRoutes { get; }
        internal SharedSettingsConflictException(AppConfig.PlaybackRoutes? routes = null)
            : base("Another SonicRoute instance changed these settings. Restart and retry.") => CurrentRoutes = routes;
    }

    private sealed class ProfileWriteLease(Mutex mutex) : IDisposable
    {
        private static readonly string Name = @"Global\SonicRoute.Settings." + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(ConfigPath).ToUpperInvariant())));

        internal static ProfileWriteLease Acquire() =>
            TryAcquire() ?? throw new IOException("The settings profile is busy.");

        internal static ProfileWriteLease? TryAcquire()
        {
            var mutex = new Mutex(initiallyOwned: false, Name);
            try
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) { mutex.Dispose(); return null; }
                }
                catch (AbandonedMutexException) { }
                return new ProfileWriteLease(mutex);
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }
}
#endif
