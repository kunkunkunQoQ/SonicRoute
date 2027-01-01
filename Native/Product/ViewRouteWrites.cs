using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

// Both windows submit on the host thread. Keep the two directions independent,
// but finish an older selection before applying the next from either surface.
internal sealed class ViewRouteWrites(ProductAudio audio)
{
    private readonly RouteWriteQueue _inputs = new(), _external = new();

    internal Task<ControlReply> External(AudioAppInfo app, string[] outputs, string? preferred = null, string? single = null) =>
        _external.Enqueue(() =>
        {
#if SONICROUTE_PHONE
            if (single != null && !PluginHost.IsSource(app) && audio.ExternalAudio is { } bridge)
                return bridge.SetExternalOutputAsync(app, single);
#endif
            return audio.SetExternalOutputsAsync(app, outputs, preferred);
        });

    internal Task<ControlReply> Input(int pid, string? deviceId) =>
        _inputs.Enqueue(() => Task.FromResult(new ControlReply(
            audio.SetRoute(pid, Flow.Capture, deviceId) ? "ok" : "error: route")));

    internal void Drain() => Task.WhenAll(_inputs.Close(), _external.Close()).GetAwaiter().GetResult();
}

internal sealed class RouteWriteQueue
{
    private Task _tail = Task.CompletedTask;
    private bool _closed;

    internal Task<ControlReply> Enqueue(Func<Task<ControlReply>> apply)
    {
        if (_closed) return Task.FromResult(new ControlReply("error: closing"));
        var previous = _tail;
        var write = Task.Run(async () =>
        {
            try { await previous.ConfigureAwait(false); }
            catch { /* The original caller observes the failure. */ }
            return await apply().ConfigureAwait(false);
        });
        _tail = write;
        return write;
    }

    internal Task Close()
    {
        _closed = true;
        return _tail;
    }
}
