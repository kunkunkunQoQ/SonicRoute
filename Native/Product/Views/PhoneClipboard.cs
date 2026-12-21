#if SONICROUTE_PHONE
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

/// <summary>Opt-in Unicode text clipboard bridge with per-device persistence and anti-loop markers.</summary>
internal sealed partial class PhoneClipboard : IDisposable
{
    private const uint CfUnicodeText = 13;
    private static readonly uint RemoteFormat = RegisterClipboardFormatW("SonicRoute.RemoteClipboard.v1");
    private static readonly uint ExcludeFormat = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint IgnoreViewerFormat = RegisterClipboardFormatW("Clipboard Viewer Ignore");
    private static readonly uint CloudFormat = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    private static readonly uint HistoryFormat = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    private static readonly uint PasswordFormat = RegisterClipboardFormatW("application/x-kde-passwordManagerHint");
    private static readonly HashSet<string> PasswordManagers = new(StringComparer.OrdinalIgnoreCase)
    {
        "keepass", "keepassxc", "1password", "bitwarden", "enpass", "nordpass", "proton pass", "protonpass",
        "keeperpasswordmanager", "dashlane", "lastpass", "identities", "robotaskbaricon"
    };

    private readonly Func<AndroidDevice, IAndroidClipboardClient> _openClipboard;
    private readonly NativeApplicationWindow _window;
    private readonly IMainThread _owner;
    private readonly string? _settingsPath;
    private readonly Func<AndroidDevice, bool>? _isRemoved;
    private readonly Func<AndroidDevice, AndroidDevice?>? _resolveOnline;
    private readonly List<AndroidDevice> _enabledDevices = new();
    private readonly Func<AndroidDevice, AndroidDevice?>? _findSaved;
    private Dictionary<string, JsonElement>? _otherSettings;
    private bool _readFailed;
    private readonly object _saveGate = new();
    private Task _saveTask = Task.CompletedTask;
    private bool _saving;
    private Exception? _saveFailure;
    private ClipboardPreferences? _pendingSave;

    private CancellationTokenSource? _lifetime;
    private readonly record struct OutgoingText(string Text, long Revision);
    private Channel<OutgoingText>? _outgoing;
    private AndroidDevice? _device;
    private IAndroidClipboardClient? _client;
    private IDisposable? _retry;
    private string _status = "Off";
    private string? _lastText;
    private uint _lastWriteSequence;
    private int _enabled, _ownsClipboardInterest, _disposed, _readRetry;
    private bool _initialized, _saveError;

    internal event Action? Changed;

    internal PhoneClipboard(
        Func<AndroidDevice, IAndroidClipboardClient> openClipboard,
        NativeApplicationWindow window,
        IMainThread owner,
        string? settingsPath = null,
        Func<AndroidDevice, bool>? isRemoved = null,
        Func<AndroidDevice, AndroidDevice?>? resolveOnline = null,
        Func<AndroidDevice, AndroidDevice?>? findSaved = null)
    {
        _openClipboard = openClipboard;
        _window = window;
        _owner = owner;
        _settingsPath = settingsPath;
        _isRemoved = isRemoved;
        _resolveOnline = resolveOnline;
        _findSaved = findSaved;
    }

    internal bool Enabled => Volatile.Read(ref _enabled) != 0 || _enabledDevices.Count > 0;
    internal string Status => _saveError ? L10n.T("Phone.ClipboardSaveError") : Volatile.Read(ref _status);
    internal bool HasActiveWork => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _enabled) != 0;

    internal bool IsEnabled(AndroidDevice? device)
    {
        if (device is not { IsApp: false }) return false;
        EnsureLoaded();
        lock (_enabledDevices)
            return _enabledDevices.Any(d => AndroidDeviceIdentity.MatchesSavedDevice(d, device));
    }

    internal string StatusFor(AndroidDevice? device)
    {
        if (_saveError) return L10n.T("Phone.ClipboardSaveError");
        if (device == null || !IsEnabled(device)) return L10n.T("Phone.ClipboardDefaultHint");
        if (Volatile.Read(ref _enabled) != 0 && _device is { } active && AndroidDeviceIdentity.MatchesSavedDevice(active, device))
            return Volatile.Read(ref _status);
        return L10n.T("Phone.ClipboardWaitingPhone");
    }

    internal void Initialize(ClipboardPreferences saved)
    {
        if (_initialized || Volatile.Read(ref _disposed) != 0) return;
        ApplyPreferences(saved);
        Reconcile();
        NotifyChanged();
    }

    // Device management can open a previously idle phone store.
    private void EnsureLoaded()
    {
        if (!_initialized) ApplyPreferences(_settingsPath == null ? new() : ClipboardPreferences.TryLoad(_settingsPath));
    }

    private void ApplyPreferences(ClipboardPreferences? saved)
    {
        _initialized = true;
        if (saved == null) { _readFailed = _saveError = true; return; }
        _otherSettings = saved.Other;
        _enabledDevices.AddRange(saved.Enabled.Where(d => !d.IsApp));
        // Archives were created exclusively for removed phones. A new pairing needs fresh clipboard consent.
        if (saved.Archived.Length > 0) QueueSave();
    }

    internal void Reconcile()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        EnsureLoaded();
        bool changed = false;
        AndroidDevice? target = null;
        lock (_enabledDevices)
        {
            for (int i = _enabledDevices.Count - 1; i >= 0; i--)
            {
                var saved = _enabledDevices[i];
                if (_isRemoved?.Invoke(saved) == true)
                {
                    _enabledDevices.RemoveAt(i);
                    changed = true;
                }
                else if (_findSaved?.Invoke(saved) is { } current && !AndroidDeviceIdentity.SameTransport(saved, current))
                {
                    _enabledDevices[i] = current;
                    changed = true;
                }
            }
            foreach (var saved in _enabledDevices)
            {
                var online = _resolveOnline?.Invoke(saved);
                if (online is { IsApp: false } && string.Equals(online.State, "device", StringComparison.Ordinal))
                {
                    target ??= online;
                    if (AndroidDeviceIdentity.SameTransport(_device, online)) { target = online; break; }
                }
            }
        }
        if (changed) QueueSave();
        if (target != null)
            StartBridge(target);
        else if (Volatile.Read(ref _enabled) != 0)
            StopBridge(L10n.T("Phone.ClipboardWaitingPhone"));
    }

    // Called on the window owner. Also flush a removal already observed by Reconcile.
    internal async Task ForgetDevicesAsync(IReadOnlyList<AndroidDevice> aliases)
    {
        EnsureLoaded();
        if (_readFailed) throw new IOException(L10n.T("Phone.ClipboardSaveError"));
        bool Matches(AndroidDevice saved) => aliases.Any(alias => AndroidDeviceIdentity.MatchesSavedDevice(saved, alias));
        bool changed;
        lock (_enabledDevices) changed = _enabledDevices.RemoveAll(saved => Matches(saved)) > 0;
        if (_device is { } current && Matches(current)) StopBridge(L10n.T("Phone.ClipboardDefaultHint"));
        if (changed) QueueSave();
        Reconcile();
        await FlushAsync().ConfigureAwait(false);
        lock (_saveGate)
            if (_saveFailure != null) throw new IOException(L10n.T("Phone.ClipboardSaveError"), _saveFailure);
    }

    internal void Enable(AndroidDevice device) => SetEnabled(device, true);

    internal void SetEnabled(AndroidDevice device, bool enabled)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(device);
        if (device.IsApp) return;
        EnsureLoaded();
        if (_readFailed) { NotifyChanged(); return; }
        if (enabled && _isRemoved?.Invoke(device) == true) return;

        bool listChanged = false;
        lock (_enabledDevices)
        {
            if (enabled)
            {
                if (!IsEnabled(device))
                {
                    if (_enabledDevices.Count >= 32)
                        throw AndroidError.WithCode(new InvalidOperationException("最多同步32台手机。"), AndroidErrorCode.MaxClipboardPhones);
                    _enabledDevices.Add(device);
                    listChanged = true;
                }
            }
            else
            {
                int removed = _enabledDevices.RemoveAll(d => AndroidDeviceIdentity.MatchesSavedDevice(d, device));
                listChanged = removed > 0;
            }
        }
        if (listChanged) QueueSave();

        if (enabled)
        {
            var target = _resolveOnline != null ? _resolveOnline(device) : string.Equals(device.State, "device", StringComparison.Ordinal) ? device : null;
            if (target != null) StartBridge(target);
            else SetStatus(L10n.T("Phone.ClipboardWaitingPhone"));
        }
        else if (_device is { } current && AndroidDeviceIdentity.MatchesSavedDevice(current, device))
        {
            StopBridge(L10n.T("Phone.ClipboardDefaultHint"));
            Reconcile();
        }
        else
        {
            NotifyChanged();
        }
    }

    internal void Disable()
    {
        bool listChanged;
        lock (_enabledDevices)
        {
            listChanged = _enabledDevices.Count > 0;
            _enabledDevices.Clear();
        }
        if (listChanged) QueueSave();
        StopBridge(L10n.T("Phone.ClipboardDefaultHint"));
    }

    private bool IsCurrentAdb(AndroidDevice? device) => device is { IsApp: false } &&
        (_resolveOnline == null || _resolveOnline(device) is { IsApp: false } online && AndroidDeviceIdentity.SameTransport(device, online));

    private void StartBridge(AndroidDevice device)
    {
        if (!IsCurrentAdb(device)) return;
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Volatile.Read(ref _enabled) != 0 && _device is { } current && AndroidDeviceIdentity.SameTransport(current, device))
            return;
        StopBridge(null);
        IAndroidClipboardClient client;
        try { client = _openClipboard(device); }
        catch (Exception error) when (error is SrapException or OperationCanceledException)
        {
            SetStatus(L10n.T("Phone.ClipboardWaitingPhone"));
            return;
        }

        _window.SetInterest(_window.Interest | ShellInterest.Clipboard);
        if (!_window.Interest.HasFlag(ShellInterest.Clipboard))
        {
            SetStatus(L10n.T("Phone.ClipboardDesktopUnavailable"));
            return;
        }
        _ownsClipboardInterest = 1;
        var lifetime = new CancellationTokenSource();
        var outgoing = Channel.CreateBounded<OutgoingText>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _device = device;
        _client = client;
        _lifetime = lifetime;
        _outgoing = outgoing;
        _lastText = null;
        Volatile.Write(ref _enabled, 1);
        SetStatus(L10n.T("Phone.ClipboardConnecting"));
        _ = Task.Run(() => SendLoopAsync(client, outgoing.Reader, lifetime.Token));
        _ = Task.Run(() => WatchLoopAsync(device, client, outgoing.Writer, lifetime));
    }

    private void StopBridge(string? endStatus)
    {
        _lastText = null;
        _lastWriteSequence = 0;
        if (Interlocked.Exchange(ref _enabled, 0) == 0)
        {
            _retry?.Dispose(); _retry = null;
            if (endStatus != null) SetStatus(endStatus);
            return;
        }
        _retry?.Dispose(); _retry = null;
        _readRetry = 0;
        _outgoing?.Writer.TryComplete();
        try { _lifetime?.Cancel(); } catch (ObjectDisposedException) { }
        _lifetime = null;
        _outgoing = null;
        _client = null;
        _device = null;
        if (Interlocked.Exchange(ref _ownsClipboardInterest, 0) != 0)
            _window.SetInterest(_window.Interest & ~ShellInterest.Clipboard);
        if (endStatus != null) SetStatus(endStatus);
    }

    /// <summary>Called by the host after WM_CLIPBOARDUPDATE, on the host STA.</summary>
    internal void OnClipboardChanged()
    {
        if (Volatile.Read(ref _enabled) == 0 || !IsCurrentAdb(_device)) return;
        uint sequence = GetClipboardSequenceNumber();
        if (sequence != 0 && sequence == _lastWriteSequence) return;
        if (sequence == 0) return;
        string? text = ReadUnicodeText(sequence, true, out bool excluded);
        if (excluded) return;
        if (text == null)
        {
            if (IsClipboardFormatAvailable(CfUnicodeText) != 0 && _readRetry++ < 4)
                _retry = _owner.ScheduleOnce(TimeSpan.FromMilliseconds(60), OnClipboardChanged);
            return;
        }
        _readRetry = 0;
        if (GetClipboardSequenceNumber() != sequence || !AndroidClipboardClient.IsSupported(text) ||
            string.Equals(text, _lastText, StringComparison.Ordinal) || _client == null) return;
        _lastText = text;
        _outgoing?.Writer.TryWrite(new(text, _client.Revision));
    }

    private async Task WatchLoopAsync(AndroidDevice device, IAndroidClipboardClient client, ChannelWriter<OutgoingText> outgoing,
        CancellationTokenSource lifetime)
    {
        CancellationToken token = lifetime.Token;
        int attempt = 0;
        try
        {
            while (!token.IsCancellationRequested && IsCurrentAdb(device))
            {
                try
                {
                    SetStatusFromWorker(L10n.T("Phone.ClipboardConnecting"), client);
                    await client.WatchAsync(device,
                        () =>
                        {
                            attempt = 0;
                            SetStatusFromWorker(L10n.T("Phone.ClipboardConnected"), client);
                        },
                        text =>
                        {
                            if (!token.IsCancellationRequested)
                                _owner.TryPost(() => ApplyPhoneText(text, client));
                        }, token).ConfigureAwait(false);
                    throw new IOException("Phone clipboard stream ended.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    if (AndroidError.TryGetCode(error, out var code) && code == AndroidErrorCode.ClipboardPermissionError)
                    {
                        SetStatusFromWorker(L10n.T("Phone.Err.ClipboardPermissionError"), client);
                        break;
                    }
                    if (attempt >= 3 || (error is not IOException and not SocketException))
                    {
                        SetStatusFromWorker(L10n.T("Phone.ClipboardDisconnected"), client);
                        break;
                    }
                    int seconds = attempt switch { 0 => 1, 1 => 3, _ => 8 };
                    attempt++;
                    SetStatusFromWorker(L10n.T("Phone.ClipboardConnecting"), client);
                    await Task.Delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _lifetime, null, lifetime), lifetime))
            {
                _owner.TryPost(() =>
                {
                    if (ReferenceEquals(_client, client))
                    {
                        _client = null;
                        _device = null;
                        Volatile.Write(ref _enabled, 0);
                        if (Interlocked.Exchange(ref _ownsClipboardInterest, 0) != 0)
                            _window.SetInterest(_window.Interest & ~ShellInterest.Clipboard);
                        NotifyChanged();
                    }
                });
            }
            lifetime.Dispose();
        }
    }

    private async Task SendLoopAsync(IAndroidClipboardClient client, ChannelReader<OutgoingText> reader, CancellationToken token)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    if (!IsCurrentAdb(_device) || !ReferenceEquals(_client, client)) return;
                    await client.SendAsync(item.Text, item.Revision, token).ConfigureAwait(false);
                    _owner.TryPost(() =>
                    {
                        if (Volatile.Read(ref _enabled) != 0 && ReferenceEquals(_client, client))
                            SetStatus(L10n.T("Phone.ClipboardConnected"));
                    });
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    _owner.TryPost(() =>
                    {
                        if (Volatile.Read(ref _enabled) != 0 && ReferenceEquals(_client, client))
                            SetStatus(L10n.T("Phone.ClipboardDisconnected"));
                    });
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ApplyPhoneText(string text, IAndroidClipboardClient client)
    {
        if (Volatile.Read(ref _enabled) == 0 || !ReferenceEquals(_client, client) || !IsCurrentAdb(_device) || !AndroidClipboardClient.IsSupported(text)
            || string.Equals(text, _lastText, StringComparison.Ordinal)) return;
        uint sequence = GetClipboardSequenceNumber();
        string? current = ReadUnicodeText(sequence, true, out _);
        if (string.Equals(current, text, StringComparison.Ordinal)) { _lastText = text; return; }
        if (!WriteUnicodeText(text, sequence)) { SetStatus(L10n.T("Phone.ClipboardDesktopUnavailable")); return; }
        _lastText = text;
        SetStatus(L10n.T("Phone.ClipboardConnected"));
    }

    internal async Task<bool> ExchangeMirrorTextAsync(SrapSession session, uint stream, bool send, CancellationToken cancel)
    {
        uint sequence = GetClipboardSequenceNumber();
        bool Current() => !cancel.IsCancellationRequested && !session.Token.IsCancellationRequested &&
            Volatile.Read(ref _disposed) == 0 && GetClipboardSequenceNumber() == sequence;
        async Task<bool> OnUi(Func<bool> action)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_owner.TryPost(() =>
            {
                try { done.TrySetResult(Current() && action()); }
                catch (Exception error) { done.TrySetException(error); }
            })) return false;
            return await done.Task.WaitAsync(cancel).ConfigureAwait(false);
        }
        static bool Valid(string? text) => !string.IsNullOrEmpty(text) && AndroidClipboardClient.IsSupported(text)
            && !text.Contains('\0') && Encoding.UTF8.GetByteCount(text) <= 4096;
        var request = new System.Text.Json.Nodes.JsonObject { ["streamId"] = stream };
        if (send)
        {
            string? text = null;
            if (!await OnUi(() => Valid(text = ReadUnicodeText(sequence, true, out _))).ConfigureAwait(false)) return false;
            request["text"] = text;
        }
        if (!Current()) return false;
        var reply = await session.RequestAsync("display.clipboard", "display.mirror", request, cancel).ConfigureAwait(false);
        if (send) return reply.TryGetProperty("written", out var written) && written.ValueKind == JsonValueKind.True;
        string? result = SrapClient.Text(reply, "text");
        return Valid(result) && await OnUi(() => WriteUnicodeText(result!, sequence)).ConfigureAwait(false);
    }

    private string? ReadUnicodeText(uint sequence, bool sharedSource, out bool excluded)
    {
        excluded = false;
        if (OpenClipboard(_window.Handle) == 0) return null;
        try
        {
            if (GetClipboardSequenceNumber() != sequence) return null;
            if (sharedSource && (excluded = ExcludedWhileOpen())) return null;
            if (IsClipboardFormatAvailable(CfUnicodeText) == 0) return null;
            nint memory = GetClipboardData(CfUnicodeText);
            nuint bytes = memory == 0 ? 0 : GlobalSize(memory);
            if (bytes < 2 || (bytes & 1) != 0 || bytes > (nuint)(AndroidClipboardClient.MaxTextBytes * sizeof(char) + sizeof(char))) return null;
            nint pointer = GlobalLock(memory);
            if (pointer == 0) return null;
            try
            {
                int chars = (int)(bytes / 2);
                int length = 0;
                while (length < chars && Marshal.ReadInt16(pointer, length * 2) != 0) length++;
                if (length == chars) return null;
                string text = Marshal.PtrToStringUni(pointer, length) ?? "";
                return AndroidClipboardClient.IsSupported(text) ? text : null;
            }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    private bool WriteUnicodeText(string text, uint? expectedSequence = null)
    {
        if (!NativeTextClipboard.TryWrite(_window.Handle, text, expectedSequence, RemoteFormat, CloudFormat, out uint sequence)) return false;
        _lastWriteSequence = sequence;
        return GetClipboardSequenceNumber() == sequence && string.Equals(ReadUnicodeText(sequence, false, out _), text, StringComparison.Ordinal) &&
            GetClipboardSequenceNumber() == sequence;
    }

    private bool ExcludedWhileOpen()
    {
        bool excluded = _device?.IsApp == true && !ContainsOnlyPlainText() ||
            IsClipboardFormatAvailable(15) != 0 || IsClipboardFormatAvailable(RemoteFormat) != 0
            || IsClipboardFormatAvailable(ExcludeFormat) != 0 || IsClipboardFormatAvailable(IgnoreViewerFormat) != 0
            || IsClipboardFormatAvailable(PasswordFormat) != 0 || DeniesSharing(CloudFormat) || DeniesSharing(HistoryFormat);
        if (excluded) return true;
        nint clipboardOwner = GetClipboardOwner();
        if (clipboardOwner == 0 || GetWindowThreadProcessId(clipboardOwner, out uint pid) == 0 || pid == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return PasswordManagers.Contains(process.ProcessName);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return true; }
    }

    private static bool DeniesSharing(uint format)
    {
        if (format == 0 || IsClipboardFormatAvailable(format) == 0) return false;
        nint memory = GetClipboardData(format);
        if (memory == 0 || GlobalSize(memory) < 4) return true;
        nint pointer = GlobalLock(memory);
        if (pointer == 0) return true;
        try { return Marshal.ReadInt32(pointer) != 1; }
        finally { GlobalUnlock(memory); }
    }

    private static bool ContainsOnlyPlainText()
    {
        bool unicode = false;
        uint format = 0;
        while ((format = EnumClipboardFormats(format)) != 0)
        {
            if (format == CfUnicodeText) unicode = true;
            else if (format is not (1 or 7 or 16) && format != CloudFormat && format != HistoryFormat) return false;
        }
        return Marshal.GetLastPInvokeError() == 0 && unicode;
    }

    private void QueueSave()
    {
        if (_readFailed || string.IsNullOrEmpty(_settingsPath)) return;
        lock (_saveGate)
        {
            lock (_enabledDevices)
                _pendingSave = new(ClipboardPreferences.Snapshot(_enabledDevices), [], _otherSettings);
            if (_saving) return;
            _saving = true;
            _saveTask = Task.Run(SaveLoopAsync);
        }
    }

    private async Task SaveLoopAsync()
    {
        try
        {
            await Task.Delay(100).ConfigureAwait(false);
            while (true)
            {
                ClipboardPreferences snapshot;
                lock (_saveGate) snapshot = _pendingSave!;
                Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath!)!);
                AtomicFile.BackupBeforeWrite(_settingsPath!);
                AtomicFile.Write(_settingsPath!, snapshot.Write);
                lock (_saveGate)
                {
                    if (ReferenceEquals(snapshot, _pendingSave))
                    {
                        _saving = false;
                        _saveFailure = null;
                        _owner.TryPost(() =>
                        {
                            if (_saveError) { _saveError = false; NotifyChanged(); }
                        });
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_saveGate) { _saving = false; _saveFailure = ex; }
            _owner.TryPost(() => { _saveError = true; NotifyChanged(); });
        }
    }

    internal Task FlushAsync() { lock (_saveGate) return _saveTask; }

    private void SetStatusFromWorker(string status, IAndroidClipboardClient client) =>
        _owner.TryPost(() => { if (Volatile.Read(ref _enabled) != 0 && ReferenceEquals(_client, client)) SetStatus(status); });

    private void SetStatus(string status)
    {
        Volatile.Write(ref _status, status);
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (Volatile.Read(ref _disposed) == 0)
            Changed?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopBridge(null);
        try { FlushAsync().GetAwaiter().GetResult(); } catch { }
    }

    [LibraryImport("user32", EntryPoint = "OpenClipboard", SetLastError = true)] private static partial int OpenClipboard(nint owner);
    [LibraryImport("user32", SetLastError = true)] private static partial uint EnumClipboardFormats(uint format);
    [LibraryImport("user32", EntryPoint = "CloseClipboard")] private static partial int CloseClipboard();
    [LibraryImport("user32", EntryPoint = "GetClipboardData", SetLastError = true)] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32", EntryPoint = "IsClipboardFormatAvailable")] private static partial int IsClipboardFormatAvailable(uint format);
    [LibraryImport("user32", EntryPoint = "GetClipboardSequenceNumber")] private static partial uint GetClipboardSequenceNumber();
    [LibraryImport("user32", EntryPoint = "GetClipboardOwner")] private static partial nint GetClipboardOwner();
    [LibraryImport("user32", EntryPoint = "GetWindowThreadProcessId")] private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
    [LibraryImport("user32", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormatW(string format);
    [LibraryImport("kernel32", EntryPoint = "GlobalLock", SetLastError = true)] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32", EntryPoint = "GlobalUnlock", SetLastError = true)] private static partial int GlobalUnlock(nint memory);
    [LibraryImport("kernel32", EntryPoint = "GlobalSize", SetLastError = true)] private static partial nuint GlobalSize(nint memory);
}
#endif
