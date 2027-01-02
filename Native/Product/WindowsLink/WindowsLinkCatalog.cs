using System.Security.Cryptography;
using System.Text;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class WindowsLinkCatalog(ProductAudio audio, AppConfig config) : IAsyncDisposable
{
    internal sealed record Entry(int Pid, PlaybackAppIdentity? Identity, AudioAppInfo App, WindowsLinkApp Wire, string IconKey);
    internal static bool CanAttemptCapture => ProcessLoopbackSupport.CanAttempt();
    internal static bool CanAttemptSystemCapture => ProcessLoopbackSupport.CanAttempt(excludeProcessTree: true);
    internal static readonly Guid SystemAudioId = new("2f617c0a-d4a9-4b21-9708-80a0b350683c");
    private static readonly string SystemAudioKey = Convert.ToHexString(SHA256.HashData("SonicRoute Windows device audio"u8));

    private readonly object _gate = new();
    private readonly HashSet<Action<WindowsLinkApp[]>> _subscribers = [];
    private readonly Dictionary<Guid, byte[]> _icons = [];
    private PanelPeakMeter? _watch;
    private Entry[] _entries = [];
    private Task _refresh = Task.CompletedTask;
    private bool _queued, _dirty, _closed;
    private (string[] Hidden, KeyValuePair<string, string>[] Names, KeyValuePair<string, string>[] Icons)? _metadata;

    internal IDisposable Subscribe(Action<WindowsLinkApp[]> update)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_subscribers.Add(update) && _subscribers.Count == 1)
            {
                _watch = new PanelPeakMeter((_, _) => Queue(), catalogOnly: true);
                _watch.SetTargets([]);
                ConfigService.SaveCompleted += ConfigSaved;
            }
            Queue();
        }
        return new Registration(this, update);
    }

    private sealed class Registration(WindowsLinkCatalog owner, Action<WindowsLinkApp[]> callback) : IDisposable
    {
        public void Dispose() => owner.Unsubscribe(callback);
    }

    private void Unsubscribe(Action<WindowsLinkApp[]> update)
    {
        lock (_gate)
            if (_subscribers.Remove(update) && _subscribers.Count == 0) StopWatching();
    }

    private void StopWatching()
    {
        ConfigService.SaveCompleted -= ConfigSaved;
        _watch?.Dispose();
        _watch = null;
        _metadata = null;
    }

    private (string[], KeyValuePair<string, string>[], KeyValuePair<string, string>[]) Metadata() =>
        (config.HiddenPanelApps.ToArray(), config.AppNames.ToArray(), config.AppIcons.ToArray());

    private void ConfigSaved(bool saved)
    {
        if (saved) SettingsChanged();
    }

    internal void SettingsChanged()
    {
        lock (_gate)
        {
            if (_subscribers.Count == 0) return;
            var next = Metadata();
            if (_metadata is { } previous && next.Item1.SequenceEqual(previous.Hidden) &&
                next.Item2.SequenceEqual(previous.Names) && next.Item3.SequenceEqual(previous.Icons)) return;
            _metadata = next;
            Queue();
        }
    }

    internal void CaptureAvailabilityChanged() => Queue();

    private void Queue()
    {
        lock (_gate)
        {
            if (_closed || _subscribers.Count == 0) return;
            _dirty = true;
            if (_queued) return;
            _queued = true;
            _refresh = Task.Run(Refresh);
        }
    }

    private void Refresh()
    {
        while (true)
        {
            Entry[] previous;
            lock (_gate)
            {
                if (_closed || !_dirty || _subscribers.Count == 0)
                {
                    _dirty = _queued = false;
                    return;
                }
                _dirty = false;
                previous = _entries;
            }

            try
            {
                using var mta = new MtaScope();
                var render = new HashSet<int>();
                HashSet<int>? ancestors = null;
                var next = audio.Apps(refresh: true, includeExternal: false, read: new ProductAudio.AppRead(render))
                    .Where(app => ProductAudio.IsLocalQuickPanelApp(app, config)).Take(WindowsLinkProtocol.MaxApps - 1)
                    .Select(app => Describe(app, render, previous, ref ancestors)).ToArray();
                WindowsLinkApp[] snapshot = [new(SystemAudioId, SystemAudioKey, L10n.T("WindowsLink.DeviceAudio"),
                    CanAttemptSystemCapture, SystemAudioId, DeviceAudio: true), .. next.Select(entry => entry.Wire)];
                Action<WindowsLinkApp[]>[] subscribers;
                lock (_gate)
                {
                    if (_closed || _subscribers.Count == 0) continue;
                    _entries = next;
                    var currentIcons = next.Select(entry => entry.Wire.Icon).ToHashSet();
                    foreach (Guid expired in _icons.Keys.Where(id => !currentIcons.Contains(id)).ToArray()) _icons.Remove(expired);
                    subscribers = _subscribers.ToArray();
                }
                foreach (var update in subscribers) update(snapshot);
            }
            catch (Exception error) { ExceptionDiagnostics.Record("WindowsLink.Catalog", error); }
        }
    }

    private Entry Describe(AudioAppInfo app, HashSet<int> render, Entry[] previous, ref HashSet<int>? ancestors)
    {
        int pid = checked((int)app.ProcessId);
        var identity = PlaybackAppIdentity.Read(pid);
        var old = previous.FirstOrDefault(item => item.Pid == pid && item.Identity == identity);
        string key = identity is { } process ? process.Key.ToUpperInvariant() : app.ProcessName?.ToUpperInvariant() ?? "unknown";
        string label = WindowsLinkProtocol.Label(ProductAudio.QuickPanelLabel(app, config));
        string iconKey = (app.ProcessName == null ? null : AppIconFiles.GetFileName(config, app.ProcessName)) + "\0" + app.IconPath;
        var wire = new WindowsLinkApp(old?.Wire.Instance ?? Guid.NewGuid(),
            old?.Wire.Application ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))),
            label.Length > 0 ? label : "Windows",
            CanAttemptCapture && identity != null && render.Contains(pid) &&
                !(ancestors ??= AudioProcessTree.AncestorsAndSelf(Environment.ProcessId)).Contains(pid),
            old?.IconKey == iconKey ? old.Wire.Icon : Guid.NewGuid());
        return new(pid, identity, app, wire, iconKey);
    }

    private static HashSet<int> RenderProcesses()
    {
        using var endpoints = new Endpoints();
        var result = new HashSet<int>();
        ProductAudio.VisitAll(endpoints, Flow.Render, (pid, state, _) =>
        {
            if (pid is > 0 and <= int.MaxValue && state != 2) result.Add((int)pid);
        });
        return result;
    }

    internal Entry? CaptureTarget(Guid id)
    {
        Entry? entry;
        lock (_gate) entry = _entries.FirstOrDefault(item => item.Wire.Instance == id);
        if (!CanAttemptCapture || entry is not { Wire.CanCapture: true, Identity: { } identity } ||
            !ProductAudio.IsLocalQuickPanelApp(entry.App, config) || identity != PlaybackAppIdentity.Read(entry.Pid))
            return null;
        using var mta = new MtaScope();
        return RenderProcesses().Contains(entry.Pid) ? entry : null;
    }

    internal async Task<byte[]> IconAsync(Guid id, CancellationToken token)
    {
        Entry? entry;
        lock (_gate)
        {
            if (_icons.TryGetValue(id, out var saved)) return saved;
            entry = _entries.FirstOrDefault(item => item.Wire.Icon == id);
        }
        if (entry == null || !ProductAudio.IsLocalQuickPanelApp(entry.App, config) ||
            entry.Identity != PlaybackAppIdentity.Read(entry.Pid)) return [];

        var app = entry.App;
        var available = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bitmap = NativeAppIconService.GetAppIcon(config, entry.Pid, app.IconPath, app.ProcessName, () => available.TrySetResult());
        if (bitmap == null)
        {
            try { await available.Task.WaitAsync(TimeSpan.FromMilliseconds(700), token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            bitmap = NativeAppIconService.GetAppIcon(config, entry.Pid, app.IconPath, app.ProcessName);
        }
        if (bitmap is not { Width: > 0 and <= 64, Height: > 0 and <= 64 } image ||
            image.BgraPixels.Length != image.Width * image.Height * 4) return [];
        byte[] payload = new byte[image.BgraPixels.Length + 2];
        payload[0] = (byte)image.Width;
        payload[1] = (byte)image.Height;
        image.BgraPixels.CopyTo(payload, 2);
        lock (_gate)
            if (!_closed && _entries.Any(item => item.Wire.Icon == id)) _icons[id] = payload;
        return payload;
    }

    public async ValueTask DisposeAsync()
    {
        Task refresh;
        lock (_gate)
        {
            _closed = true;
            _subscribers.Clear();
            StopWatching();
            _entries = [];
            _icons.Clear();
            refresh = _refresh;
        }
        await refresh.ConfigureAwait(false);
    }
}
