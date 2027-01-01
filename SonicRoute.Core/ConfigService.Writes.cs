using System.Text.Json;

namespace SonicRoute.Core;

public static partial class ConfigService
{
    // One pending full snapshot. Collapse only snapshots that have not started
    // I/O. Sync transactions consume their own entry under the same writer gate.
    private readonly record struct WriteRequest(AppConfig Snapshot, AppConfig.PlaybackRoutes Routes,
        long Version, bool Transaction, bool Settings);
    public readonly record struct WriteResult(long Version, bool Saved, bool SharedConflict, bool Settings);

    private static WriteRequest? _pendingSave;
    private static Task _saveTask = Task.CompletedTask;
    private static bool _dirty, _settingsDirty;
    public static event Action<WriteResult>? QueuedWriteCompleted;
    public static bool HasUnsavedChanges { get { lock (_lock) return _dirty; } }
    public static Task PendingSaves { get { lock (_lock) return _saveTask; } }

    // Capture on the settings owner. The worker only serializes detached data.
    private static void PublishWrite(AppConfig config, bool transaction, bool settings)
    {
        var snapshot = config.Snapshot(out var routes);
        _cache = config;
        _publishedSnapshot = snapshot;
        _dirty = true;
        _settingsDirty |= settings;
        _pendingSave = new(snapshot, routes, ++_saveVersion, transaction, _settingsDirty);
    }

    public static void QueueSave(AppConfig config) => Enqueue(config, settings: false);

#if NET10_0_OR_GREATER
    public static void QueueSettings(AppConfig config) => Enqueue(config, settings: true);

    // An older failed write cannot undo an edit made before the dispatcher
    // receives this result. Group ownership is reconciled separately by CAS.
    public static bool RestoreFailedSettings(AppConfig owner, WriteResult result)
    {
        lock (_lock)
        {
            if (!result.Settings || result.Saved || result.Version != _saveVersion ||
                !ReferenceEquals(owner, _cache) || _committedSnapshot is not { } last || !_dirty) return false;
            owner.RestoreFrom(last);
            _publishedSnapshot = owner.Snapshot();
            _dirty = !SamePlayback(_publishedSnapshot.ReadPlaybackRoutes(), last.ReadPlaybackRoutes());
            return true;
        }
    }
#endif

    private static void Enqueue(AppConfig config, bool settings)
    {
        lock (_lock)
        {
            if (settings && !ReferenceEquals(config, _cache))
                throw new InvalidOperationException("The settings owner was replaced.");
            PublishWrite(config, transaction: false, settings);
            if (_saveTask.IsCompleted) _saveTask = Task.Run(DrainSaves);
        }
    }

    private static void DrainSaves()
    {
        while (true)
        {
            WriteRequest request;
            WriteResult result;
            AppConfig? changed;
            lock (_writeLock)
            {
                lock (_lock)
                {
                    if (_pendingSave is not { } next) { _saveTask = Task.CompletedTask; return; }
                    request = next;
                    _pendingSave = null;
                }
                result = Persist(request, out changed);
            }
            NotifyPlaybackRestored(changed);
            lock (_lock) if (result.Version != _saveVersion) continue;
            try { QueuedWriteCompleted?.Invoke(result); }
            catch (Exception error) { ExceptionDiagnostics.Record("Config.WriteResult", error); }
            try { SaveCompleted?.Invoke(result.Saved); }
            catch (Exception error) { ExceptionDiagnostics.Record("Config.SaveCompleted", error); }
        }
    }

    // Confirmed writes (ownership changes, icon replacement, etc.)
    // must return a concrete result before the caller proceeds. Do not wait on
    // dispatcher callbacks or a worker which could need a lock the caller owns.
    private static bool WriteSnapshot(AppConfig config, bool restoreOnFailure, out bool sharedConflict)
    {
        sharedConflict = false;
        WriteResult result;
        AppConfig? changed;
        lock (_writeLock)
        {
            WriteRequest request;
            try
            {
                lock (_lock)
                {
                    if (restoreOnFailure && !ReferenceEquals(config, _cache)) return false;
                    PublishWrite(config, restoreOnFailure, settings: false);
                    request = _pendingSave!.Value;
                    _pendingSave = null;
                }
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("Config.Snapshot", ex); return false; }
            result = Persist(request, out changed);
        }
        NotifyPlaybackRestored(changed);
        sharedConflict = result.SharedConflict;
        return result.Saved;
    }

    // Exactly one config.json writer. Neither the version lock nor the UI
    // dispatcher is needed for serialization, the profile lease or disk I/O.
    private static WriteResult Persist(WriteRequest request, out AppConfig? changed)
    {
        bool saved = false, conflict = false;
        changed = null;
        try
        {
            string json = JsonSerializer.Serialize(request.Snapshot, WriteContract);
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            var refresh = WriteConfig(json);
            changed = CommitWrite(request.Snapshot, request.Routes, refresh, request.Version);
            saved = true;
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Save", error);
#if NET10_0_OR_GREATER
            conflict = error is SharedSettingsConflictException;
            changed = RestoreChanges(request.Snapshot, request.Routes, request.Version, error, request.Transaction);
#endif
        }
        lock (_lock)
        {
            if (request.Version == _saveVersion)
            {
                _dirty = !saved && !(request.Transaction && _committedSnapshot != null);
                _settingsDirty = false;
            }
        }
        return new(request.Version, saved, conflict, request.Settings);
    }

    public static void FlushPendingSaves()
    {
        // Also cover edits queued by completion handlers and synchronous commits.
        while (true)
        {
            PendingSaves.GetAwaiter().GetResult();
            lock (_writeLock)
            lock (_lock)
                if (_saveTask.IsCompleted && _pendingSave == null) return;
        }
    }
}
