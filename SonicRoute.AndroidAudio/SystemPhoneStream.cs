using System.Runtime.InteropServices;
using SonicRoute.AirPlay;

namespace SonicRoute.AndroidAudio;

/// <summary>One explicit PC mix per phone, with a stable app identity and a fresh session on every attachment.</summary>
internal sealed class SystemPhoneStream : IDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Action changed;
    private readonly string initialOutput;
    private readonly object gate = new();
    private AttachedPlayer? attached;
    private IPhonePcmConnection? connection;
    private byte[] floats = [], pcm = [];

    internal AndroidDevice Device { get; }
    internal string Key { get; }
    internal string Id { get; }
    internal AirPlayAudioOutput Playback { get; }
    internal CancellationToken Token => lifetime.Token;
    internal Task Ended => ended.Task;
    internal Task Ready => ready.Task;
    internal bool Playing => ready.Task.IsCompletedSuccessfully && !lifetime.IsCancellationRequested;
    internal void Stop() { try { lifetime.Cancel(); } catch (ObjectDisposedException) { } }

    internal SystemPhoneStream(AndroidDevice device, string profile, string name, Action changed, CancellationToken attachment,
        Func<AndroidPcmSource, string?, CancellationToken, IPcmPlayer> createPlayer,
        AndroidAudioSettingsStore? settings = null,
        Func<string?, string, (int VolumePercent, bool Muted)?>? resolveMirrorGain = null,
        Func<string?, PcmGroupLevel>? resolveGroupLevel = null)
    {
        Device = device;
        Key = ExternalAudioPreference.SystemPrefix + profile;
        Id = Key + ":" + Guid.NewGuid().ToString("N");
        this.changed = changed;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(attachment);
        string phoneKey = AndroidDeviceIdentity.Key(device);
        initialOutput = AndroidOutputIdentity.FormatDeviceId(phoneKey, AndroidOutputSink.Current.Key);
        bool UsesTrack(string? id) => AndroidOutputIdentity.TryParseDeviceId(id, out var key, out var sink) &&
            string.Equals(key, phoneKey, StringComparison.OrdinalIgnoreCase) &&
            (device.IsApp || sink == AndroidOutputSink.Current.Key);
        IPcmPlayer Create(AndroidPcmSource source, string? endpoint, CancellationToken token)
        {
            if (!UsesTrack(endpoint)) return createPlayer(source, endpoint, token);
            AndroidOutputIdentity.TryParseDeviceId(endpoint, out _, out var sink);
            return new AttachedPlayer(this, source, sink);
        }
        void Validate(string?[] ids)
        {
            // The Android app owns one track. Switch its route in place, including when
            // it becomes a forward, and reject two simultaneous targets on that track.
            if (device.IsApp && ids.Where(UsesTrack).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                throw new SrapException("busy");
        }
        Playback = new(name, () => { if (Playing) changed(); }, Stop, Create,
            DefaultOutputNotifications.Subscribe, Token, settings, Key,
            resolveMirrorGain: resolveMirrorGain, resolveGroupLevel: resolveGroupLevel, validateOutputs: Validate);
    }

    // The listen request owns its original connection until stop. Reuse it as a normal
    // primary or mirror, without opening another track or closing it during a route swap.
    private sealed class AttachedPlayer(SystemPhoneStream owner, AndroidPcmSource source, string sink) : IPcmPlayer
    {
        internal AndroidPcmSource Source => source;
        public void Play()
        {
            if (owner.Device.IsApp)
                owner.connection!.SwitchTargetAsync(sink, owner.Token).GetAwaiter().GetResult();
            lock (owner.gate) owner.attached = this;
        }
        public void Stop() { lock (owner.gate) if (owner.attached == this) owner.attached = null; }
        public void Dispose() => Stop();
    }

    private ReadOnlyMemory<byte> Render(ReadOnlyMemory<byte> input)
    {
        // The capture loop is the only producer. Its next packet arrives after the write completes.
        var samples = MemoryMarshal.Cast<byte, short>(input.Span);
        if (pcm.Length < input.Length)
        {
            pcm = new byte[input.Length];
            floats = new byte[samples.Length * sizeof(float)];
        }
        var converted = MemoryMarshal.Cast<byte, float>(floats.AsSpan(0, samples.Length * sizeof(float)));
        for (int i = 0; i < samples.Length; i++) converted[i] = samples[i] / 32768f;
        lock (gate)
        {
            Playback.Write(converted, AndroidPcmSource.SampleRate);
            if (attached == null) return default;
            attached.Source.Read(floats, 0, samples.Length * sizeof(float));
        }
        AndroidPhonePcmPlayer.ConvertPcm(floats, pcm, samples.Length);
        return pcm.AsMemory(0, input.Length);
    }

    internal delegate Task Capture(Stream output, CancellationToken cancel, Action<int, int> sent,
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> render);

    internal async Task RunAsync(IPhonePcmConnection connection, Capture? capture = null)
    {
        var ct = lifetime.Token;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Sent(int bytes, int _) { if (bytes > 0) first.TrySetResult(); }
        void Failed(Exception _) => Stop();
        this.connection = connection;
        connection.Failed += Failed;
        Task? pump = null;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromSeconds(10));
            if (connection.Completion.IsCompleted) throw await connection.Completion.ConfigureAwait(false);
            if (!Device.IsApp) await connection.Stream.WriteAsync(new byte[3840], setup.Token).ConfigureAwait(false);
            await connection.WaitForRoutingAsync(setup.Token).ConfigureAwait(false);
            await Playback.StartConfirmedAsync(setup.Token, initialOutput).ConfigureAwait(false);
            pump = capture != null ? capture(connection.Stream, ct, Sent, Render) :
                PcProcessLoopbackCapture.RunMtaCaptureLoopAsync(Environment.ProcessId, connection.Stream, ct,
                    null, Sent, excludeProcessTree: true, render: Render);
            var started = await Task.WhenAny(first.Task, pump, connection.Completion).WaitAsync(setup.Token).ConfigureAwait(false);
            if (started == connection.Completion) throw await connection.Completion.ConfigureAwait(false);
            if (started == pump) { await pump.ConfigureAwait(false); throw new EndOfStreamException(); }
            if (connection is SrapPcmOutput srap) await srap.WaitForConsumptionAsync(setup.Token, firstPacketOnly: true).ConfigureAwait(false);
            if (pump.IsCompleted) { await pump.ConfigureAwait(false); throw new EndOfStreamException(); }
            ct.ThrowIfCancellationRequested();
            ready.TrySetResult();
            changed();
            if (await Task.WhenAny(pump, connection.Completion).ConfigureAwait(false) == connection.Completion)
                throw await connection.Completion.ConfigureAwait(false);
            await pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        finally
        {
            connection.Failed -= Failed;
            Stop();
            try
            {
                if (pump != null) await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { await Playback.DisposeAsync().ConfigureAwait(false); }
        }
    }

    public void Dispose()
    {
        Stop();
        ready.TrySetCanceled();
        lifetime.Dispose();
        ended.TrySetResult();
    }
}
