#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
using SonicRoute.Native.Product.Views;

namespace SonicRoute.Native.Product;

/// <summary>
/// Native AOT Full-edition bridge connecting Android, AirPlay and Windows Link external sessions and
/// PC-to-phone audio routing into ProductAudio, ProductRouting, and ProductCurrentApp without WPF/NAudio.
/// </summary>
internal sealed partial class ExternalAudioBridge : IDisposable
{
    private readonly Func<PhonePreview?> _tryGetPhone;
    private readonly Func<PhonePreview> _getPhone;
    private readonly Func<AirPlayPreview?> _tryGetAirPlay;
    private readonly Action _onChanged;
    private readonly Func<IEnumerable<string>, CancellationToken, Task>? _prepareSaved;
    private readonly AndroidAudioSettingsStore? _preferences;
    internal WindowsLink? Windows { get; set; }
    internal BluetoothReceiver? Bluetooth { get; set; }
    internal PhonePreview? ExistingPhone => _tryGetPhone();
    internal const string AirPlaySourcePrefix = ExternalAudioPreference.AirPlayPrefix;

    private static string AirPlayVisibilityKey(AirPlayStatus status) =>
        ExternalAudioPreference.AirPlayKey(status.SenderId, status.Sender!);

    internal AudioDeviceInfo? ConnectedAirPlaySender()
    {
        var status = _tryGetAirPlay()?.Status;
        return status is { Stage: AirPlayStage.Connected, Sender: { Length: > 0 } sender }
            ? new AudioDeviceInfo { Id = AirPlayVisibilityKey(status), DisplayName = sender, Flow = EDataFlow.eRender }
            : null;
    }

    internal bool IsQuickPanelSourceVisible(AudioAppInfo app, AppConfig config)
    {
        if (app.ProcessName is { } process && config.HiddenPanelApps.Contains(process, StringComparer.OrdinalIgnoreCase)) return false;
        if (!string.Equals(app.ProcessName, "airplay:receiver", StringComparison.OrdinalIgnoreCase)) return true;
        if (app.ExternalPreferenceKey is { } key) return config.IsDeviceShown(EDataFlow.eRender, key);
        var receiver = _tryGetAirPlay();
        if (receiver?.Status is not { Stage: AirPlayStage.Connected } status || receiver.Source?.Id != app.ExternalSourceId)
            return false;
        return config.IsDeviceShown(EDataFlow.eRender, AirPlayVisibilityKey(status));
    }

    internal IEnumerable<AudioDeviceInfo> AirPlaySenders()
    {
        var connected = ConnectedAirPlaySender();
        foreach (var choice in _preferences?.ExternalAudio ?? [])
            if (choice.IsAirPlay && choice.Visible && choice.Key != connected?.Id)
                yield return new AudioDeviceInfo { Id = choice.Key, DisplayName = choice.Name, Flow = EDataFlow.eRender };
        if (connected != null) yield return connected;
    }

    internal Task PrepareSavedPhoneOutputsAsync(IEnumerable<string> outputs, CancellationToken token) =>
        _prepareSaved?.Invoke(outputs, token) ?? Task.CompletedTask;

    internal ExternalAudioBridge(
        Func<PhonePreview?> tryGetPhone,
        Func<PhonePreview> getPhone,
        Func<AirPlayPreview?> tryGetAirPlay,
        Action onChanged, Func<IEnumerable<string>, CancellationToken, Task>? prepareSaved = null,
        AndroidAudioSettingsStore? preferences = null)
    {
        _tryGetPhone = tryGetPhone;
        _getPhone = getPhone;
        _tryGetAirPlay = tryGetAirPlay;
        _onChanged = onChanged;
        _prepareSaved = prepareSaved;
        _preferences = preferences;
        AppDisplayName.ExternalNameResolver = ResolveExternalDisplayName;
    }

    private string? ResolveExternalDisplayName(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return null;
        string trimmed = identifier.Trim();
        if (string.Equals(trimmed, ExternalAudioSelectors.Any, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAny");
        if (string.Equals(trimmed, ExternalAudioSelectors.Bluetooth, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceBluetooth");
        if (string.Equals(trimmed, ExternalAudioSelectors.Android, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAndroid");
        if (string.Equals(trimmed, ExternalAudioSelectors.AirPlay, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAirPlay");
        if (string.Equals(trimmed, ExternalAudioSelectors.WindowsLink, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceWindows");
        if (trimmed.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["ext:".Length..];
        identifier = trimmed;

        if (ExternalAudioPreference.IsSystemKey(identifier)) return L10n.T("Phone.SystemAudio");
        if (ExternalAudioPreference.IsBluetoothKey(identifier))
            return Bluetooth?.DeviceName(identifier) ?? _preferences?.FindExternalAudio(identifier)?.Name ?? L10n.T("Bluetooth.Tab");
        if (ExternalAudioPreference.IsWindowsKey(identifier))
            return Windows?.Sources.FirstOrDefault(source => source.PreferenceKey == identifier)?.Card().DisplayName
                ?? _preferences?.FindExternalAudio(identifier)?.Name;
        if (string.Equals(identifier, "airplay:receiver", StringComparison.OrdinalIgnoreCase))
            return _tryGetAirPlay()?.Source?.Name ?? "AirPlay";
        if (identifier.StartsWith(AirPlaySourcePrefix, StringComparison.Ordinal))
        {
            var liveAp = _tryGetAirPlay()?.Source;
            if (liveAp != null && string.Equals(liveAp.PreferenceKey, identifier, StringComparison.Ordinal))
                return liveAp.Name;
            return _preferences?.FindExternalAudio(identifier)?.Name ?? "AirPlay";
        }
        if (identifier.IndexOf('\n') > 0 && _preferences?.FindExternalAudio(identifier) is { } directAndroid)
            return directAndroid.Name;
        string pkg = identifier.StartsWith("android:", StringComparison.OrdinalIgnoreCase)
            ? identifier["android:".Length..]
            : identifier;
        static bool IsMeaningful(string? candidate, string package) =>
            !string.IsNullOrWhiteSpace(candidate) && !string.Equals(candidate.Trim(), package, StringComparison.OrdinalIgnoreCase);

        var phone = _tryGetPhone();
        if (phone != null)
        {
            // Package-only identifiers from old cards carry no device or Android user.
            var profiles = phone.Store.Profiles.Where(p => p.LastDevice != null).Take(2).ToArray();
            if (profiles.Length != 1) return null;
            var owner = profiles[0];
            string ownerKey = AndroidDeviceIdentity.Key(owner.LastDevice!);
            foreach (var src in phone.Sources.Sources)
            {
                if (phone.Store.FindProfile(src.Device)?.Id != owner.Id || !string.Equals(src.App.Package, pkg, StringComparison.OrdinalIgnoreCase)) continue;
                if (src.App.IsDeviceAudio) return phone.Store.GetDisplayName(src.Device);
                if (IsMeaningful(src.App.Name, pkg)) return src.App.Name;
            }
            if (phone.Displays.FindByPackage(pkg) is { } display && phone.Store.FindProfile(display.Device)?.Id == owner.Id)
            {
                if (display.App.IsDeviceAudio) return phone.Store.GetDisplayName(display.Device);
                if (IsMeaningful(display.App.Name, pkg)) return display.App.Name;
            }
            if (phone.TryGetCachedAppName(ownerKey, pkg) is { } cachedAppName)
                return cachedAppName;
            foreach (var choice in _preferences?.ExternalAudio ?? phone.Settings.ExternalAudio)
            {
                if (choice.DeviceKey == ownerKey && choice.App is { } saved && string.Equals(saved.Package, pkg, StringComparison.OrdinalIgnoreCase)
                    && !saved.IsDeviceAudio && IsMeaningful(saved.Name, pkg))
                    return saved.Name;
            }
            var pinned = owner.RetainedApps.FirstOrDefault(a => string.Equals(a.Package, pkg, StringComparison.OrdinalIgnoreCase));
            if (pinned != null)
            {
                if (pinned.IsDeviceAudio) return phone.Store.GetProfileDisplayName(owner);
                if (IsMeaningful(pinned.Name, pkg)) return pinned.Name;
            }
        }
        return null;
    }

    internal static bool IsSystemStream(string? id) => id?.StartsWith(ExternalAudioPreference.SystemPrefix, StringComparison.Ordinal) == true;

    private static AudioAppInfo SystemApp(PhonePreview phone, SystemPhoneStream stream, bool live) => new()
    {
        ProcessId = 0, ExternalSourceId = stream.Id, ExternalPreferenceKey = stream.Key, ProcessName = stream.Key,
        DisplayName = L10n.T("Phone.SystemAudio"), SourceLabel = phone.Store.GetDisplayName(stream.Device),
        HasActiveSession = live, IsExternalOffline = !live
    };

    internal void AppendSystemApps(List<AudioAppInfo> result, bool includeStarting = false)
    {
        if (_tryGetPhone() is not { } phone) return;
        foreach (var stream in phone.SystemStreams)
        {
            bool live = stream.Playing;
            if (live || includeStarting) result.Insert(0, SystemApp(phone, stream, live));
        }
    }

    internal async Task AddSystemPhoneAsync(SystemPhoneStream stream, AndroidDevice target)
    {
        if (_tryGetPhone() is not { } phone || !phone.Connections.IsCurrent(target) ||
            !ReferenceEquals(FindSession(stream.Id), stream.Playback)) throw new SrapException("stale_session");
        var app = SystemApp(phone, stream, true);
        var outputs = GetExternalOutputs(app);
        string key = AndroidDeviceIdentity.Key(target);
        if (outputs.Any(id => AndroidOutputIdentity.TryParseDeviceId(id, out var device, out _) &&
            string.Equals(device, key, StringComparison.OrdinalIgnoreCase))) return;
        string endpoint = AndroidOutputIdentity.FormatDeviceId(key, AndroidOutputSink.Current.Key);
        var result = await SetExternalOutputsAsync(app, [.. outputs, endpoint], outputs[0]).ConfigureAwait(false);
        if (result.Text.StartsWith("error:", StringComparison.Ordinal))
            throw new InvalidOperationException(RouteFeedback.Notice(result.Text) ?? result.Text);
    }

    internal void AppendExternalApps(List<AudioAppInfo> result, bool includeOffline = true)
    {
        AppendSystemApps(result, includeOffline);
        Bluetooth?.AppendLiveCards(result);
        if (Windows is { } link)
            foreach (var source in link.Sources) result.Add(source.Card());
        var phone = _tryGetPhone();
        var airPlay = _tryGetAirPlay()?.Source;
        var sources = phone?.Sources.Sources ?? [];
        if (!includeOffline)
        {
            foreach (var source in sources)
                if (source.Session.State.State == CaptureState.Receiving)
                {
                    if (source.Device.IsApp && !source.App.IsDeviceAudio)
                        phone!.EnqueueAppMetadataResolution(source.Device, source.App.Package);
                    result.Add(AndroidCard(source.App, phone!.Store.GetDisplayName(source.Device),
                        ExternalAudioPreference.AndroidKey(source.Device, source.App.Package), source));
                }
            if (airPlay != null) result.Add(AirPlayCard(airPlay.Name, airPlay.PreferenceKey, airPlay));
            return;
        }
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in result)
        {
            if (!string.IsNullOrWhiteSpace(existing.ExternalPreferenceKey)) added.Add(existing.ExternalPreferenceKey!);
            if (!string.IsNullOrWhiteSpace(existing.ExternalSourceId)) added.Add(existing.ExternalSourceId!);
        }
        foreach (var choice in _preferences?.ExternalAudio ?? phone?.Settings.ExternalAudio ?? [])
        {
            if (ExternalAudioPreference.IsWindowsKey(choice.Key))
            {
                if (!added.Contains(choice.Key) && (choice.Visible || PcRoutingApi.Groups?.OwnsPlayback("ext:" + choice.Key) == true))
                {
                    result.Add(WindowsLinkCard(choice.Name, choice.Key));
                    added.Add(choice.Key);
                }
                continue;
            }
            if (!choice.Visible) continue;
            if (ExternalAudioPreference.IsBluetoothKey(choice.Key))
            {
                if (!added.Contains(choice.Key))
                {
                    result.Add(BluetoothCard(Bluetooth?.DeviceName(choice.Key) ?? choice.Name, choice.Key));
                    added.Add(choice.Key);
                }
            }
            else if (choice.App is { } app)
            {
                var profile = phone?.Store.Profiles.FirstOrDefault(p => AndroidDeviceIdentity.StableKey(p.LastDevice) == choice.DeviceKey);
                if (profile == null || phone == null) continue;
                var live = sources.FirstOrDefault(source => source.App.Package == app.Package &&
                    AndroidDeviceIdentity.Matches(profile.LastDevice, source.Device));
                if (live != null && live.Device.IsApp && !live.App.IsDeviceAudio)
                    phone.EnqueueAppMetadataResolution(live.Device, live.App.Package);
                string name = phone.Store.GetProfileDisplayName(profile);
                result.Add(AndroidCard(live?.App ?? app, name, choice.Key, live));
                if (live != null) added.Add(live.Id);
            }
            else if (choice.IsAirPlay)
            {
                var live = airPlay?.PreferenceKey == choice.Key ? airPlay : null;
                result.Add(AirPlayCard(live?.Name ?? choice.Name, choice.Key, live));
                if (live != null) added.Add(live.Id);
            }
        }
        if (phone != null)
        {
            foreach (var source in sources)
                if (!added.Contains(source.Id))
                {
                    if (source.Device.IsApp && !source.App.IsDeviceAudio)
                        phone.EnqueueAppMetadataResolution(source.Device, source.App.Package);
                    result.Add(AndroidCard(source.App, phone.Store.GetDisplayName(source.Device),
                        ExternalAudioPreference.AndroidKey(source.Device, source.App.Package), source));
                }
        }
        if (airPlay != null && !added.Contains(airPlay.Id))
            result.Add(AirPlayCard(airPlay.Name, airPlay.PreferenceKey, airPlay));
    }

    internal List<AudioAppInfo> GetKnownExternalSources()
    {
        var list = new List<AudioAppInfo>();
        AppendExternalApps(list, includeOffline: true);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in list)
        {
            if (!string.IsNullOrWhiteSpace(app.ExternalPreferenceKey)) seen.Add(app.ExternalPreferenceKey!);
            if (!string.IsNullOrWhiteSpace(app.ProcessName)) seen.Add(app.ProcessName!);
        }
        foreach (var choice in _preferences?.ExternalAudio ?? _tryGetPhone()?.Settings.ExternalAudio ?? [])
        {
            if (string.IsNullOrWhiteSpace(choice.Key) || !seen.Add(choice.Key)) continue;
            if (ExternalAudioPreference.IsBluetoothKey(choice.Key))
                list.Add(BluetoothCard(Bluetooth?.DeviceName(choice.Key) ?? choice.Name, choice.Key));
            else if (ExternalAudioPreference.IsWindowsKey(choice.Key))
                list.Add(WindowsLinkCard(choice.Name, choice.Key));
            else if (choice.IsAirPlay)
                list.Add(AirPlayCard(choice.Name, choice.Key, live: null));
            else if (choice.App is { } savedApp)
                list.Add(AndroidCard(savedApp, L10n.T("Auto.ExtSourceAndroid"), choice.Key, live: null));
        }
        if (Bluetooth != null)
        {
            foreach (var dev in Bluetooth.Devices)
                if (seen.Add(dev.Key))
                    list.Add(BluetoothCard(dev.Name, dev.Key));
        }
        return list;
    }

    private static AudioAppInfo BluetoothCard(string name, string key) => new()
    {
        ProcessId = 0, ExternalSourceId = key, ExternalPreferenceKey = key,
        ProcessName = key, DisplayName = name, SourceLabel = L10n.T("Bluetooth.Tab"),
        HasActiveSession = false, IsExternalOffline = true,
    };

    private static AudioAppInfo WindowsLinkCard(string name, string key) => new()
    {
        ProcessId = 0, ExternalSourceId = key, ExternalPreferenceKey = key,
        ProcessName = key, DisplayName = name, SourceLabel = L10n.T("WindowsLink.Enable"),
        HasActiveSession = false, IsExternalOffline = true,
    };

    private static AudioAppInfo AndroidCard(AndroidApp app, string phoneName, string? key, AndroidAudioSource? live)
    {
        var targets = live?.CaptureTargets;
        string displayName = targets != null
            ? (targets.DeviceMedia ? phoneName : live!.DynamicDisplayName ?? app.Name)
            : (app.IsDeviceAudio ? phoneName : app.Name);
        byte[]? iconPng = targets != null
            ? (targets.DeviceMedia ? null : live!.DynamicIconPng ?? app.IconPng)
            : app.IconPng;
        return new()
        {
            ProcessId = 0, ExternalSourceId = live?.Id ?? key, ExternalPreferenceKey = key,
            ProcessName = "android:" + app.Package, DisplayName = displayName,
            SourceLabel = string.Format(L10n.T(live?.Device.IsApp == true ? "Phone.AppCaptureSource" : "Phone.FromDevice"), phoneName),
            ExternalIconPng = iconPng,
            HasActiveSession = live?.Session.State.State == CaptureState.Receiving,
            IsExternalOffline = live?.Session.State.State != CaptureState.Receiving,
        };
    }

    private static AudioAppInfo AirPlayCard(string name, string? key, AirPlayAudioOutput? live) =>
        new()
        {
            ProcessId = 0, ExternalSourceId = live?.Id ?? key, ExternalPreferenceKey = key, ProcessName = "airplay:receiver",
            DisplayName = name, SourceLabel = "AirPlay", HasActiveSession = live != null, IsExternalOffline = live == null,
        };

    private ExternalAudioPreference? FindPreference(AudioAppInfo app) =>
        IsWindowsSource(app.ExternalSourceId) && !app.IsExternalOffline ? null :
            (_preferences ?? _tryGetPhone()?.Settings)?.FindExternalAudio(app.ExternalPreferenceKey);

    private static bool IsWindowsSource(string? id) => id?.StartsWith(WindowsLinkReceive.Prefix, StringComparison.Ordinal) == true;

    internal NativeAppIconService.IconBitmap? GetExternalIcon(AudioAppInfo app) => Windows?.FindSource(app.ExternalSourceId)?.Icon;

    internal UiIcon? GetExternalGlyph(AudioAppInfo app)
    {
        if (app.ExternalSourceId is { Length: > 0 } extId && _tryGetPhone()?.Sources.FindSource(extId) is { CaptureTargets.DeviceMedia: true })
            return UiIcon.Phone;
        string? pref = app.ExternalPreferenceKey;
        if (ExternalAudioPreference.IsBluetoothKey(pref) || ExternalAudioPreference.IsBluetoothKey(app.ProcessName))
            return UiIcon.Bluetooth;
        if (ExternalAudioPreference.IsSystemKey(pref) || ExternalAudioPreference.IsSystemKey(app.ProcessName))
            return UiIcon.Speaker;
        if (string.Equals(app.ProcessName, "airplay:receiver", StringComparison.OrdinalIgnoreCase) ||
            pref?.StartsWith(AirPlaySourcePrefix, StringComparison.Ordinal) == true)
            return UiIcon.AirPlay;
        if (ExternalAudioPreference.IsWindowsKey(pref) || ExternalAudioPreference.IsWindowsKey(app.ProcessName))
            return WindowsLinkUi.DeviceIcon;
        if (string.Equals(app.ProcessName, "android:sonicroute:device-audio", StringComparison.OrdinalIgnoreCase))
            return UiIcon.Phone;
        if (Windows?.FindSource(app.ExternalSourceId)?.App.DeviceAudio == true)
            return WindowsLinkUi.DeviceIcon;
        if (app.IsExternalOffline && pref != null && pref.IndexOf('\n') > 0 &&
            (pref.StartsWith("device:", StringComparison.Ordinal) ||
             pref.StartsWith("app:", StringComparison.Ordinal) ||
             pref.StartsWith("endpoint:", StringComparison.Ordinal)))
            return UiIcon.Phone;
        return null;
    }

    internal async Task StopExternalSourceAsync(AudioAppInfo app)
    {
        string? id = app.ExternalSourceId;
        if (id == null) return;
        if (IsSystemStream(id))
        {
            if (_tryGetPhone()?.FindSystemSource(id) is { } stream)
            {
                stream.Stop();
                await stream.Ended.ConfigureAwait(false);
            }
            return;
        }
        if (ExternalAudioPreference.IsBluetoothKey(id))
        {
            if (Bluetooth is { } receiver) await receiver.DisconnectAsync(id, hideSource: true).ConfigureAwait(false);
            return;
        }
        if (IsWindowsSource(id))
        {
            if (Windows?.FindSource(id) is { } windows)
                await windows.Peer.StopReceivingAsync(windows, notify: true).ConfigureAwait(false);
            else if (app.ExternalPreferenceKey is { Length: > 0 } winKey)
            {
                _preferences?.StopExternalAudio(winKey);
                _onChanged();
            }
            return;
        }
        var phone = _tryGetPhone();
        if (phone?.Sources.FindSource(id) is { } live)
            await phone.Sources.RemoveAsync(live.Id).ConfigureAwait(false);
        else if (_tryGetAirPlay() is { } airPlay && airPlay.Source is { } sender
            && (sender.Id == id || sender.PreferenceKey != null && sender.PreferenceKey == app.ExternalPreferenceKey))
            airPlay.Disconnect(sender.Id);
        else if (FindPreference(app) is { } choice)
        {
            if (choice.App != null && phone?.Store.Profiles.FirstOrDefault(p => AndroidDeviceIdentity.StableKey(p.LastDevice) == choice.DeviceKey)
                ?.LastDevice is { } device)
                await phone.Sources.RemoveApplicationAsync(device, choice.App.Package).ConfigureAwait(false);
            else _preferences?.StopExternalAudio(choice.Key);
            phone?.QueueSourceReconciliation(refreshRoutes: false);
            _onChanged();
        }
    }

    internal static string?[] ResolveAvailableOutputs(string?[] desired)
    {
        if (desired.Length == 1 && desired[0] == null) return desired;
        HashSet<string>? windows = null;
        var active = new List<string?>(desired.Length);
        foreach (string? id in desired)
        {
            if (id == null || id == AndroidAudioSession.SourcePhoneOutputId) active.Add(id);
            else if (PluginHost.IsSink(id))
            {
                if (PluginHost.Available(id)) active.Add(id);
            }
            else if (AndroidOutputIdentity.IsPhoneOutput(id))
            {
                if (PcRoutingApi.ResolvePersistentOutputId(id) is { } available) active.Add(available);
            }
            else
            {
                if (windows == null)
                {
                    try { windows = ProductAudio.Devices(Flow.Render).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase); }
                    catch (Exception error)
                    {
                        ExceptionDiagnostics.Record("ExternalAudio.ResolveOutputs", error);
                        windows = new(StringComparer.OrdinalIgnoreCase);
                    }
                }
                var endpoint = AudioPolicyConfig.UnpackDeviceId(id);
                if (windows.Contains(endpoint)) active.Add(endpoint);
            }
        }
        return active.Count == 0 ? [null] : active.ToArray();
    }

    internal IPhoneAudioSession? FindSession(string? externalSourceId)
    {
        if (string.IsNullOrWhiteSpace(externalSourceId)) return null;
        if (IsSystemStream(externalSourceId)) return _tryGetPhone()?.FindSystemSource(externalSourceId) is { Playing: true } stream ? stream.Playback : null;
        if (ExternalAudioPreference.IsBluetoothKey(externalSourceId)) return Bluetooth?.PlaybackFor(externalSourceId);
        if (IsWindowsSource(externalSourceId)) return Windows?.FindSource(externalSourceId)?.Playback;
        if (_tryGetPhone()?.Sources.FindSource(externalSourceId) is { } src)
            return src.Session;
        if (_tryGetAirPlay()?.Source is { } ap && string.Equals(ap.Id, externalSourceId, StringComparison.Ordinal))
            return ap;
        return null;
    }

    internal static event Action? PeakActivity
    {
        add => AndroidPcmSource.PeakActivity += value;
        remove => AndroidPcmSource.PeakActivity -= value;
    }

    internal (bool Active, float Peak) ReadPeak(string? sourceId, bool consume = true)
    {
        var session = FindSession(sourceId);
        return session?.State is { State: CaptureState.Receiving, Muted: false, Volume: > 0 } && session.Pcm is { } pcm
            ? pcm.ReadMeterPeak(consume) : (false, 0f);
    }

    internal VolumeState ReadExternalVolume(AudioAppInfo app)
    {
        var session = FindSession(app.ExternalSourceId);
        if (session == null || session.State.State != CaptureState.Receiving)
            return FindPreference(app) is { } saved ? new(saved.Volume, saved.Muted, 0) : new(-1, false, 0);
        return new(session.State.Volume, session.State.Muted, 1);
    }

    internal VolumeState SetExternalVolume(string? sourceId, int? level = null, bool? mute = null, int delta = 0, bool toggle = false, bool notify = true)
    {
        var session = FindSession(sourceId)
            ?? throw new InvalidOperationException(L10n.T("Ov.NoOutputSession"));
        lock (session)
        {
            var state = session.State;
            if (state.State != CaptureState.Receiving || RequiresConfirmedOutput(sourceId) && !ReferenceEquals(session, FindSession(sourceId)))
                throw new InvalidOperationException(L10n.T("Ov.NoOutputSession"));
            if (level.HasValue || delta != 0)
            {
                int targetVol = Math.Clamp(level ?? (state.Volume + delta), 0, 100);
                session.SetVolume(targetVol);
            }
            if (mute.HasValue || toggle)
            {
                bool targetMute = mute ?? !state.Muted;
                session.SetMute(targetMute);
            }
            var after = session.State;
            if (RequiresConfirmedOutput(sourceId) && !ReferenceEquals(session, FindSession(sourceId)))
                throw new InvalidOperationException(L10n.T("Ov.NoOutputSession"));
            if (notify) _onChanged();
            return new(after.Volume, after.Muted, 1);
        }
    }

    internal string[] GetExternalOutputs(AudioAppInfo app, bool includeRequiredPhonePlayback = false)
    {
        var session = FindSession(app.ExternalSourceId);
        if (session?.State.State != CaptureState.Receiving && FindPreference(app) is { } saved)
            return saved.Outputs.Select(id => id ?? AudioService.SystemDefaultDeviceId).ToArray();
        if (session is IMultiOutputAudioSession multi)
        {
            var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool localRequired = session is AndroidAudioSession { State.Device.IsApp: true };
            foreach (string? id in multi.GetOutputs())
            {
                if (localRequired && !includeRequiredPhonePlayback && id == AndroidAudioSession.SourcePhoneOutputId) continue;
                list.Add(string.IsNullOrWhiteSpace(id) || AudioService.IsSystemDefault(id)
                    ? AudioService.SystemDefaultDeviceId
                    : AudioPolicyConfig.UnpackDeviceId(id));
            }
            if ((!localRequired || includeRequiredPhonePlayback) && multi is AndroidAudioSession android && android.UsesSourcePhonePlayback)
                list.Add(AndroidAudioSession.SourcePhoneOutputId);
            if (list.Count == 0 && !localRequired) list.Add(AudioService.SystemDefaultDeviceId);
            return list.ToArray();
        }
        string? single = session?.State.OutputId;
        return [string.IsNullOrWhiteSpace(single) ? AudioService.SystemDefaultDeviceId : AudioPolicyConfig.UnpackDeviceId(single)];
    }

    // Settings and all-app commands use a device-qualified address, while the
    // source handset's session records its own native playback as a local alias.
    internal string? AddressedOutput(AudioAppInfo app, string? id)
    {
        if (id == AndroidAudioSession.SourcePhoneOutputId && FindSession(app.ExternalSourceId)?.State.Device is { } device)
            return AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(device), AndroidOutputSink.Current.Key);
        if (id == AndroidAudioSession.SourcePhoneOutputId && FindPreference(app)?.DeviceKey is { } key)
            return AndroidOutputIdentity.FormatDeviceId(key, AndroidOutputSink.Current.Key);
        return id;
    }

    internal async Task<ControlReply> SetExternalOutputAsync(AudioAppInfo app, string id)
    {
        if (PcRoutingApi.Groups is { } groups &&
            await groups.SelectAppAsync(app, id, null).ConfigureAwait(false) is { } grouped) return grouped;
        if (AudioGroup.IsTarget(id)) return new("error: invalid_group_target");
        var session = FindSession(app.ExternalSourceId);
        if (session == null) return new("error: external_session_unavailable");
        if (session is AndroidAudioSession { State.Device.IsApp: true } || RequiresConfirmedOutput(app.ExternalSourceId))
            return await SetExternalOutputsAsync(app, [id]).ConfigureAwait(false);
        try
        {
            await session.SetOutputAsync(AudioService.IsSystemDefault(id) ? null : id).ConfigureAwait(false);
            _onChanged();
            var state = session.State;
            if (!ReferenceEquals(session, FindSession(app.ExternalSourceId)) || state.State != CaptureState.Receiving)
                return new("error: external_session_unavailable");
            string? actual = AddressedOutput(app, state.OutputId ?? AudioService.SystemDefaultDeviceId);
            return string.Equals(actual, AddressedOutput(app, id), StringComparison.OrdinalIgnoreCase)
                ? new("ok") : new("error: output_readback_mismatch");
        }
        catch (Exception ex) { return new("error: " + ex.Message); }
    }

    internal async Task<ControlReply> SetExternalOutputsAsync(AudioAppInfo app, string[] outputs, string? preferred = null)
    {
        if (PcRoutingApi.Groups is { } groups &&
            await groups.SelectAppAsync(app, preferred ?? outputs.FirstOrDefault() ?? AudioService.SystemDefaultDeviceId,
                outputs).ConfigureAwait(false) is { } grouped) return grouped;
        return await ApplyExternalOutputsAsync(app, outputs, preferred).ConfigureAwait(false);
    }

    internal async Task<ControlReply> ApplyExternalOutputsAsync(AudioAppInfo app, string[] outputs, string? preferred)
    {
        if (PluginHost.IsSource(app)) return new("error: unsupported_output");
        if (AudioGroup.IsTarget(preferred) || outputs.Any(AudioGroup.IsTarget)) return new("error: invalid_group_target");
        var session = FindSession(app.ExternalSourceId);
        if (session is not IMultiOutputAudioSession multi)
            return new("error: external_session_unavailable");
        bool confirmed = RequiresConfirmedOutput(app.ExternalSourceId);
        bool Current() => ReferenceEquals(session, FindSession(app.ExternalSourceId)) && session.State.State == CaptureState.Receiving;
        try
        {
            var normalized = outputs
                .Select(id => string.IsNullOrWhiteSpace(id) || AudioService.IsSystemDefault(id) ? null : id)
                .ToArray();
            if (normalized.Length == 0) normalized = [null];
            if (session is AndroidAudioSession { State.Device: { IsApp: true } source })
                normalized = AppCapturePermission.WithLocalPlayback(source, normalized);
            if (preferred != null && session is AndroidAudioSession android)
            {
                var state = android.State;
                if (state.Device is not { } device || state.State != CaptureState.Receiving)
                    return new("error: external_session_unavailable");
                var sourceKey = AndroidDeviceIdentity.Key(device);
                bool Own(string? id) => AndroidOutputIdentity.TryParseDeviceId(id, out var key, out _) &&
                    string.Equals(sourceKey, key, StringComparison.OrdinalIgnoreCase);
                string? Canonical(string? id) => AudioService.IsSystemDefault(id) || id == null ? null
                    : string.Equals(id, AndroidAudioSession.SourcePhoneOutputId, StringComparison.OrdinalIgnoreCase) ||
                      Own(id) && AndroidOutputIdentity.IsPhoneCurrentOutput(id)
                        ? AndroidAudioSession.SourcePhoneOutputId : AudioPolicyConfig.UnpackDeviceId(id);
                normalized = normalized.Select(Canonical).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string? expected = Canonical(preferred);
                if (!normalized.Contains(expected, StringComparer.OrdinalIgnoreCase) ||
                    expected != null && normalized.Contains(null))
                    return new("error: output_unavailable");
                if (normalized.Contains(AndroidAudioSession.SourcePhoneOutputId) &&
                    (expected == AndroidAudioSession.SourcePhoneOutputId && normalized.Length > 1 || normalized.Any(Own)))
                    return new("error: " + L10n.T("Group.OriginalPrimary"));
                bool Active() => Current() && ReferenceEquals(android.State.Device, device) &&
                    ReferenceEquals(android.State.App, state.App);
                await android.SetSelectedOutputsAsync(normalized, expected, Active).ConfigureAwait(false);
                _onChanged();
                if (!Active()) return new("error: external_session_unavailable");
                if (!string.Equals(Canonical(android.State.OutputId), expected, StringComparison.OrdinalIgnoreCase))
                    return new("error: output_readback_mismatch");
            }
            else if ((confirmed || preferred != null) && session is AirPlayAudioOutput playback)
            {
                if (normalized.Contains(AndroidAudioSession.SourcePhoneOutputId, StringComparer.OrdinalIgnoreCase))
                    return new("error: output_unavailable");
                normalized = normalized.Select(id => id == null ? null : AudioPolicyConfig.UnpackDeviceId(id)).ToArray();
                string? expected = null;
                if (preferred != null)
                {
                    preferred = AudioService.IsSystemDefault(preferred) ? AudioService.SystemDefaultDeviceId
                        : AudioPolicyConfig.UnpackDeviceId(preferred);
                    expected = preferred == AudioService.SystemDefaultDeviceId ? null : preferred;
                    if (!normalized.Contains(expected, StringComparer.OrdinalIgnoreCase) ||
                        expected != null && normalized.Contains(null))
                        return new("error: output_unavailable");
                }
                if (!confirmed && !Current()) return new("error: external_session_unavailable");
                await playback.SetConfirmedOutputsAsync(normalized, expected).ConfigureAwait(false);
                if (!confirmed) _onChanged();
            }
            else
            {
                await multi.SetOutputsAsync(normalized).ConfigureAwait(false);
                _onChanged();
            }
            if (!ReferenceEquals(session, FindSession(app.ExternalSourceId)) || session.State.State != CaptureState.Receiving)
                return new("error: external_session_unavailable");
            if ((confirmed || session is AirPlayAudioOutput) && preferred != null &&
                !string.Equals(session.State.OutputId ?? AudioService.SystemDefaultDeviceId, preferred, StringComparison.OrdinalIgnoreCase))
                return new("error: output_readback_mismatch");
            var requested = normalized.Select(id => AddressedOutput(app, id ?? AudioService.SystemDefaultDeviceId))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return requested.SetEquals(GetExternalOutputs(app, includeRequiredPhonePlayback: true).Select(id => AddressedOutput(app, id)))
                ? new("ok") : new("error: output_readback_mismatch");
        }
        catch (Exception ex)
        {
            if (confirmed && ex is not OperationCanceledException) ExceptionDiagnostics.Record("ExternalAudio.SetOutputs", ex);
            return new("error: " + ex.Message);
        }
    }

    internal static bool DefaultPrimaryConflict(string? source, string? preferred, string[] outputs) =>
        preferred != null && !AudioService.IsSystemDefault(preferred) && !AudioGroup.IsTarget(preferred) &&
        !string.Equals(preferred, AndroidAudioSession.SourcePhoneOutputId, StringComparison.OrdinalIgnoreCase) &&
        outputs.Length > 1 && outputs.Any(AudioService.IsSystemDefault);

    private static bool RequiresConfirmedOutput(string? id) => IsWindowsSource(id) || IsSystemStream(id) || ExternalAudioPreference.IsBluetoothKey(id);

    internal Endpoint[] GetPhoneOutputs(AudioAppInfo? menuTarget = null, bool includeCurrent = false) =>
        new OutputCatalog(this, []).For(menuTarget, includeCurrent);

    // Owned by one view read. Share playback discovery, but never give an
    // offline source live outputs or route a phone back into its own capture.
    internal struct OutputCatalog(ExternalAudioBridge? bridge, Endpoint[] windows)
    {
        private readonly PhonePreview? _phone = bridge?.ExistingPhone;
        private AndroidDevice[]? _devices, _physical;
        private Endpoint[]? _common;
        private AndroidDevice? _lastDevice;
        private Endpoint[]? _lastOutputs;

        internal Endpoint[] For(AudioAppInfo? menuTarget, bool includeCurrent = true)
        {
            if (_phone is not { } phone) return windows;
            var source = menuTarget?.ExternalSourceId is { } id ? phone.Sources.FindSource(id) : null;
            if (menuTarget is { IsExternal: true } && !PluginHost.IsSource(menuTarget) &&
                source == null && bridge!.FindSession(menuTarget.ExternalSourceId) == null) return windows;

            bool current = menuTarget != null || includeCurrent;
            if (source == null && current && _common != null) return _common;
            if (source != null && ReferenceEquals(_lastDevice, source.Device) && _lastOutputs != null) return _lastOutputs;

            _devices ??= phone.Store.Profiles.Select(p => phone.Connections.ForFeature(p.LastDevice, PhoneFeature.Playback))
                .OfType<AndroidDevice>().ToArray();
            var devices = source == null ? _devices : (_physical ??= Array.FindAll(_devices, static d => !d.IsApp));
            var extra = BuildOutputs(phone, devices, source, current);
            Endpoint[] result = extra.Length == 0 ? windows : windows.Length == 0 ? extra : [.. windows, .. extra];
            if (source != null) (_lastDevice, _lastOutputs) = (source.Device, result);
            else if (current) _common = result;
            return result;
        }
    }

    private static Endpoint[] BuildOutputs(PhonePreview phone, AndroidDevice[] devices, AndroidAudioSource? source, bool currentOutputs)
    {
        if (devices.Length == 0) return [];
        var list = new List<Endpoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliases = currentOutputs ? ConfigService.Load().DeviceNames : null;
        void AddCurrent(string key, bool own, string phoneName)
        {
            string current = AndroidOutputIdentity.FormatDeviceId(key, AndroidOutputSink.Current.Key);
            string? alias = aliases?.GetValueOrDefault(current);
            string name = string.IsNullOrWhiteSpace(alias) ? L10n.T("Phone.NativeAudioOutput") : alias;
            if (string.IsNullOrWhiteSpace(alias) && devices.Length > 1 && !own) name += " · " + phoneName;
            list.Add(new(own ? AndroidAudioSession.SourcePhoneOutputId : current, name, VisibilityId: own ? current : null));
        }
        void AddDevice(AndroidDevice online)
        {
            string key = AndroidDeviceIdentity.Key(online);
            if (!seen.Add(key)) return;
            if (source?.Device.IsApp == true && AndroidDeviceIdentity.Matches(source.Device, online)) return;
            string phoneName = phone.Store.GetDisplayName(online);
            if (aliases != null)
            {
                bool own = source != null && AndroidDeviceIdentity.Matches(source.Device, online);
                AddCurrent(key, own, phoneName);
                if (source != null && !own) return;
            }
            var profile = phone.Store.FindProfile(online);
            var sinks = profile?.OutputSinks is { Count: > 0 } configured
                ? AndroidOutputSink.NormalizeList(configured)
                : [AndroidOutputSink.DefaultSpeaker];
            foreach (var sink in sinks)
            {
                if (sink.Kind == AndroidOutputSinkKind.Current) continue;
                string devId = AndroidOutputIdentity.FormatDeviceId(key, sink.Key);
                string label = PhoneAppPresentation.OutputLabel(sink, phoneName);
                list.Add(new Endpoint(devId, label));
            }
        }
        foreach (var device in devices) AddDevice(device);
        return list.ToArray();
    }

    internal string? GetPhoneRoute(int pid, out bool exclusive)
    {
        exclusive = false;
        return pid > 0 ? _tryGetPhone()?.Pc.GetPersistedEndpoint(pid, out exclusive) : null;
    }

    internal (bool Success, int HResult, string Message) RoutePcAppToPhone(int pid, string targetDeviceId, bool silenceLocal)
    {
        if (pid <= 0) return (false, -1, L10n.T("Phone.Err.InvalidProcessId"));
        if (!AndroidOutputIdentity.TryParseDeviceId(targetDeviceId, out string phoneKey, out _))
            return (false, -1, L10n.T("Phone.Err.InvalidPhoneOutputDevice"));
        var phone = _getPhone();
        var connected = phone.Connections.ResolveFeatureKey(phoneKey, PhoneFeature.Playback);
        if (connected == null || !phone.Operations.CanPlayPcm(connected))
            return (false, -1, L10n.T("Phone.Err.PhoneOffline"));
        if (connected.IsApp && phone.Store.FindProfile(connected) is { } profile && phone.SystemStream(profile.Id)?.Device.IsApp == true)
            return (false, -1, L10n.T("Phone.SystemBusy"));
        var result = phone.Pc.RouteProcess(pid, targetDeviceId, connected, silenceLocal);
        if (result.Success) _onChanged();
        return result;
    }

    internal bool StopPcAppToPhone(int pid, bool restorePreviousEndpoint)
    {
        var phone = _tryGetPhone();
        if (phone == null) return false;
        bool stopped = phone.Pc.StopProcess(pid, restorePreviousEndpoint);
        if (stopped) _onChanged();
        return stopped;
    }

    internal int StopAllPcToPhone(bool restorePreviousEndpoint = true)
    {
        var phone = _tryGetPhone();
        if (phone == null) return 0;
        int count = phone.Pc.StopAll(restorePreviousEndpoint);
        foreach (var stream in phone.SystemStreams) { stream.Stop(); count++; }
        if (count > 0) _onChanged();
        return count;
    }

    internal bool IsVirtualDisplayWindow(nint hwnd) =>
        hwnd != 0 && _tryGetPhone() is { } phone && phone.Displays.OwnsWindow(hwnd);

    internal string? TryResolveVirtualDisplayPackage(nint hwnd, int pid)
    {
        if (_tryGetPhone() is not { } phone) return null;
        if (phone.Displays.FindApplication(hwnd, pid) is { } match)
            return "android:" + match.App.Package;
        return null;
    }

    internal string? ResolveAutomationWindow(nint hwnd, int pid) => TryResolveVirtualDisplayPackage(hwnd, pid)
        ?? (hwnd != 0 && _tryGetAirPlay()?.MirrorWindowHandle == hwnd ? "airplay:receiver" : null);

    internal IEnumerable<AudioAppInfo> GetWindowTriggerApps()
    {
        if (_tryGetPhone() is { } phone)
            foreach (var app in phone.Displays.GetOpenApplications())
                yield return AndroidCard(app, app.Name, null, null);
        if (_tryGetAirPlay()?.MirrorWindowHandle is { } hwnd && hwnd != 0)
            yield return AirPlayCard("AirPlay", null, null);
    }

    internal IPcProcessSilenceLease? AcquireLocalSilenceLease(int pid) => PhoneMirrorIsolation.AcquireLegacy(pid);

    public void Dispose()
    {
        if (ReferenceEquals(AppDisplayName.ExternalNameResolver, (Func<string, string?>)ResolveExternalDisplayName))
            AppDisplayName.ExternalNameResolver = null;
    }
}
#endif
