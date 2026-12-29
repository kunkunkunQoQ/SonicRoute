namespace SonicRoute.AndroidAudio;

internal sealed partial class SrapSession
{
    private readonly object screenLock = new();
    private SrapScreenViewer? screen;
    internal string? ScreenGrant => Capabilities.Entries.TryGetValue("display.mirror", out var cap) &&
        cap is { State: "available", Scope: "one_projection" } && cap.Limits?.GetValueOrDefault("codec") == "h264"
        ? cap.Limits.GetValueOrDefault("grant") : null;

    internal async Task ViewScreenAsync(string title, CancellationToken cancel, AndroidDevice? device = null,
        MirrorControlLabels? labels = null, AndroidStreamSettings? streaming = null)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            Token.ThrowIfCancellationRequested();
            SrapScreenViewer viewer;
            bool created, retiring;
            lock (screenLock)
            {
                var grant = ScreenGrant ?? throw new SrapException("permission_required");
                created = screen == null;
                if (created)
                {
                    string deviceKey = device == null ? "app:" + PeerFingerprint : AndroidDeviceIdentity.Key(device);
                    screen = new SrapScreenViewer(this, title, grant, deviceKey, labels ?? new MirrorControlLabels(), streaming);
                    screen.Start(finished => { lock (screenLock) { if (ReferenceEquals(screen, finished)) screen = null; } });
                }
                viewer = screen!;
                retiring = !created && !viewer.HasGrant(grant);
            }
            if (retiring)
            {
                viewer.Cancel();
                if (await viewer.Closed.WaitAsync(cancel).ConfigureAwait(false) is { } error) throw error;
                continue;
            }
            if (!created) await viewer.ActivateWhenReadyAsync(cancel).ConfigureAwait(false);
            else
                try { await viewer.Ready.WaitAsync(cancel).ConfigureAwait(false); }
                catch (OperationCanceledException) { viewer.Cancel(); throw; }
            return;
        }
    }

    internal (long Frames, int Width, int Height) ScreenPresentation
    {
        get { lock (screenLock) return screen?.HasGrant(ScreenGrant) == true ? screen.Presentation : default; }
    }
    private int checkingDisplay;
    internal async Task CheckDisplayAfterNetworkChangeAsync()
    {
        SrapScreenViewer? live;
        lock (screenLock) live = screen;
        if (live == null || !live.HasGrant(ScreenGrant) || !SupportsMirrorSync ||
            live.DisplayStreamId == 0 || Interlocked.Exchange(ref checkingDisplay, 1) != 0) return;
        long before = live.Presentation.Frames;
        try
        {
            await RequestDisplaySyncAsync(live.DisplayStreamId, Token).ConfigureAwait(false);
        }
        catch (SrapException ex) when (ex is { Code: "timeout", WireReason: "request_deadline" })
        {
            // A dead route can leave TCP half-open long after switching Wi-Fi.
            if (before > 0 && live.HasGrant(ScreenGrant) && live.Presentation.Frames == before && ReferenceEquals(live, screen))
                Dispose();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            if (!Token.IsCancellationRequested) SrapScreenViewer.DiagnosticSink?.Invoke("SrapScreen.NetworkChange", ex);
        }
        finally { Volatile.Write(ref checkingDisplay, 0); }
    }

    internal Task? ActivateOpenScreenAsync(CancellationToken cancel)
    {
        SrapScreenViewer? viewer;
        lock (screenLock) viewer = screen?.HasGrant(ScreenGrant) == true ? screen : null;
        return viewer?.ActivateWhenReadyAsync(cancel);
    }
    internal async Task CloseScreenAsync(CancellationToken cancel)
    {
        SrapScreenViewer? viewer;
        lock (screenLock) viewer = screen;
        if (viewer == null) return;
        viewer.Cancel();
        if (await viewer.Closed.WaitAsync(cancel).ConfigureAwait(false) is { } error) throw error;
    }
}
