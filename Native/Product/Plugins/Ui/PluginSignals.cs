using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    internal static void Changed(string topic, string change, string? target = null) =>
        Publish(topic, change, target, new(target, Change: change));

    internal static void Window(LayeredWindow window, bool visible)
    {
        if (!Active) return;
        string? topic = window switch { Views.MainWindowShell => "main", Views.QuickPanelWindow => "quickpanel", _ => null };
        if (topic != null) Changed(topic, visible ? "show" : "hide");
    }

    private static int _pendingSignals;
    private static int _reading;
    private static long _deviceCode;
#if SONICROUTE_PHONE
    private static HashSet<string>? _external;
#endif

    // Collapse bursts of endpoint and route notifications. No timer or polling.
    internal static void Snapshot(string topic, long code = 0)
    {
        if (_clients?.Any(c => c.Host != null && c._topics.Contains(topic)) != true) return;
        if (topic == "device") Interlocked.Exchange(ref _deviceCode, code);
        Interlocked.Or(ref _pendingSignals, topic == "device" ? 1 : topic == "route" ? 2 : 4);
        if (Interlocked.Exchange(ref _reading, 1) == 0) _ = Task.Run(Drain);
    }

    private static void Drain()
    {
        do
        {
            int flags = Interlocked.Exchange(ref _pendingSignals, 0);
            try
            {
                if (_clients is { Length: > 0 } clients)
                {
                    var host = clients[0].Host;
                    var audio = host.Audio;
                    if ((flags & 1) != 0)
                    {
                        long code = Interlocked.Read(ref _deviceCode);
                        var endpoints = new[] { Flow.Render, Flow.Capture }.SelectMany(f =>
                            ProductAudio.Devices(f).Select(d => new PluginEndpoint(d.Id, d.Name, f.ToString().ToLowerInvariant())));
                        Publish("device", code.ToString(), data: new(Code: code, Devices: endpoints.ToArray()));
                    }
                    if ((flags & 6) != 0)
                    {
                        var apps = audio.Apps(true);
                        if ((flags & 2) != 0)
                            Publish("route", data: new(Routes: apps.Select(a => new PluginRouteInfo(a.Identity,
                                [.. audio.GetSelectedOutputs(a)], audio.Groups.For(a)?.Id)).ToArray()));
#if SONICROUTE_PHONE
                        if ((flags & 4) != 0)
                        {
                            var current = apps.Where(a => a.IsExternal && !PluginHost.IsSource(a) && !a.IsExternalOffline)
                                .Select(a => a.Identity).ToHashSet();
                            foreach (var id in current.Except(_external ?? [])) Changed("external","connected",id);
                            foreach (var id in (_external ?? []).Except(current)) Changed("external","disconnected",id);
                            _external = current;
                        }
#endif
                    }
                }
            }
            catch (Exception ex) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Events", ex); }
            Volatile.Write(ref _reading, 0);
        } while (Volatile.Read(ref _pendingSignals) != 0 && Interlocked.Exchange(ref _reading, 1) == 0);
    }
}
