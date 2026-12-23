namespace SonicRoute.AndroidAudio;

internal sealed partial class SrapSession
{
    private readonly object incomingLock = new();
    private readonly Dictionary<uint, DataLease> incomingData = [];
    private readonly Queue<uint> retiredOrder = new();
    private readonly Dictionary<uint, int> retiredDrainBudget = [];

    internal IDisposable ExpectData(uint id, Action<ReadOnlyMemory<byte>> onData)
    {
        lock (incomingLock)
        {
            token.ThrowIfCancellationRequested();
            var lease = new DataLease(this, id, onData);
            if (id == 0 || incomingData.Count >= 16 || !incomingData.TryAdd(id, lease))
                throw new SrapException("busy");
            retiredDrainBudget.Remove(id);
            return lease;
        }
    }

    internal void RetireData(uint id, int maxTrailingChunks = 160)
    {
        if (id == 0 || maxTrailingChunks <= 0) return;
        lock (incomingLock)
        {
            while (retiredDrainBudget.Count >= 8 && retiredOrder.Count > 0)
            {
                retiredDrainBudget.Remove(retiredOrder.Dequeue());
            }
            if (!retiredDrainBudget.ContainsKey(id)) retiredOrder.Enqueue(id);
            retiredDrainBudget[id] = maxTrailingChunks;
        }
    }

    private void DeliverData(SrapFrame frame)
    {
        DataLease lease;
        lock (incomingLock)
        {
            if (!incomingData.TryGetValue(frame.StreamId, out var target))
            {
                if (retiredDrainBudget.TryGetValue(frame.StreamId, out int remaining) && remaining > 0)
                {
                    if (remaining == 1) retiredDrainBudget.Remove(frame.StreamId);
                    else retiredDrainBudget[frame.StreamId] = remaining - 1;
                    return;
                }
                throw new SrapException("invalid_argument");
            }
            lease = target;
        }
        lease.Receive(frame.Payload);
    }

    private sealed class DataLease(SrapSession session, uint id, Action<ReadOnlyMemory<byte>> callback) : IDisposable
    {
        private Action<ReadOnlyMemory<byte>>? receiver = callback;
        internal void Receive(ReadOnlyMemory<byte> payload) => Volatile.Read(ref receiver)?.Invoke(payload);
        public void Dispose()
        {
            lock (session.incomingLock)
            {
                if (Interlocked.Exchange(ref receiver, null) != null) session.incomingData.Remove(id);
            }
        }
    }
}
