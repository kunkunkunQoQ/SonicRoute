using System.Diagnostics;
using SonicRoute.Native.Audio;

namespace SonicRoute.AndroidAudio;

/// <summary>Process-loopback capture backed by the Native Audio library's generated COM activation path.</summary>
internal static class PcProcessLoopbackCapture
{
    internal const string CaptureSessionId = ProcessCaptureIdentity.SessionId;

    internal static async Task RunMtaCaptureLoopAsync(int processId, Stream destination, CancellationToken token,
        Action? onProcessExited, Action<int, int>? onPacketStreamed = null, Action? onStarted = null, bool excludeProcessTree = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var queue = new CapturedPcmQueue(CapturedPcm.SampleRate / 8);
        using var available = new SemaphoreSlim(0, 1);
        using var source = onProcessExited == null ? null : Process.GetProcessById(processId);
        void SourceExited(object? sender, EventArgs args)
        {
            try { onProcessExited!(); } catch { }
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (source != null)
        {
            source.Exited += SourceExited;
            source.EnableRaisingEvents = true;
        }
        var capture = Task.Factory.StartNew(() =>
        {
            bool ready = false;
            try
            {
                ProcessCapture.Run((uint)processId, new Guid(CaptureSessionId), stop.Token, packet =>
                {
                    if (queue.Write(packet) && available.CurrentCount == 0) available.Release();
                }, _ =>
                {
                    if (ready) return;
                    ready = true;
                    onStarted?.Invoke();
                }, excludeProcessTree);
            }
            finally { stop.Cancel(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            const int rate = CapturedPcm.SampleRate;
            long maxAge = Stopwatch.Frequency * 120 / 1000;
            while (!stop.IsCancellationRequested)
            {
                // A blocked socket or SRAP credit never holds the capture thread.
                // After a stall, favor the last few packets over replaying the backlog.
                queue.Trim(rate * 60 / 1000, Stopwatch.GetTimestamp() - maxAge);
                var packet = queue.Take();
                if (packet == null)
                {
                    await available.WaitAsync(stop.Token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    int offset = Math.Max(0, packet.Frames - rate * 40 / 1000) * CapturedPcm.FrameBytes;
                    ReadOnlyMemory<byte> bytes = packet.Bytes[offset..];
                    int sent = bytes.Length;
                    if (destination is SrapPcmOutput srap)
                        sent = await srap.WriteLiveAsync(bytes, packet.Timing.EarliestTime + maxAge, stop.Token).ConfigureAwait(false);
                    else
                        await destination.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                    if (sent != 0 && onPacketStreamed != null)
                        onPacketStreamed(sent, packet.Silent || !bytes.Span[..sent].ContainsAnyExcept((byte)0) ? 0 : sent);
                }
                finally { packet.Release(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            if (source != null) source.Exited -= SourceExited;
            try { await capture.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
    }
}
