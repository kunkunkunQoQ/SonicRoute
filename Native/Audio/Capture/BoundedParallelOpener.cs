namespace SonicRoute.Native.Audio;

// Single-concurrency MTA ThreadPool activator for parallel handoff stream opening.
// Avoids allocating a fresh OS thread per switch and prevents piling up blocked COM
// activations if a slow audio driver times out during a prior handoff attempt.
internal sealed class BoundedParallelOpener
{
    private int _inFlight;
    private int _rejectedOverlaps;

    internal bool IsBusy => Volatile.Read(ref _inFlight) != 0;
    internal int RejectedOverlaps => Volatile.Read(ref _rejectedOverlaps);

    internal bool TryStart(Action work)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
        {
            Interlocked.Increment(ref _rejectedOverlaps);
            return false;
        }
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                try
                {
                    using var mta = new MtaScope();
                    state.Work();
                }
                finally
                {
                    Volatile.Write(ref state.Owner._inFlight, 0);
                }
            }, (Owner: this, Work: work), preferLocal: false);
            return true;
        }
        catch
        {
            Volatile.Write(ref _inFlight, 0);
            throw;
        }
    }
}
