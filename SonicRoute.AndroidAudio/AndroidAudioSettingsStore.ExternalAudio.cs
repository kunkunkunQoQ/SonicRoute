using SonicRoute.AirPlay;

namespace SonicRoute.AndroidAudio;

internal sealed record ExternalAudioPreference(string Key, string Name, AndroidApp? App,
    int Volume, bool Muted, string?[] Outputs, bool Visible = true, bool Resume = true)
{
    internal const string AirPlayPrefix = "airplay-source:";
    internal const string SystemPrefix = "pc-system:";
    internal static bool IsSystemKey(string? key) => key?.StartsWith(SystemPrefix, StringComparison.Ordinal) == true &&
        Guid.TryParseExact(key.AsSpan(SystemPrefix.Length), "N", out _);
    internal const string WindowsPrefix = "pc-link:";
    internal const string BluetoothPrefix = "bluetooth-source:";
    internal static bool IsBluetoothKey(string? key) => key?.StartsWith(BluetoothPrefix, StringComparison.Ordinal) == true
        && SrapInvite.IsFingerprint(key[BluetoothPrefix.Length..]);
    internal static string? AndroidKey(AndroidDevice device, string package) =>
        AndroidDeviceIdentity.StableKey(device) != null ? AndroidDeviceIdentity.Key(device) + "\n" + package : null;
    internal static string AirPlayKey(string? senderId, string name) =>
        string.IsNullOrWhiteSpace(senderId) ? AirPlayPrefix + "name:" + name : AirPlayPrefix + "id:" + senderId.ToUpperInvariant();
    internal static string WindowsKey(string peerId, string application) =>
        WindowsPrefix + peerId + ":" + application.ToUpperInvariant();
    internal bool IsAirPlay => Key.StartsWith(AirPlayPrefix, StringComparison.Ordinal);
    internal static bool IsWindowsKey(string? key)
    {
        const int fingerprintLength = 64;
        int separator = WindowsPrefix.Length + fingerprintLength;
        return key != null && key.Length == WindowsPrefix.Length + fingerprintLength * 2 + 1
            && key.StartsWith(WindowsPrefix, StringComparison.Ordinal) && key[separator] == ':'
            && SrapInvite.IsFingerprint(key[WindowsPrefix.Length..separator])
            && SrapInvite.IsFingerprint(key[(separator + 1)..]);
    }
    internal string? DeviceKey => App == null ? null : Key[..Key.IndexOf('\n')];
}

internal sealed record AirPlayReceiverPreference(bool Enabled, string Id);
internal sealed record BluetoothDevicePreference(string Id, bool AutoReconnect, bool Resume);
internal sealed record BluetoothReceiverPreference(bool Enabled, BluetoothDevicePreference[] Devices);

public sealed partial class AndroidAudioSettingsStore
{
    // The array order is the card order. An update replaces a slot and keeps its position.
    private ExternalAudioPreference[] _externalAudio = [];
    private AirPlayReceiverPreference? _airPlayReceiver;
    private BluetoothReceiverPreference? _bluetoothReceiver;
    internal BluetoothReceiverPreference BluetoothReceiver => Volatile.Read(ref _bluetoothReceiver) ?? new(false, []);

    internal void SetBluetoothReceiver(BluetoothReceiverPreference preference)
    {
        lock (_gate)
        {
            Volatile.Write(ref _bluetoothReceiver, preference);
            QueueExternalSave();
        }
    }
    internal IReadOnlyList<ExternalAudioPreference> ExternalAudio => Volatile.Read(ref _externalAudio);
    internal bool AirPlayEnabled { get { lock (_gate) return _airPlayReceiver?.Enabled == true; } }
    internal string AirPlayId
    {
        get
        {
            lock (_gate)
            {
                if (_airPlayReceiver != null) return _airPlayReceiver.Id;
                _airPlayReceiver = new(false, AirPlayIdentity.CreateId());
                QueueExternalSave();
                return _airPlayReceiver.Id;
            }
        }
    }

    internal void SetAirPlayEnabled(bool enabled)
    {
        lock (_gate)
        {
            if ((_airPlayReceiver?.Enabled ?? false) == enabled) return;
            _airPlayReceiver = new(enabled, _airPlayReceiver?.Id ?? AirPlayIdentity.CreateId());
            QueueExternalSave();
        }
    }

    internal ExternalAudioPreference? FindExternalAudio(string? key) => key == null ? null
        : Array.Find(Volatile.Read(ref _externalAudio), p => p.Key == key);

    internal void RememberExternalAudio(ExternalAudioPreference choice)
    {
        lock (_gate)
        {
            int index = Array.FindIndex(_externalAudio, p => p.Key == choice.Key);
            if (index >= 0)
            {
                var previous = _externalAudio[index];
                if (previous == choice || previous with { Outputs = choice.Outputs } == choice
                    && previous.Outputs.SequenceEqual(choice.Outputs, StringComparer.OrdinalIgnoreCase)) return;
                var next = (ExternalAudioPreference[])_externalAudio.Clone();
                next[index] = choice;
                Volatile.Write(ref _externalAudio, next);
            }
            else Volatile.Write(ref _externalAudio, [.. _externalAudio, choice]);
            QueueExternalSave();
        }
    }

    internal void StopExternalAudio(string? key, bool keepCard = false)
        => UpdateExternalAudio(key, choice => choice with { Visible = keepCard, Resume = false });

    internal void UpdateExternalAudio(string? key, Func<ExternalAudioPreference, ExternalAudioPreference> update)
    {
        lock (_gate)
        {
            if (FindExternalAudio(key) is { } choice)
                RememberExternalAudio(update(choice));
        }
    }

    internal void RetireExternalPhone(AndroidDevice device, bool removed)
    {
        string key = AndroidDeviceIdentity.Key(device);
        lock (_gate)
        {
            if (removed && _externalAudio.Any(p => p.DeviceKey == key))
            {
                Volatile.Write(ref _externalAudio, _externalAudio.Where(p => p.DeviceKey != key).ToArray());
                QueueExternalSave();
            }
            foreach (var choice in _externalAudio)
            {
                if (choice.DeviceKey == key)
                    RememberExternalAudio(choice with { Visible = choice.Visible && !removed, Resume = false });
                else if (removed)
                {
                    var remaining = choice.Outputs.Where(id => !AndroidOutputIdentity.TryParseDeviceId(id, out var phone, out _)
                        || phone != key).ToArray();
                    if (remaining.Length != choice.Outputs.Length)
                        RememberExternalAudio(choice with { Outputs = remaining.Length == 0 ? [null] : remaining });
                }
            }
        }
    }

    private ExternalAudioPreference[] MigrateExternalAudio(string oldKey, string newKey, bool keepExisting)
    {
        var converted = new List<ExternalAudioPreference>(_externalAudio.Length);
        foreach (var row in _externalAudio)
        {
            bool move = row.DeviceKey == oldKey;
            string key = move ? newKey + row.Key[oldKey.Length..] : row.Key;
            if (move && keepExisting && _externalAudio.Any(p => p.Key == key)) continue;
            if (!move && !keepExisting && row.DeviceKey == newKey &&
                _externalAudio.Any(p => p.Key == oldKey + row.Key[newKey.Length..])) continue;

            string?[]? outputs = null;
            for (int i = 0; i < row.Outputs.Length; i++)
            {
                if (!AndroidOutputIdentity.TryParseDeviceId(row.Outputs[i], out var phone, out var sink) || phone != oldKey) continue;
                (outputs ??= (string?[])row.Outputs.Clone())[i] = AndroidOutputIdentity.FormatDeviceId(newKey, sink);
            }
            converted.Add(move || outputs != null ? row with { Key = key, Outputs = outputs?.Distinct().ToArray() ?? row.Outputs } : row);
        }
        return converted.SequenceEqual(_externalAudio) ? _externalAudio : converted.ToArray();
    }

    internal static bool IsSavedPhoneKey(string key) => key.StartsWith("device:", StringComparison.Ordinal)
        && key.Length > "device:".Length || key.StartsWith("app:", StringComparison.Ordinal) && SrapInvite.IsFingerprint(key[4..]);

    private void LoadExternalAudio(SettingsFile saved)
    {
        _airPlayReceiver = saved.AirPlayReceiver is { Id: { Length: 12 } id } && id.All(char.IsAsciiHexDigit)
            ? saved.AirPlayReceiver : null;
        _bluetoothReceiver = saved.BluetoothReceiver is { } bluetooth ? bluetooth with
        {
            Devices = (bluetooth.Devices ?? []).Where(d => d?.Id is { Length: > 0 and <= 1024 })
                .DistinctBy(d => d.Id, StringComparer.OrdinalIgnoreCase).ToArray()
        } : null;
        _externalAudio = (saved.ExternalAudio ?? []).Where(choice => choice != null && choice.Name is { Length: <= 1024 }
            && choice.Outputs is { Length: > 0 and <= 128 } && choice.Outputs.All(id => id == null || id.Length <= 1024)
            && (choice.App is { } app
                ? choice.Key is { Length: <= 1024 } key && key.IndexOf('\n') is var split && split > 0
                    && IsSavedPhoneKey(key[..split]) && key[(split + 1)..] == app.Package
                    && (app.IconPng?.Length ?? 0) <= 131072
                : (choice.Key is { Length: <= 128 } airPlay && airPlay.StartsWith(ExternalAudioPreference.AirPlayPrefix, StringComparison.Ordinal))
                    || ((ExternalAudioPreference.IsWindowsKey(choice.Key) || ExternalAudioPreference.IsSystemKey(choice.Key))
                        && !choice.Visible && !choice.Resume)
                    || (ExternalAudioPreference.IsBluetoothKey(choice.Key) && !choice.Resume)))
            .DistinctBy(choice => choice.Key).Select(choice => choice with { Volume = Math.Clamp(choice.Volume, 0, 100) }).ToArray();
    }

    private void QueueExternalSave()
    {
        ++_revision;
        if (!_writing) { _writing = true; _save = Task.Run(SaveAsync); }
    }
}
