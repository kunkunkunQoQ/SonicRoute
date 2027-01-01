#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product.Views;

// Each pane owns one slot. A replaced request can finish, but cannot clear
// the next request's loading state or publish results for the previous device.
internal sealed class PhonePageRequest
{
    private CancellationTokenSource? _pending;

    internal void Cancel()
    {
        var old = Interlocked.Exchange(ref _pending, null);
        try { old?.Cancel(); }
        catch (ObjectDisposedException) { /* The owner stopped accepting callbacks. */ }
        catch (Exception ex) { ExceptionDiagnostics.Record("Phone.CancelPageRequest", ex); }
    }

    internal Task Run<T>(IMainThread owner, CancellationToken lifetime, CancellationToken device,
        int timeoutSeconds, Func<CancellationToken, Task<T>> read, Action<T, Exception?> complete)
    {
        Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime, device);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        _pending = cts;
        var token = cts.Token;
        return Task.Run(async () =>
        {
            T value = default!;
            Exception? failure = null;
            try
            {
                token.ThrowIfCancellationRequested();
                value = await read(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            catch (Exception error) { failure = error; }

            if (owner.PostContinuation(() =>
            {
                cts.Dispose();
                if (Interlocked.CompareExchange(ref _pending, null, cts) == cts) complete(value, failure);
            })) return;

            Interlocked.CompareExchange(ref _pending, null, cts);
            cts.Dispose();
        });
    }

    internal static async Task<IReadOnlyList<AndroidApp>> ReadCatalog(PhonePreview phone, AndroidDevice device,
        AndroidAppCatalogCache cache, bool refresh, CancellationToken token)
    {
        var apps = device.IsApp ? await phone.Operations.AppsAsync(device, token).ConfigureAwait(false)
            : await cache.GetAsync(device, refresh, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (phone.IsSelectedAdbAttachment(device)) phone.Store.UpdateMetadata(device, apps);
        return apps;
    }
}
#endif
