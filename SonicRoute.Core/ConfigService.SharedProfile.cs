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

    private static bool MergeOtherEditionChanges(ref string json)
    {
        string? latest = File.Exists(ConfigPath) ? File.ReadAllText(ConfigPath) : null;
        if (!_diskIncludesSharedChanges && string.Equals(_diskConfig, latest, StringComparison.Ordinal)) return false;
        if (_committedSnapshot is not { } checkpoint || latest == null)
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

        internal static ProfileWriteLease Acquire()
        {
            var mutex = new Mutex(initiallyOwned: false, Name);
            try
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("The settings profile is busy.");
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
