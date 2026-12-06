using SonicRoute.AndroidAudio;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

namespace SonicRoute;

internal static partial class LocalAppOutputMirrors
{
    internal static async Task AttachWindowsAsync(WindowsLinkCatalog.Entry entry, WindowsLinkSend sink, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, Shutdown.Token);
        await Changes.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try
        {
            int pid = entry.Pid;
            using var reservation = Reserve(pid);
            Routes.TryGetValue(pid, out var route);
            if (route != null && route.HasExited)
            {
                await RemoveAsync(route).ConfigureAwait(false);
                route = null;
            }
            if (entry.Identity == null || entry.Identity != PlaybackAppIdentity.Read(pid) ||
                AudioProcessTree.ContainsProcess(pid, Environment.ProcessId))
                throw new IOException("The Windows audio process changed.");
            bool starting = route == null;
            route ??= new Route(pid);
            try
            {
                if (starting) await route.StartAsync(lifetime.Token).ConfigureAwait(false);
                lifetime.Token.ThrowIfCancellationRequested();
                if (route.HasExited || route.Capture.IsCompleted || entry.Identity != PlaybackAppIdentity.Read(pid))
                    throw new IOException("The Windows audio process ended.");
                route.AttachWindows(sink);
                if (starting)
                {
                    Routes[pid] = route;
                    _ = RetireAfterCaptureAsync(route);
                }
            }
            catch
            {
                if (starting) await route.StopAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { ReleaseChanges(); }
    }

    internal static async Task DetachWindowsAsync(int pid, WindowsLinkSend sink)
    {
        await Changes.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Routes.TryGetValue(pid, out var route)) return;
            route.DetachWindows(sink);
            if (!route.HasWindowsSinks && route.Sinks.Length == 0) await RemoveAsync(route).ConfigureAwait(false);
        }
        finally { ReleaseChanges(); }
    }

    private sealed partial class Route
    {
        private WindowsLinkSend[] _windows = [];
        internal bool HasWindowsSinks => Volatile.Read(ref _windows).Length != 0;
        internal void AttachWindows(WindowsLinkSend sink) => Volatile.Write(ref _windows, [.. _windows, sink]);
        internal void DetachWindows(WindowsLinkSend sink) => Volatile.Write(ref _windows, _windows.Where(output => output != sink).ToArray());
        internal void PushWindows(CapturedPcm pcm)
        {
            foreach (var output in Volatile.Read(ref _windows)) output.Write(pcm);
        }

        internal void StopWindows()
        {
            foreach (var output in Interlocked.Exchange(ref _windows, [])) output.Cancel();
        }
    }
}
