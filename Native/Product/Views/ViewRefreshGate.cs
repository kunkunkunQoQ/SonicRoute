namespace SonicRoute.Native.Product.Views;

// Requests and pending flags belong to the window thread. Only a rejected
// completion may release the running slot from the background reader.
internal sealed class ViewRefreshGate
{
    private int _running;
    private bool _force;
    internal bool Pending { get; private set; }

    internal bool TryBegin() => TryBegin(false, out _);

    internal bool TryBegin(bool force, out bool forceRead)
    {
        _force |= force;
        forceRead = _force;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            Pending = true;
            return false;
        }
        ClearPending();
        return true;
    }

    internal void ClearPending() => Pending = _force = false;

    // Called by the worker after releasing any audio locks. A full queue
    // can delay an accepted read, but must not strand the view as busy.
    internal void Complete(IMainThread owner, Action apply)
    {
        void Deliver()
        {
            Volatile.Write(ref _running, 0);
            apply();
        }

        if (!owner.TryPost(Deliver) && !owner.PostContinuation(Deliver))
            Volatile.Write(ref _running, 0);
    }
}
