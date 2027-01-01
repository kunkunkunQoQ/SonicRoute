namespace SonicRoute;

// An application can have several independent audio PIDs. Serialize the entire
// decision (including propagation), without holding a PID gate while waiting
// for another PID. Only active applications occupy this queue.
internal static class RouteCoordinator
{
    private static readonly Dictionary<string, Turn> Tails = new(StringComparer.OrdinalIgnoreCase);

    internal sealed class Turn(string key) : IDisposable
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completed => _done.Task;
        public void Dispose()
        {
            lock (Tails)
            {
                if (Tails.GetValueOrDefault(key) == this) Tails.Remove(key);
                _done.TrySetResult();
            }
        }
    }

    internal static async ValueTask<Turn> EnterAsync(string key)
    {
        var turn = new Turn(key);
        Turn? previous;
        lock (Tails)
        {
            previous = Tails.GetValueOrDefault(key);
            Tails[key] = turn;
        }
        if (previous != null) await previous.Completed.ConfigureAwait(false);
        return turn;
    }
}
