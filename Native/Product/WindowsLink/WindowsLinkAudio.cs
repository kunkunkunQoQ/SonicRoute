using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class WindowsLinkSend(CancellationToken session, bool observeSignal = false) : IDisposable
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(session);
    private readonly CapturedPcmQueue _queue = new(CapturedPcm.SampleRate * 80 / 1000);
    private readonly TaskCompletionSource _firstPacket = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _nextSignal;
    private int _hasSignal;
    private readonly Channel<bool> _available = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });

    internal CancellationToken Token => _stop.Token;
    internal Task FirstPacket => _firstPacket.Task;
    internal bool HasSignal => Volatile.Read(ref _hasSignal) != 0;

    internal Task NextSignal()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _nextSignal, next);
        return next.Task;
    }

    internal void Write(CapturedPcm pcm)
    {
        if (observeSignal && !pcm.Silent && !ProcessLoopbackSupport.IsFloatSilent(pcm.Span))
        {
            Volatile.Write(ref _hasSignal, 1);
            Interlocked.Exchange(ref _nextSignal, null)?.TrySetResult();
        }
        if (!_queue.Write(pcm)) return;
        if (!_firstPacket.Task.IsCompleted) _firstPacket.TrySetResult();
        _available.Writer.TryWrite(true);
    }

    internal async Task PumpAsync(WindowsLinkPeer peer, Guid id)
    {
        var token = Token;
        byte[] pcm16Buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (await _available.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                _available.Reader.TryRead(out _);
                while (_queue.Take() is { } packet)
                {
                    try
                    {
                        if (Stopwatch.GetElapsedTime(packet.Timing.Arrival) > TimeSpan.FromMilliseconds(120)) continue;
                        int pcm16Bytes = packet.Frames * CapturedPcm.Pcm16FrameBytes;
                        if (pcm16Buffer.Length < pcm16Bytes)
                        {
                            ArrayPool<byte>.Shared.Return(pcm16Buffer);
                            pcm16Buffer = ArrayPool<byte>.Shared.Rent(pcm16Bytes);
                        }
                        var encoded = pcm16Buffer.AsSpan(0, pcm16Bytes);
                        if (packet.Silent) encoded.Clear();
                        else ProcessLoopbackSupport.FloatToPcm16(packet.Span, MemoryMarshal.Cast<byte, short>(encoded));
                        var bytes = pcm16Buffer.AsMemory(0, pcm16Bytes);
                        for (int offset = 0; offset < bytes.Length; offset += WindowsLinkProtocol.MaxPcm)
                            await peer.SendAsync(WindowsLinkMessage.Pcm, id,
                                bytes.Slice(offset, Math.Min(WindowsLinkProtocol.MaxPcm, bytes.Length - offset)), token).ConfigureAwait(false);
                    }
                    finally { packet.Release(); }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(pcm16Buffer); }
    }

    internal void Cancel()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _queue.Dispose();
        _available.Writer.TryComplete();
        _stop.Dispose();
    }
}

internal sealed class WindowsLinkReceive : IAsyncDisposable
{
    internal const string Prefix = ExternalAudioPreference.WindowsPrefix;
    // Keep receive volume independent of other SonicRoute streams using GUID_NULL on this endpoint.
    private static readonly Guid PlaybackSession = new("d7281a80-8991-4def-86aa-731899685db7");
    private readonly CancellationTokenSource _stop;
    private readonly object _packets = new();
    private volatile WindowsLinkApp _app;
    private int _closed;
    internal WindowsLinkPeer Peer { get; }
    internal WindowsLinkApp App => _app;
    internal bool Shared { get; }
    internal Guid Stream { get; } = Guid.NewGuid();
    internal string Id { get; }
    internal string PreferenceKey { get; }
    internal AirPlayAudioOutput Playback { get; }
    internal Task StartTask { get; set; } = Task.CompletedTask;
    internal TaskCompletionSource<WindowsLinkResult> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource FirstPacket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile bool Visible;
    internal CancellationToken Token { get; }
    internal bool IsActive => Visible && !Token.IsCancellationRequested;

    internal WindowsLinkReceive(WindowsLinkPeer peer, WindowsLinkApp app, bool shared, AndroidAudioSettingsStore? preferences, Action changed)
    {
        Peer = peer;
        _app = app;
        Shared = shared;
        PreferenceKey = ExternalAudioPreference.WindowsKey(peer.Id, app.Application);
        Id = PreferenceKey + ":" + Stream.ToString("N");
        _stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        Token = _stop.Token;
        Playback = new AirPlayAudioOutput(app.DeviceAudio ? L10n.T("WindowsLink.DeviceAudio") : app.Name, () => { if (IsActive) changed(); },
            () => _ = peer.StopReceivingAsync(this, notify: true),
            static (pcm, endpoint, token) => endpoint != null && AndroidOutputIdentity.IsPhoneOutput(endpoint)
                ? PcRoutingApi.CreatePhonePcmPlayer(pcm, endpoint, token)
                : new WasapiPcmPlayer(pcm, endpoint, PlaybackSession),
            DefaultOutputNotifications.Subscribe, Token, preferences, PreferenceKey,
            static outputs => ExternalAudioBridge.ResolveAvailableOutputs(outputs
                .Where(id => id != AndroidAudioSession.SourcePhoneOutputId).ToArray()),
            ExternalAudioBridge.ResolveSavedMirrorGain, AudioGroups.ExternalLevel);
    }

    internal AudioAppInfo Card() => new()
    {
        ProcessId = 0, ExternalSourceId = Id, ExternalPreferenceKey = PreferenceKey,
        ProcessName = PreferenceKey, DisplayName = App.DeviceAudio ? L10n.T("WindowsLink.DeviceAudio") : App.Name,
        SourceLabel = string.Format(L10n.T("Phone.FromDevice"), Peer.Name), HasActiveSession = true
    };

    internal NativeAppIconService.IconBitmap? Icon => Peer.GetCachedIcon(App.Icon);

    internal bool UpdateApp(WindowsLinkApp app)
    {
        if (app == _app) return false;
        _app = app;
        return true;
    }

    internal void Write(ReadOnlySpan<byte> data)
    {
        lock (_packets)
        {
            if (_closed != 0 || Token.IsCancellationRequested) return;
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            float[] buffer = ArrayPool<float>.Shared.Rent(pcm.Length);
            try
            {
                for (int i = 0; i < pcm.Length; i++) buffer[i] = pcm[i] * (1f / 32768f);
                Playback.Write(buffer.AsSpan(0, pcm.Length), CapturedPcm.SampleRate);
                if (!FirstPacket.Task.IsCompleted) FirstPacket.TrySetResult();
            }
            finally { ArrayPool<float>.Shared.Return(buffer); }
        }
    }

    internal void Cancel()
    {
        if (Volatile.Read(ref _closed) == 0)
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_packets)
        {
            if (_closed != 0) return;
            Volatile.Write(ref _closed, 1);
        }
        _stop.Cancel();
        Started.TrySetCanceled(Token);
        FirstPacket.TrySetCanceled(Token);
        try { await Playback.DisposeAsync().ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
