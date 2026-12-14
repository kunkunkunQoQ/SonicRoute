using System.Diagnostics;
using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.AndroidAudio;

public sealed record AndroidVirtualDisplaySize(int Width, int Height)
{
    public bool IsValid() => Width is >= 240 and <= 8192 && Height is >= 240 and <= 8192;
}

public sealed record AndroidWindowSize(int Width, int Height)
{
    public bool IsValid() => Width is >= 96 and <= 16384 && Height is >= 64 and <= 16384;
}

public sealed record AndroidAppAudioSettings(int Volume = 100, string? OutputId = null,
    AndroidVirtualDisplaySize? DisplaySize = null, AndroidWindowSize? WindowSize = null)
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

    // Only an explicitly selected multi-output source is eligible for automatic capture.
    public string?[]? ResumeOutputs { get; init; }
}

internal sealed record AndroidSavedSourceRoute(string DeviceKey, string Package, string?[] Outputs);

/// <summary>Phone application and streaming preferences, independent of the desktop configuration.</summary>
public sealed partial class AndroidAudioSettingsStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AndroidAppAudioSettings> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AndroidStreamSettings> _streams = new(StringComparer.Ordinal);
    private Task _save = Task.CompletedTask;
    private bool _writing;
    private long _revision;
    private bool _loadedSafely = true;
    private Dictionary<string, JsonElement>? _additionalFields;
    public string FilePath { get; }

    public AndroidAudioSettingsStore(string filePath)
        : this(filePath, load: true) { }

    private AndroidAudioSettingsStore(string filePath, bool load)
    {
        FilePath = Path.GetFullPath(filePath);
        if (!load) return;
        string backup = FilePath + ".bak";
        bool hasPrimary = File.Exists(FilePath), hasBackup = File.Exists(backup);
        if (!hasPrimary && !hasBackup) return;
        _loadedSafely = false;
        if (hasPrimary && TryLoadFile(FilePath))
        {
            _loadedSafely = true;
            return;
        }
        _apps.Clear();
        _streams.Clear();
        if (hasBackup && TryLoadFile(backup))
            _loadedSafely = true;
    }

    private bool TryLoadFile(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize(file, AndroidSettingsJsonContext.Default.SettingsFile);
            LoadState(saved);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Trace.WriteLine("Phone audio settings: " + ex.Message); return false; }
    }

    private void LoadState(SettingsFile? saved)
    {
        if (saved?.Version is not (1 or 2 or 3) || saved.Apps == null) throw new JsonException("Unsupported Android audio settings.");
        foreach (var entry in saved.Apps)
        {
            ValidateSourceKey(entry.Key[(entry.Key.LastIndexOf('\n') + 1)..]);
            if (entry.Value != null) _apps[entry.Key] = entry.Value with
            {
                Volume = Math.Clamp(entry.Value.Volume, 0, 100),
                DisplaySize = entry.Value.DisplaySize?.IsValid() == true ? entry.Value.DisplaySize : null,
                WindowSize = entry.Value.WindowSize?.IsValid() == true ? entry.Value.WindowSize : null
            };
        }
        _additionalFields = saved.AdditionalFields;
        LoadExternalAudio(saved);
        if (saved.Streams != null)
            foreach (var entry in saved.Streams)
                if (!string.IsNullOrEmpty(entry.Key) && entry.Value != null) _streams[entry.Key] = entry.Value.Normalize();
    }

    private static bool IsPortableApp(string key) => key.IndexOf('\n') is var split && (split == -1 || IsSavedPhoneKey(key[..split]));

    private static bool IsPortableOutput(string? id) => !AndroidOutputIdentity.IsPhoneOutput(id)
        || AndroidOutputIdentity.TryParseDeviceId(id, out string phone, out _) && IsSavedPhoneKey(phone);

    private SettingsFile PortableState()
    {
        var apps = _apps.Where(p => IsPortableApp(p.Key)).ToDictionary(p => p.Key, p => p.Value with
        {
            OutputId = IsPortableOutput(p.Value.OutputId) ? p.Value.OutputId : null,
            ResumeOutputs = p.Value.ResumeOutputs?.Where(IsPortableOutput).ToArray()
        }, StringComparer.Ordinal);
        var streams = _streams.Where(p => IsSavedPhoneKey(p.Key)).ToDictionary(StringComparer.Ordinal);
        return FileState(apps, streams) with
        {
            ExternalAudio = _externalAudio.Where(p => !IsBoundExternalAudio(p)).Select(p => p with { Outputs = p.Outputs.Where(IsPortableOutput).ToArray() })
                .Where(p => p.Outputs.Length > 0).ToArray(),
            AirPlayReceiver = null, BluetoothReceiver = null
        };
    }

    internal byte[] CaptureTransfer()
    {
        lock (_gate)
        {
            if (!_loadedSafely) throw new IOException("Android audio preferences could not be loaded.");
            return JsonSerializer.SerializeToUtf8Bytes(PortableState(), AndroidSettingsJsonContext.Default.SettingsFile);
        }
    }

    internal static byte[] ValidateTransfer(JsonElement source, string filePath)
    {
        var imported = new AndroidAudioSettingsStore(filePath, load: false);
        imported.LoadState(source.Deserialize(AndroidSettingsJsonContext.Default.SettingsFile));
        return imported.CaptureTransfer();
    }

    internal static byte[] ApplyTransfer(JsonElement source, string filePath)
    {
        var portable = source.Deserialize(AndroidSettingsJsonContext.Default.SettingsFile)
            ?? throw new JsonException("Invalid Android audio settings.");
        var local = new AndroidAudioSettingsStore(filePath);
        if (!local._loadedSafely) throw new IOException("Existing Android audio preferences could not be read.");
        foreach (var pair in local._apps.Where(p => !IsPortableApp(p.Key))) portable.Apps.TryAdd(pair.Key, pair.Value);
        foreach (var pair in local._streams.Where(p => !IsSavedPhoneKey(p.Key))) portable.Streams!.TryAdd(pair.Key, pair.Value);
        var external = local._externalAudio.Where(p => IsBoundExternalAudio(p) || p.Outputs.Any(output => !IsPortableOutput(output)))
            .Concat((portable.ExternalAudio ?? []).Where(p => !IsBoundExternalAudio(p)))
            .DistinctBy(p => p.Key).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(portable with { ExternalAudio = external, AirPlayReceiver = local._airPlayReceiver,
            BluetoothReceiver = local._bluetoothReceiver },
            AndroidSettingsJsonContext.Default.SettingsFile);
    }

    private static bool IsBoundExternalAudio(ExternalAudioPreference preference) =>
        ExternalAudioPreference.IsWindowsKey(preference.Key) || ExternalAudioPreference.IsBluetoothKey(preference.Key);

    public AndroidAppAudioSettings Get(string package)
    { lock (_gate) return _apps.TryGetValue(package, out var value) ? value : new(); }

    public AndroidStreamSettings GetStreaming(AndroidDevice device)
    {
        lock (_gate) return _streams.GetValueOrDefault(AndroidDeviceIdentity.Key(device)) ?? new();
    }

    public void RememberStreaming(AndroidDevice device, AndroidStreamSettings settings)
    {
        var next = settings.Normalize();
        lock (_gate)
        {
            string key = AndroidDeviceIdentity.Key(device);
            var previous = GetStreaming(device);
            next.AdditionalFields ??= previous.AdditionalFields;
            if (previous == next) return;
            _streams[key] = next;
            ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
    }

    public AndroidAppAudioSettings Get(AndroidDevice device, string package)
    {
        lock (_gate) return _apps.TryGetValue(AndroidDeviceIdentity.Key(device) + "\n" + package, out var value)
            ? value : !device.IsApp && device.AndroidUserId is null or 0
                ? _apps.GetValueOrDefault(package) ?? new() : new(); // v1 preferences were saved for the primary ADB user
    }

    // The same currently connected wireless transport has just supplied its missing
    // identity. Copy preferences to the verified key without overwriting existing
    // settings or turning endpoint-only selections into automatic resume intents.
    internal void PromoteEndpointPreferences(AndroidDevice previous, AndroidDevice verified)
    {
        if (!previous.IsWifi || !verified.IsWifi || verified.State != "device" || previous.State != "device"
            || previous.Serial != verified.Serial || previous.TransportId == null || previous.TransportId != verified.TransportId
            || AndroidDeviceIdentity.StableKey(previous) != null || AndroidDeviceIdentity.StableKey(verified) is not { } stable) return;
        string oldKey = AndroidDeviceIdentity.Key(previous);
        lock (_gate)
        {
            bool changed = false;
            if (_streams.TryGetValue(oldKey, out var stream) && _streams.TryAdd(stable, stream)) changed = true;
            foreach (var (key, value) in _apps.Where(e => e.Key.StartsWith(oldKey + "\n", StringComparison.Ordinal)).ToArray())
            {
                string? output = value.OutputId;
                if (AndroidOutputIdentity.TryParseDeviceId(output, out string phone, out string sink) && phone == oldKey)
                    output = AndroidOutputIdentity.FormatDeviceId(stable, sink);
                if (_apps.TryAdd(stable + key[oldKey.Length..], value with { OutputId = output, ResumeOutputs = null })) changed = true;
            }
            if (!changed) return;
            ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
    }

    // Explicitly verified rebind. Keep the original keys (and a durable recovery
    // copy), so failure in either configuration file never destroys preferences.
    internal Action? MigrateConnectionPreferences(AndroidDevice previous, AndroidDevice verified) =>
        MigrateConnectionPreferences(previous, verified, false);

    internal Action? MigrateConnectionPreferences(AndroidDevice previous, AndroidDevice verified, bool keepExisting)
    {
        string oldKey = AndroidDeviceIdentity.Key(previous), newKey = AndroidDeviceIdentity.Key(verified);
        if (oldKey == newKey) return null;
        lock (_gate)
        {
            if (!_loadedSafely) throw new IOException("Phone audio preferences could not be loaded; the original file has been preserved.");
            var apps = new Dictionary<string, AndroidAppAudioSettings>(_apps, StringComparer.Ordinal);
            var streams = new Dictionary<string, AndroidStreamSettings>(_streams, StringComparer.Ordinal);
            bool changed = false;
            if (streams.TryGetValue(oldKey, out var stream) && (!keepExisting || !streams.ContainsKey(newKey))
                && !Equals(streams.GetValueOrDefault(newKey), stream))
            { streams[newKey] = stream; changed = true; }
            foreach (var (key, value) in _apps.Where(e => e.Key.StartsWith(oldKey + "\n", StringComparison.Ordinal)))
            {
                string nextKey = newKey + key[oldKey.Length..];
                var archived = apps.GetValueOrDefault(nextKey);
                if (keepExisting && archived != null) continue;
                string? output = value.OutputId;
                if (AndroidOutputIdentity.TryParseDeviceId(output, out string phone, out string sink) && phone == oldKey)
                    output = AndroidOutputIdentity.FormatDeviceId(newKey, sink);
                var migrated = value with { OutputId = output, DisplaySize = value.DisplaySize ?? archived?.DisplaySize,
                    WindowSize = value.WindowSize ?? archived?.WindowSize, ResumeOutputs = null };
                if (archived == migrated) continue;
                apps[nextKey] = migrated; changed = true;
            }
            var priorExternal = _externalAudio;
            var migratedExternal = MigrateExternalAudio(oldKey, newKey, keepExisting);
            if (!changed && ReferenceEquals(priorExternal, migratedExternal)) return null;
            var beforeApps = new Dictionary<string, AndroidAppAudioSettings>(_apps, StringComparer.Ordinal);
            var beforeStreams = new Dictionary<string, AndroidStreamSettings>(_streams, StringComparer.Ordinal);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string backup = FilePath + ".pre-rebind-" + Guid.NewGuid().ToString("N") + ".bak";
            AtomicFile.Write(backup, s => JsonSerializer.Serialize(s, FileState(_apps, _streams), AndroidSettingsJsonContext.Default.SettingsFile));
            AtomicFile.Write(FilePath, s => JsonSerializer.Serialize(s, FileState(apps, streams) with { ExternalAudio = migratedExternal }, AndroidSettingsJsonContext.Default.SettingsFile));
            Volatile.Write(ref _externalAudio, migratedExternal);
            foreach (var entry in apps) _apps[entry.Key] = entry.Value;
            foreach (var entry in streams) _streams[entry.Key] = entry.Value;
            ++_revision;
            return () =>
            {
                lock (_gate)
                {
                    // Restore only keys actually changed by this transaction, and
                    // do not overwrite a newer UI preference written meanwhile.
                    var restoredApps = new Dictionary<string, AndroidAppAudioSettings>(_apps, StringComparer.Ordinal);
                    var restoredStreams = new Dictionary<string, AndroidStreamSettings>(_streams, StringComparer.Ordinal);
                    foreach (var (key, value) in apps.Where(e => e.Key.StartsWith(newKey + "\n", StringComparison.Ordinal)))
                        if (beforeApps.GetValueOrDefault(key) != value && restoredApps.GetValueOrDefault(key) == value)
                        {
                            if (beforeApps.TryGetValue(key, out var original)) restoredApps[key] = original;
                            else restoredApps.Remove(key);
                        }
                    if (streams.TryGetValue(newKey, out var migrated) && beforeStreams.GetValueOrDefault(newKey) != migrated
                        && restoredStreams.GetValueOrDefault(newKey) == migrated)
                    {
                        if (beforeStreams.TryGetValue(newKey, out var original)) restoredStreams[newKey] = original;
                        else restoredStreams.Remove(newKey);
                    }
                    var restoredExternal = priorExternal.ToList();
                    if (!ReferenceEquals(_externalAudio, migratedExternal))
                    {
                        foreach (var row in migratedExternal)
                            if (!_externalAudio.Any(p => p.Key == row.Key)) restoredExternal.RemoveAll(p => p.Key == row.Key);
                        foreach (var row in _externalAudio.Where(row => !migratedExternal.Contains(row)))
                        {
                            int at = restoredExternal.FindIndex(p => p.Key == row.Key);
                            if (at < 0) restoredExternal.Add(row);
                            else restoredExternal[at] = row;
                        }
                    }
                    var replacementExternal = restoredExternal.ToArray();
                    AtomicFile.Write(FilePath, s => JsonSerializer.Serialize(s, FileState(restoredApps, restoredStreams)
                        with { ExternalAudio = replacementExternal }, AndroidSettingsJsonContext.Default.SettingsFile));
                    Volatile.Write(ref _externalAudio, replacementExternal);
                    _apps.Clear(); foreach (var entry in restoredApps) _apps[entry.Key] = entry.Value;
                    _streams.Clear(); foreach (var entry in restoredStreams) _streams[entry.Key] = entry.Value;
                    ++_revision;
                }
            };
        }
    }
    public void Remember(AndroidDevice device, string package, int volume, string? outputId)
    {
        ValidateSourceKey(package);
        RememberCore(AndroidDeviceIdentity.Key(device) + "\n" + package, volume, outputId);
    }

    public void Remember(string package, int volume, string? outputId)
    {
        ValidateSourceKey(package);
        RememberCore(package, volume, outputId);
    }
    private void RememberCore(string key, int volume, string? outputId)
    {
        volume = Math.Clamp(volume, 0, 100);
        lock (_gate)
        {
            if (_apps.TryGetValue(key, out var previous) && previous.Volume == volume && previous.OutputId == outputId) return;
            _apps[key] = (previous ?? new()) with { Volume = volume, OutputId = outputId }; ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
    }

    internal event Action? SavedSourcesChanged;

    internal AndroidSavedSourceRoute[] GetSavedSources()
    {
        lock (_gate)
        {
            var routes = new List<AndroidSavedSourceRoute>();
            foreach (var (key, settings) in _apps)
            {
                int separator = key.IndexOf('\n');
                if (separator <= 0 || !IsSavedPhoneKey(key[..separator])
                    || settings.ResumeOutputs is not { Length: > 1 and <= 128 } outputs) continue;
                routes.Add(new(key[..separator], key[(separator + 1)..], outputs.ToArray()));
            }
            return routes.ToArray();
        }
    }

    internal void RememberSourceOutputs(AndroidDevice device, string package, string?[]? outputs)
    {
        if (AndroidDeviceIdentity.StableKey(device) == null) return;
        string key = AndroidDeviceIdentity.Key(device) + "\n" + package;
        lock (_gate)
        {
            _apps.TryGetValue(key, out var previous);
            var next = outputs?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (next is not { Length: > 1 and <= 128 } || next.Any(id => AndroidOutputIdentity.IsPhoneOutput(id)
                && (!AndroidOutputIdentity.TryParseDeviceId(id, out string keyPart, out _) || !IsSavedPhoneKey(keyPart))))
                next = null;
            if (previous?.ResumeOutputs is { } old
                ? next != null && old.SequenceEqual(next, StringComparer.OrdinalIgnoreCase) : next == null) return;
            _apps[key] = (previous ?? Get(device, package)) with { ResumeOutputs = next };
            ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
        SavedSourcesChanged?.Invoke();
    }

    internal void ForgetSourceRoutes(AndroidDevice device, Func<string, bool>? matches = null)
        => ForgetRoutes(device, matches, forgetDestination: false);

    internal void ForgetPhoneRoutes(AndroidDevice device)
        => ForgetRoutes(device, null, forgetDestination: true);

    private void ForgetRoutes(AndroidDevice device, Func<string, bool>? matches, bool forgetDestination)
    {
        string stable = AndroidDeviceIdentity.Key(device);
        string prefix = stable + "\n";
        lock (_gate)
        {
            bool changed = forgetDestination && _streams.Remove(stable);
            foreach (var (key, original) in _apps.ToArray())
            {
                if (forgetDestination && key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    changed |= _apps.Remove(key);
                    continue;
                }
                var settings = original;
                if (forgetDestination && AndroidOutputIdentity.TryParseDeviceId(settings.OutputId, out var destination, out _)
                    && destination == stable)
                {
                    _apps[key] = settings = settings with { OutputId = null };
                    changed = true;
                }
                if (settings.ResumeOutputs is not { } outputs) continue;
                string?[]? keep = null;
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || matches != null && !matches(key[prefix.Length..]))
                {
                    if (!forgetDestination) continue;
                    keep = outputs.Where(id => !AndroidOutputIdentity.TryParseDeviceId(id, out string target, out _) || target != stable).ToArray();
                    if (keep.Length == outputs.Length) continue;
                }
                _apps[key] = settings with { ResumeOutputs = keep is { Length: > 1 } ? keep : null };
                changed = true;
            }
            if (!changed) return;
            ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
        SavedSourcesChanged?.Invoke();
    }

    public void RememberDisplay(AndroidDevice device, string package, AndroidVirtualDisplaySize size)
    {
        if (!size.IsValid()) throw new ArgumentOutOfRangeException(nameof(size));
        RememberLayout(device, package, size, null);
    }
    public void RememberWindow(AndroidDevice device, string package, AndroidWindowSize size)
    {
        if (!size.IsValid()) throw new ArgumentOutOfRangeException(nameof(size));
        RememberLayout(device, package, null, size);
    }
    private void RememberLayout(AndroidDevice device, string package, AndroidVirtualDisplaySize? display, AndroidWindowSize? window)
    {
        ValidateSourceKey(package);
        lock (_gate)
        {
            string key = AndroidDeviceIdentity.Key(device) + "\n" + package;
            var previous = Get(device, package);
            var next = previous with { DisplaySize = display ?? previous.DisplaySize, WindowSize = window ?? previous.WindowSize };
            if (next == previous) return;
            _apps[key] = next; ++_revision;
            if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
    }

    // A finite write coalescer, started only by a changed preference. No idle timer.
    private static void ValidateSourceKey(string package)
    {
        if (package != AndroidApp.DeviceAudioPackage && package != AndroidApp.DeviceMicPackage)
            AdbClient.ValidatePackage(package);
    }

    private async Task SaveAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(200).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!_loadedSafely) { _writing = false; return; }
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    AtomicFile.BackupBeforeWrite(FilePath);
                    AtomicFile.Write(FilePath, stream => JsonSerializer.Serialize(stream, FileState(_apps, _streams), AndroidSettingsJsonContext.Default.SettingsFile));
                    _writing = false; return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { lock (_gate) _writing = false; Trace.WriteLine("Save phone audio settings: " + ex.Message); }
    }
    public Task FlushAsync() { lock (_gate) return _save; }
    internal sealed record SettingsFile(int Version, Dictionary<string, AndroidAppAudioSettings> Apps,
        Dictionary<string, AndroidStreamSettings>? Streams = null)
    {
        public ExternalAudioPreference[]? ExternalAudio { get; init; }
        public AirPlayReceiverPreference? AirPlayReceiver { get; init; }
        public BluetoothReceiverPreference? BluetoothReceiver { get; init; }
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    }

    private SettingsFile FileState(Dictionary<string, AndroidAppAudioSettings> apps, Dictionary<string, AndroidStreamSettings> streams) =>
        new(3, apps, streams)
        {
            AdditionalFields = _additionalFields, ExternalAudio = _externalAudio.Length == 0 ? null : _externalAudio,
            AirPlayReceiver = _airPlayReceiver, BluetoothReceiver = _bluetoothReceiver,
        };
}
