namespace SonicRoute.Native.Audio;

// Endpoint/process handoffs must release COM objects off the live capture thread. Keep one
// lazy, bounded sequential MTA worker per AllowEndpointMixedCapture run so rapid handoffs
// cannot leak teardown threads, idle routes create zero threads, and shutdown stays bounded.
internal sealed class CaptureDisposeQueue : IDisposable
{
    internal const int DefaultMaxQueued = 32;
    internal const int DefaultJoinTimeoutMs = 300;

    private readonly object _gate = new();
    private readonly Queue<IDisposable> _pending = new();
    private readonly int _maxQueued;
    private readonly int _joinTimeoutMs;
    private Thread? _worker;
    private bool _stopping;

    internal int WorkerThreadsCreated { get; private set; }
    internal int InlineOverflowDisposals { get; private set; }
    internal bool WorkerAlive
    {
        get { lock (_gate) return _worker?.IsAlive == true; }
    }

    internal CaptureDisposeQueue(int maxQueued = DefaultMaxQueued, int joinTimeoutMs = DefaultJoinTimeoutMs)
    {
        _maxQueued = Math.Max(1, maxQueued);
        _joinTimeoutMs = Math.Max(1, joinTimeoutMs);
    }

    internal void Enqueue(IDisposable value)
    {
        bool disposeInline = false;
        lock (_gate)
        {
            if (_stopping)
            {
                disposeInline = true;
            }
            else if (_pending.Count >= _maxQueued)
            {
                InlineOverflowDisposals++;
                disposeInline = true;
            }
            else
            {
                if (_worker == null)
                {
                    var worker = new Thread(Work)
                    {
                        IsBackground = true,
                        Name = "SonicRoute.CaptureDispose"
                    };
                    worker.SetApartmentState(ApartmentState.MTA);
                    _worker = worker;
                    WorkerThreadsCreated++;
                    worker.Start();
                }
                _pending.Enqueue(value);
                Monitor.Pulse(_gate);
            }
        }
        if (disposeInline) DisposeOne(value);
    }

    private void Work()
    {
        using var mta = new MtaScope();
        while (true)
        {
            IDisposable value;
            lock (_gate)
            {
                while (_pending.Count == 0)
                {
                    if (_stopping) return;
                    Monitor.Wait(_gate);
                }
                value = _pending.Dequeue();
            }
            DisposeOne(value);
        }
    }

    private static void DisposeOne(IDisposable value)
    {
        try { value.Dispose(); }
        catch (Exception ex) { AudioDiagnosticHook.Record("Audio.Capture.DeferDispose", ex); }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            worker = _worker;
            Monitor.PulseAll(_gate);
        }
        bool stopped = worker == null || Thread.CurrentThread == worker || worker.Join(_joinTimeoutMs);
        if (!stopped)
        {
            // Worker is blocked inside a slow COM Release; drain remaining unstarted items
            // on the caller thread so their resources are still released promptly.
            while (true)
            {
                IDisposable? leftover;
                lock (_gate)
                {
                    if (_pending.Count == 0) break;
                    leftover = _pending.Dequeue();
                }
                DisposeOne(leftover);
            }
        }
    }
}
