namespace SonicRoute.AndroidAudio;

internal enum AndroidFilePhase { Running, Saved, Cancelled, InvalidFile, Failed, Waiting }
internal sealed record AndroidFileProgress(AndroidFilePhase Phase, int Index, int Count, string Text,
    long Bytes = 0, long TotalBytes = 0, int Completed = 0, bool? Receiving = null);

// Holds confirmed work independently of its views. Active records are per persistent
// device; only the latest completed result is retained for a newly opened view.
internal sealed class AndroidFileTransfers
{
    private sealed class Job(CancellationTokenSource stop, AndroidFileProgress progress)
    {
        internal readonly CancellationTokenSource Stop = stop;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal AndroidFileProgress Progress = progress;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Job>> _active = new(StringComparer.Ordinal);
    private (string Id, AndroidFileProgress State)? _recent;
    private bool _closed;
    internal event Action<string>? Changed;

    internal AndroidFileProgress? Get(string id)
    {
        lock (_gate) return _active.TryGetValue(id, out var jobs) ? jobs[^1].Progress
            : _recent is { } previous && previous.Id == id ? previous.State : null;
    }

    internal bool TryStart(string id, IPhoneFileOperations transfer, IReadOnlyList<string> paths, string destination,
        string? pullFrom, Func<bool> currentTransport, CancellationToken device, out Task completion)
    {
        completion = Task.CompletedTask;
        if (paths.Count == 0 || device.IsCancellationRequested) return false;
        string[] batch = paths.ToArray();
        var initial = new AndroidFileProgress(AndroidFilePhase.Running, 1, batch.Length, Path.GetFileName(batch[0]));
        return TryStart(id, initial, async (report, token) =>
        {
            if (pullFrom == null && batch.Any(p => !Path.IsPathFullyQualified(p) || !File.Exists(p)))
                return initial with { Phase = AndroidFilePhase.InvalidFile };
            string saved = destination;
            var state = initial;
            for (int i = 0; i < batch.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!currentTransport()) throw new OperationCanceledException("Device transport changed");
                state = new(AndroidFilePhase.Running, i + 1, batch.Length, Path.GetFileName(batch[i]));
                report(state);
                saved = pullFrom == null
                    ? await transfer.SendAsync(batch[i], destination, token).ConfigureAwait(false)
                    : await transfer.ReceiveAsync(pullFrom, batch[i], destination, token).ConfigureAwait(false);
            }
            return state with { Phase = AndroidFilePhase.Saved, Text = batch.Length == 1 ? saved : destination };
        }, device, out completion);
    }

    internal bool TryStart(string id, AndroidFileProgress initial,
        Func<Action<AndroidFileProgress>, CancellationToken, Task<AndroidFileProgress>> transfer,
        CancellationToken device, out Task completion, bool allowConcurrent = false)
    {
        completion = Task.CompletedTask;
        Job job;
        lock (_gate)
        {
            if (_closed || device.IsCancellationRequested) return false;
            if (!_active.TryGetValue(id, out var jobs)) _active.Add(id, jobs = []);
            else if (!allowConcurrent) return false;
            job = new(CancellationTokenSource.CreateLinkedTokenSource(device), initial);
            jobs.Add(job);
            completion = job.Done.Task;
        }
        Notify(id);
        _ = Task.Run(() => TransferAsync(job, id, transfer));
        return true;
    }

    private async Task TransferAsync(Job job, string id,
        Func<Action<AndroidFileProgress>, CancellationToken, Task<AndroidFileProgress>> transfer)
    {
        AndroidFileProgress state = job.Progress;
        try
        {
            CancellationToken token = job.Stop.Token;
            token.ThrowIfCancellationRequested();
            state = await transfer(progress =>
            {
                state = progress;
                lock (_gate) job.Progress = progress;
                Notify(id);
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { state = state with { Phase = AndroidFilePhase.Cancelled }; }
        catch (Exception ex) { state = state with { Phase = AndroidFilePhase.Failed, Text = ex.Message }; }
        lock (_gate)
        {
            var jobs = _active[id];
            jobs.Remove(job);
            if (jobs.Count == 0) _active.Remove(id);
            _recent = (id, state);
        }
        job.Stop.Dispose();
        Notify(id);
        job.Done.TrySetResult();
    }

    internal void Cancel(string id)
    {
        Job[] jobs;
        lock (_gate) jobs = _active.TryGetValue(id, out var active) ? active.ToArray() : [];
        foreach (var job in jobs) TryCancel(job);
    }

    private static void TryCancel(Job job)
    {
        try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal Task CloseAsync()
    {
        Job[] jobs;
        lock (_gate) { _closed = true; jobs = _active.Values.SelectMany(active => active).ToArray(); }
        foreach (var job in jobs) TryCancel(job);
        return Task.WhenAll(jobs.Select(job => job.Done.Task));
    }

    private void Notify(string id)
    {
        try { Changed?.Invoke(id); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine("File transfer observer: " + ex.Message); }
    }
}

