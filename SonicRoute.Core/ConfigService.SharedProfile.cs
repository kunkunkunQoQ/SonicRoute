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
            _committedSnapshot = _publishedSnapshot = config.Snapshot();
            return _cache = config;
        }
    }

    // Snapshot editable state on its owner thread. Read and reconcile the latest
    // on-disk profile on the export worker; do not publish it back to the live UI.
    public static Func<AppConfig> CapturePortableSettings(AppConfig live)
    {
        var snapshot = live.Snapshot();
        lock (_writeLock)
        {
            var checkpoint = _committedSnapshot;
            string? baseline = _diskConfig;
            bool shared = _diskIncludesSharedChanges;
            return () =>
            {
                string json = JsonSerializer.Serialize(snapshot, WriteContract);
                if (!MergeOtherEditionChanges(ref json, checkpoint, baseline, shared)) return snapshot;
                var merged = JsonSerializer.Deserialize(json, ReadContract) ?? throw new JsonException("Expected settings.");
                merged.NormalizeCollections();
                return merged;
            };
        }
    }

    private static bool MergeOtherEditionChanges(ref string json, AppConfig? checkpoint, string? baseline, bool shared)
    {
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
                throw new SharedSettingsConflictException();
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
        internal SharedSettingsConflictException() : base("Another SonicRoute instance changed these settings. Restart and retry.") { }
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
