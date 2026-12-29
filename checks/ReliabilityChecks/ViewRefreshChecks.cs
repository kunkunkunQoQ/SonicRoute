using SonicRoute.Native.Product;
using SonicRoute.Native.Product.Views;

internal static partial class Program
{
    private sealed class RefreshDispatcher : IMainThread
    {
        internal bool Full, Closing;
        internal readonly Queue<Action> Queue = new();
        public bool TryPost(Action work) => !Full && PostContinuation(work);
        public bool PostContinuation(Action work)
        {
            if (Closing) return false;
            Queue.Enqueue(work);
            return true;
        }
        public IDisposable ScheduleOnce(TimeSpan delay, Action work) => throw new NotSupportedException();
    }

    private static void CheckViewRefresh()
    {
        var dispatcher = new RefreshDispatcher { Full = true };
        var refresh = new ViewRefreshGate();
        Check(refresh.TryBegin(), "initial refresh starts");
        int applied = 0;
        refresh.Complete(dispatcher, () => ++applied);
        Check(applied == 0 && dispatcher.Queue.Count == 1, "saturation defers completion to the owner");
        Check(!refresh.TryBegin(true, out _) && !refresh.TryBegin() && refresh.Pending,
            "refresh burst coalesces behind the outstanding read");
        dispatcher.Queue.Dequeue()();
        Check(applied == 1 && refresh.TryBegin(false, out bool force) && force && !refresh.Pending,
            "one follow-up retains the forced catalog read");
        dispatcher.Closing = true;
        refresh.Complete(dispatcher, () => ++applied);
        Check(applied == 1 && dispatcher.Queue.Count == 0 && refresh.TryBegin(),
            "rejection releases the slot without applying UI state on the worker");
        dispatcher.Closing = dispatcher.Full = false;
        refresh.TryBegin(true, out _);
        refresh.ClearPending();
        Check(!refresh.TryBegin(), "deactivation does not release an unfinished reader");
        refresh.Complete(dispatcher, () => { });
        dispatcher.Queue.Dequeue()();
        Check(refresh.TryBegin(false, out bool forcedAgain) && !forcedAgain,
            "reactivation does not inherit a canceled force request");
        refresh.Complete(dispatcher, () => throw new InvalidOperationException("synthetic apply failure"));
        try { dispatcher.Queue.Dequeue()(); }
        catch (InvalidOperationException ex) when (ex.Message == "synthetic apply failure") { }
        Check(refresh.TryBegin(), "an exception while applying a result cannot wedge the next refresh");
    }
}
