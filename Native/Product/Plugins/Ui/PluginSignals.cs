using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private static nint _fgPending;
    private static int _fgDirty, _fgReading;

    internal static void PublishForeground(nint hwnd)
    {
        if (_clients?.Any(c => c._topics.Contains("foreground")) != true) return;
        Volatile.Write(ref _fgPending, hwnd);
        Volatile.Write(ref _fgDirty, 1);
        if (Interlocked.Exchange(ref _fgReading, 1) == 0) _ = Task.Run(DrainForeground);
    }

    private static unsafe void DrainForeground()
    {
        char* buf = stackalloc char[256];
        do
        {
            Volatile.Write(ref _fgDirty, 0);
            nint hwnd = Volatile.Read(ref _fgPending);
            try
            {
                uint pid = 0;
                if (hwnd != 0) _ = ShellNative.GetWindowThreadProcessId(hwnd, out pid);
                string? process = pid > 0 ? ForegroundAppService.GetProcessNameSafe((int)pid) : null;
                string? title = null;
                if (hwnd != 0)
                {
                    int len = InternalGetWindowText(hwnd, buf, 256);
                    if (len > 0) title = new string(buf, 0, Math.Min(len, 255));
                }
                Publish("foreground", hwnd.ToString(), data: new(Pid: pid > 0 ? pid : null, Hwnd: hwnd, Process: process, WindowTitle: title));
            }
            catch (Exception ex) { ExceptionDiagnostics.RecordRateLimited("Plugins.Foreground", ex); }
            Interlocked.Exchange(ref _fgReading, 0);
        } while (Volatile.Read(ref _fgDirty) != 0 && Interlocked.Exchange(ref _fgReading, 1) == 0);
    }

    [LibraryImport("user32.dll")]
    private static unsafe partial int InternalGetWindowText(nint hWnd, char* lpString, int nMaxCount);

    internal static void Changed(string topic, string change, string? target = null) =>
        Publish(topic, change, target, new(target, Change: change));

    internal static void ThemeChanged(string change, string? accent = null, string? target = null) =>
        Publish("theme", change, target, new(target, Change: change, Accent: accent));

    internal static void Window(LayeredWindow window, bool visible)
    {
        if (!Active) return;
        string? topic = window switch { Views.MainWindowShell => "main", Views.QuickPanelWindow => "quickpanel", _ => null };
        if (topic != null) Changed(topic, visible ? "show" : "hide");
    }

    private static int _pendingSignals;
    private static int _reading;
    private static long _deviceCode;
    private static string? _deviceChange;
#if SONICROUTE_PHONE
    private static readonly object ExternalGate = new();
    private static HashSet<string>? _external;
#endif

    private static void ResetExternalIfUnused()
    {
#if SONICROUTE_PHONE
        if (_clients?.Any(c => c._sub.Topics.Contains("external")) != true)
            lock (ExternalGate) _external = null;
#endif
    }

    private static void SnapshotExternalFor(PluginUi client)
    {
#if SONICROUTE_PHONE
        if (client.Host is not { } host) return;
        _ = Task.Run(() =>
        {
            try
            {
                var current = host.Audio.ExternalEventApps()
                    .Where(a => a.IsExternal && !PluginHost.IsSource(a) && !a.IsExternalOffline)
                    .Select(a => a.Identity).ToHashSet();
                lock (ExternalGate) _external ??= new(current);
                var sub = client._sub;
                if (!client.Online || !sub.Topics.Contains("external")) return;
                foreach (var id in current)
                {
                    var data = new PluginEvent(id, Change: "connected");
                    if (client.Slot.Manifest.Ui?.Events is { } bindings && bindings.TryGetValue("external", out var actionKey))
                        client.Host?.PostContinuation(() => client.Invoke(actionKey, value: "connected", context: id));
                    else
                        client.Send(sub.JsonEvents ? data.Frame("external") : new("event", Node: "external", Value: "connected", Text: id));
                }
            }
            catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Events", ex); }
        });
#endif
    }

    private static PluginDisplay.Devices SnapshotDevicesForBackground(ApplicationHost host)
    {
        var tcs = new TaskCompletionSource<PluginDisplay.Devices>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (host.TryPost(() =>
        {
            try { tcs.TrySetResult(new PluginDisplay.Devices(host.Config).Snapshot()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }) && tcs.Task.Wait(500))
            return tcs.Task.GetAwaiter().GetResult();
        return new PluginDisplay.Devices(host.Config);
    }

    // Collapse bursts of endpoint and route notifications. No timer or polling.
    internal static void Snapshot(string topic, long code = 0, string? change = null)
    {
        if (_clients?.Any(c => c.Host != null && c._topics.Contains(topic)) != true) return;
        if (topic == "device")
        {
            Interlocked.Exchange(ref _deviceCode, code);
            Volatile.Write(ref _deviceChange, change);
        }
        Interlocked.Or(ref _pendingSignals, topic == "device" ? 1 : topic == "route" ? 2 : 4);
        if (Interlocked.Exchange(ref _reading, 1) == 0) _ = Task.Run(Drain);
    }

    private static void Drain()
    {
        do
        {
            int flags = Interlocked.Exchange(ref _pendingSignals, 0);
            if (_clients is { Length: > 0 } clients && clients.FirstOrDefault(c => c.Host != null)?.Host is { } host)
            {
                if ((flags & 1) != 0)
                {
                    try
                    {
                        long code = Interlocked.Read(ref _deviceCode);
                        string? change = Interlocked.Exchange(ref _deviceChange, null);
                        int devGen = PluginDisplay.DeviceGeneration;
                        var config = SnapshotDevicesForBackground(host);
                        var render = ProductAudio.Devices(Flow.Render);
                        var capture = ProductAudio.Devices(Flow.Capture);
                        PluginDisplay.RememberDevices(render, capture, devGen);
                        PluginEndpoint Describe(Flow f, Endpoint d) => new(
                            d.Id, ProductAudio.DeviceName(config.Names, d.Id, d.Name), f.ToString().ToLowerInvariant(),
                            d.Name, !config.IsDeviceShown((EDataFlow)f, d.PreferenceId),
                            d.SampleRate, d.Channels, d.BitsPerSample);
                        var endpoints = render.Select(d => Describe(Flow.Render, d))
                            .Concat(capture.Select(d => Describe(Flow.Capture, d))).ToArray();
                        Publish("device", code.ToString(), change, new(Code: code, Change: change, Devices: endpoints));
                    }
                    catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Events", ex); }
                }
                if ((flags & 6) != 0)
                {
                    try
                    {
                        var audio = host.Audio;
                        var apps = (flags & 2) != 0 ? audio.Apps(true) : null;
                        if (apps != null)
                            Publish("route", data: new(Routes: apps.Select(a => new PluginRouteInfo(a.Identity,
                                [.. audio.GetSelectedOutputs(a)], audio.Groups.For(a)?.Id)).ToArray()));
#if SONICROUTE_PHONE
                        if ((flags & 4) != 0)
                        {
                            var current = (apps ?? audio.ExternalEventApps()).Where(a => a.IsExternal && !PluginHost.IsSource(a) && !a.IsExternalOffline)
                                .Select(a => a.Identity).ToHashSet();
                            string[] added, removed;
                            lock (ExternalGate)
                            {
                                added = current.Except(_external ?? []).ToArray();
                                removed = (_external ?? []).Except(current).ToArray();
                                _external = current;
                            }
                            foreach (var id in added) Changed("external", "connected", id);
                            foreach (var id in removed) Changed("external", "disconnected", id);
                        }
#endif
                    }
                    catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Events", ex); }
                }
            }
            Interlocked.Exchange(ref _reading, 0);
        } while (Volatile.Read(ref _pendingSignals) != 0 && Interlocked.Exchange(ref _reading, 1) == 0);
    }
}
