using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

// Captures application audio according to the requested CaptureIsolationMode:
// - StrictProcessIsolation (default for per-app routes): always runs Windows VAD\Process_Loopback.
// - AllowEndpointMixedCapture (opt-in for explicit endpoint-mixed scenarios): uses event-driven
//   native WASAPI endpoint loopback with hardened session/system-sound/topology/feedback guards
//   and unified-timeline sample-aligned handoff to/from Process Loopback.
internal static unsafe partial class AppAudioCapture
{
    private const uint LoopbackFlag = 0x00020000u;
    private static readonly Guid CaptureClientIid = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    internal static CaptureIsolationMode SelectIsolationMode(bool allowEndpointLoopback) =>
        allowEndpointLoopback ? CaptureIsolationMode.AllowEndpointMixedCapture : CaptureIsolationMode.StrictProcessIsolation;

    internal static void Run(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        CaptureIsolationMode isolationMode = CaptureIsolationMode.StrictProcessIsolation,
        Func<bool>? allowEndpointMixedCapture = null,
        Func<int, bool>? canPassthroughNativeRate = null)
    {
        using var mta = new MtaScope();
        using var resume = new AutoResetEvent(false);
        void Wake() { try { resume.Set(); } catch (ObjectDisposedException) { } }
        WasapiRecovery.Resuming += Wake;
        try
        {
            RunLoop(pid, session, sessionSuffix, isTargetProcess, excludedEndpoints, controller, token,
                packet, started, resume, isolationMode, allowEndpointMixedCapture, canPassthroughNativeRate);
        }
        finally
        {
            controller?.Attach(null);
            controller?.SetTelemetryReader(null);
            WasapiRecovery.Resuming -= Wake;
        }
    }

    // Legacy overload kept for existing callers/benchmarks; maps boolean flag to CaptureIsolationMode.
    internal static void Run(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        bool allowExclusiveEndpoint) =>
        Run(pid, session, sessionSuffix, isTargetProcess, excludedEndpoints, controller, token, packet, started,
            allowExclusiveEndpoint ? CaptureIsolationMode.AllowEndpointMixedCapture : CaptureIsolationMode.StrictProcessIsolation);

    // ITU-R BS.775 compliant 5.1 / 7.1 float surround downmix to stereo with NaN/Inf sanitization
    // and soft-knee peak limiting so center dialogue and rear/side channels are never dropped.
    internal static void DownmixSurroundFloatToStereo(ReadOnlySpan<float> src, int channels, uint channelMask, Span<float> dstFloats)
    {
        const float CenterGain = 0.70710678f;   // -3 dB
        const float SurroundGain = 0.70710678f; // -3 dB
        const float Back71Gain = 0.5f;          // -6 dB when paired with side channels (0x63F)

        static float Clean(float v) => float.IsFinite(v) ? v : 0f;

        int frames = dstFloats.Length / 2;
        if (channels == 6 && (channelMask is 0x3F or 0x60F or 0))
        {
            for (int i = 0, s = 0; i < frames; i++, s += 6)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * SurroundGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * SurroundGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }
        if (channels == 8 && channelMask == 0x63F)
        {
            // Standard 7.1 Home Theater: FL, FR, FC, LFE, BL, BR, SL, SR
            for (int i = 0, s = 0; i < frames; i++, s += 8)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * Back71Gain + Clean(src[s + 6]) * SurroundGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * Back71Gain + Clean(src[s + 7]) * SurroundGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }
        if (channels == 8 && channelMask == 0xFF)
        {
            // 7.1 Wide: FL, FR, FC, LFE, BL, BR, FLC, FRC
            for (int i = 0, s = 0; i < frames; i++, s += 8)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * SurroundGain + Clean(src[s + 6]) * CenterGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * SurroundGain + Clean(src[s + 7]) * CenterGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }

        for (int i = 0, s = 0; i < frames; i++, s += channels)
        {
            dstFloats[i * 2] = Clean(src[s]);
            dstFloats[i * 2 + 1] = Clean(src[s + 1]);
        }
    }

    private static void RunLoop(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started, AutoResetEvent resume,
        CaptureIsolationMode isolationMode, Func<bool>? allowEndpointMixedCapture,
        Func<int, bool>? canPassthroughNativeRate)
    {
        bool startedReported = false;
        long priorDiscontinuities = 0;
        ExclusiveEndpointLoopback? activeFast = null;
        ProcessCapture? activeProc = null;
        long ReadDiscontinuities() => Volatile.Read(ref priorDiscontinuities) +
            (activeFast?.Discontinuities ?? activeProc?.Discontinuities ?? 0);

        // Zero-overhead direct path for StrictProcessIsolation: no timeline history ring,
        // no packet cloning, no dispose queue, and no periodic timers or polling.
        // If the user explicitly opts into Endpoint Loopback at runtime, wake once via resume
        // and transition cleanly into the mixed-capture loop below.
        if (isolationMode != CaptureIsolationMode.AllowEndpointMixedCapture)
        {
            controller?.SetTelemetryReader(static () => new CaptureTelemetrySnapshot(
                CaptureActivePath.StrictProcess, EndpointFallbackReason.ConfigDisabled,
                null, CapturedPcm.SampleRate, false, 0, 0, 0, 0, 0, 0));
            bool promoted = RunStrictProcessLoop(pid, session, controller, token, packet, started, resume,
                allowEndpointMixedCapture, ReadDiscontinuities, p => activeProc = p,
                ref startedReported, ref priorDiscontinuities);
            if (!promoted) return;
        }

        using var bridge = new CaptureTimelineBridge();
        using var upgradeEvent = new AutoResetEvent(false);
        bool useEndpointFast = allowEndpointMixedCapture == null || allowEndpointMixedCapture();
        int retries = 0;
        bool previouslyStarted = startedReported;
        bool hasEmitted = false;
        ExclusiveEndpointLoopback? preopenedFast = null;
        ProcessCapture? preopenedProc = null;
        using var deferredDisposals = new CaptureDisposeQueue();
        var parallelOpener = new BoundedParallelOpener();
        object backoffGate = new();
        EndpointUpgradeBackoff upgradeBackoff = default;
        long nextUpgradeProbeTicks = 0;
        int upgradeProbeInFlight = 0;
        int probesSuspendedForSilence = 0;
        long lastNonSilentTick = 0;
        int activePath = (int)CaptureActivePath.ProcessFallback;
        int lastFallbackReason = (int)(useEndpointFast ? EndpointFallbackReason.None : EndpointFallbackReason.ConfigDisabled);
        long endpointSwitches = 0;
        string? lastSourceEndpointId = null;
        int lastSourceSampleRate = CapturedPcm.SampleRate;
        int lastNativeRatePassthrough = 0;

        upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);

        controller?.SetTelemetryReader(() => new CaptureTelemetrySnapshot(
            (CaptureActivePath)Volatile.Read(ref activePath),
            (EndpointFallbackReason)Volatile.Read(ref lastFallbackReason),
            Volatile.Read(ref lastSourceEndpointId),
            Volatile.Read(ref lastSourceSampleRate),
            Volatile.Read(ref lastNativeRatePassthrough) != 0,
            Interlocked.Read(ref endpointSwitches),
            bridge.AlignedHandoffs,
            bridge.SilentHandoffs,
            bridge.UnalignedFallbacks,
            bridge.PacedOverflowEvents,
            bridge.PacedOverflowFrames));

        void RecordFallbackReason(EndpointFallbackReason reason)
        {
            if (reason != EndpointFallbackReason.None)
                Volatile.Write(ref lastFallbackReason, (int)reason);
        }

        void DeferDispose(IDisposable? obj)
        {
            if (obj != null) deferredDisposals.Enqueue(obj);
        }

        void EmitBridged(CapturedPcm pcm)
        {
            hasEmitted = true;
            if (!pcm.Silent)
            {
                long arrival = pcm.Timing.Arrival;
                Volatile.Write(ref lastNonSilentTick, arrival);
                if (Interlocked.Exchange(ref probesSuspendedForSilence, 0) != 0)
                {
                    lock (backoffGate)
                    {
                        upgradeBackoff.NotifyAudioResumed(arrival);
                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                    }
                }
            }
            bridge.Emit(pcm, packet);
        }

        bool CanAutoUpgrade() => allowEndpointMixedCapture != null && allowEndpointMixedCapture();

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (useEndpointFast && (allowEndpointMixedCapture == null || allowEndpointMixedCapture()))
                {
                    ExclusiveEndpointLoopback? fast = preopenedFast;
                    preopenedFast = null;
                    EndpointFallbackReason findReason = EndpointFallbackReason.None;
                    string? sourceEndpointId = fast?.EndpointId
                        ?? TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out findReason);
                    if (sourceEndpointId != null)
                    {
                        long openedAt = Stopwatch.GetTimestamp();
                        int controlledFallback = 0;
                        try
                        {
                            bool alreadyRunning = fast != null;
                            fast ??= new ExclusiveEndpointLoopback(sourceEndpointId, session, sessionSuffix,
                                isTargetProcess, excludedEndpoints, canPassthroughNativeRate, token, resume);
                            try
                            {
                                var thisStream = fast;
                                controller?.Attach(thisStream.RevalidateSinks, onRequestFallback: () =>
                                {
                                    Interlocked.Exchange(ref controlledFallback, 1);
                                    thisStream.WakeForHandoff();
                                });
                                try
                                {
                                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                                    {
                                        RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                                        useEndpointFast = false;
                                        continue;
                                    }
                                    if (!alreadyRunning)
                                    {
                                        fast.Start();
                                        if (!fast.ConfirmExclusiveAfterStart())
                                        {
                                            RecordFallbackReason(fast.InvalidationReason);
                                            useEndpointFast = false;
                                            lock (backoffGate)
                                            {
                                                upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), 0, controlledFallback: false);
                                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                            }
                                            continue;
                                        }
                                    }
                                    else if (fast.Invalidated || excludedEndpoints().Contains(sourceEndpointId))
                                    {
                                        RecordFallbackReason(fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.SinkConflict);
                                        useEndpointFast = false;
                                        lock (backoffGate)
                                        {
                                            upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), 0, controlledFallback: false);
                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                        }
                                        continue;
                                    }
                                    previouslyStarted = true;
                                    activeFast = fast;
                                    Volatile.Write(ref activePath, (int)CaptureActivePath.EndpointLoopback);
                                    Volatile.Write(ref lastFallbackReason, (int)EndpointFallbackReason.None);
                                    Volatile.Write(ref lastSourceEndpointId, sourceEndpointId);
                                    Volatile.Write(ref lastSourceSampleRate, fast.SourceSampleRate);
                                    Volatile.Write(ref lastNativeRatePassthrough, fast.NativeRatePassthrough ? 1 : 0);
                                    Interlocked.Increment(ref endpointSwitches);
                                    if (!startedReported)
                                    {
                                        startedReported = true;
                                        started?.Invoke(new(true, true, sourceEndpointId), ReadDiscontinuities);
                                    }
                                    using var priority = AudioThreadPriority.Enter(proAudio: true);
                                    bool startupCheckDone = alreadyRunning;
                                    if (alreadyRunning) fast.DrainShared(EmitBridged, allowNativeRate: !bridge.HasPendingTransition);
                                    while (fast.WaitForPacket(startupCheckDone ? Timeout.Infinite : 90, out bool timedOut))
                                    {
                                        if (timedOut)
                                        {
                                            if (!startupCheckDone && IsTargetActiveOn(sourceEndpointId, isTargetProcess, sessionSuffix))
                                            {
                                                RecordFallbackReason(EndpointFallbackReason.StartupSilentTimeout);
                                                useEndpointFast = false;
                                                break;
                                            }
                                            startupCheckDone = true;
                                            continue;
                                        }
                                        bool allowNative = !bridge.HasPendingTransition;
                                        if (fast.DrainShared(EmitBridged, allowNativeRate: allowNative)) startupCheckDone = true;
                                        Volatile.Write(ref lastNativeRatePassthrough, fast.NativeRatePassthrough && allowNative ? 1 : 0);
                                        if (fast.Invalidated) break;
                                    }
                                    bool requested = Volatile.Read(ref controlledFallback) != 0;
                                    if (fast.Invalidated || !useEndpointFast || requested)
                                    {
                                        RecordFallbackReason(requested
                                            ? EndpointFallbackReason.ConfigDisabled
                                            : fast.InvalidationReason);
                                        useEndpointFast = false;
                                        long endpointMs = (long)Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                                        lock (backoffGate)
                                        {
                                            upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), endpointMs, requested);
                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                        }
                                        if (requested && !fast.Invalidated && hasEmitted)
                                        {
                                            // Keep draining a valid stream while the replacement activates.
                                            preopenedProc = TryParallelFallbackToProcess(fast, pid, session, bridge, packet,
                                                parallelOpener, token, resume, upgradeEvent);
                                            if (preopenedProc != null)
                                            {
                                                // Offload COM notification teardown from the live capture thread.
                                                DeferDispose(fast);
                                                fast = null;
                                            }
                                        }
                                        else if (hasEmitted)
                                        {
                                            bridge.BeginHandoff(toHigherLatency: true);
                                        }
                                        continue;
                                    }
                                    continue;
                                }
                                finally { controller?.Attach(null); }
                            }
                            finally
                            {
                                Interlocked.Add(ref priorDiscontinuities, activeFast?.Discontinuities ?? 0);
                                activeFast = null;
                                Volatile.Write(ref lastNativeRatePassthrough, 0);
                                fast?.Dispose();
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception error) when (error is COMException or InvalidDataException or InvalidOperationException)
                        {
                            RecordFallbackReason(EndpointFallbackReason.ComError);
                            long endpointMs = (long)Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                            if (endpointMs > 5_000) retries = 0;
                            useEndpointFast = false;
                            lock (backoffGate)
                            {
                                upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), endpointMs, controlledFallback: false);
                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                            }
                            if (hasEmitted) bridge.BeginHandoff(toHigherLatency: true);
                            continue;
                        }
                    }
                    RecordFallbackReason(findReason);
                    useEndpointFast = false;
                    lock (backoffGate)
                    {
                        upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                    }
                }
                else
                {
                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                        RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                    useEndpointFast = false;
                }

                // Standard per-process loopback path.
                long procOpenedAt = Stopwatch.GetTimestamp();
                Volatile.Write(ref activePath, (int)CaptureActivePath.ProcessFallback);
                Volatile.Write(ref lastSourceSampleRate, CapturedPcm.SampleRate);
                Volatile.Write(ref lastNativeRatePassthrough, 0);
                Volatile.Write(ref probesSuspendedForSilence, 0);
                upgradeEvent.Reset();
                int upgradeRequested = 0;
                try
                {
                    bool procAlreadyStarted = preopenedProc != null;
                    ProcessCapture? capture = preopenedProc ?? new ProcessCapture(pid, session, token, excludeProcessTree: false,
                        resume: resume, extraWake: upgradeEvent);
                    preopenedProc = null;
                    try
                    {
                        void WakeUpgradeLoop()
                        {
                            try { upgradeEvent.Set(); } catch (ObjectDisposedException) { }
                        }
                        void OnFallbackSettingChanged()
                        {
                            if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                            {
                                RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                                lock (backoffGate)
                                {
                                    upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
                                    Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                }
                            }
                            WakeUpgradeLoop();
                        }
                        void RequestUpgrade()
                        {
                            if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture()) return;
                            if (Interlocked.Exchange(ref upgradeRequested, 1) == 0) WakeUpgradeLoop();
                        }
                        void OnFallbackSinksOrTopologyChanged()
                        {
                            if (!CanAutoUpgrade()) return;
                            Volatile.Write(ref probesSuspendedForSilence, 0);
                            lock (backoffGate)
                            {
                                upgradeBackoff.NotifyTopologyChanged(Stopwatch.GetTimestamp());
                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                            }
                            WakeUpgradeLoop();
                        }
                        // Event-driven topology monitor while in ProcessFallback: zero polling,
                        // prompts a 1s debounced re-probe if devices or default output change.
                        FallbackTopologyWatch? topologyWatch = null;
                        IDisposable? topologySub = null;
                        if (allowEndpointMixedCapture != null)
                        {
                            topologyWatch = new FallbackTopologyWatch(OnFallbackSinksOrTopologyChanged);
                            try { topologySub = DeviceNotificationHub.Subscribe(topologyWatch); }
                            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.FallbackTopologyWatch", ex); }
                        }
                        // Attach sink, fallback, and upgrade callbacks on the active ProcessCapture.
                        // Fallback while already in ProcessCapture wakes the wait so it drops to Timeout.Infinite immediately.
                        controller?.Attach(
                            onSinksChanged: allowEndpointMixedCapture != null ? OnFallbackSinksOrTopologyChanged : null,
                            onRequestFallback: OnFallbackSettingChanged,
                            onRequestUpgrade: RequestUpgrade);
                        try
                        {
                            if (!procAlreadyStarted) capture.Start();
                            previouslyStarted = true;
                            activeProc = capture;
                            if (!startedReported)
                            {
                                startedReported = true;
                                started?.Invoke(new(capture.EventDriven, false, null), ReadDiscontinuities);
                            }
                            using var priority = AudioThreadPriority.Enter(proAudio: true);
                            if (procAlreadyStarted) capture.DrainShared(EmitBridged);
                            while (true)
                            {
                                int processWaitMs = Timeout.Infinite;
                                if (CanAutoUpgrade())
                                {
                                    long now = Stopwatch.GetTimestamp();
                                    // Suspend periodic probing while target audio is paused/silent for >= 2s
                                    // (zero idle wakes and zero COM enumerations until playback resumes).
                                    if (EndpointUpgradeBackoff.IsSuspendedForSilence(now, Volatile.Read(ref lastNonSilentTick), procOpenedAt))
                                    {
                                        Volatile.Write(ref probesSuspendedForSilence, 1);
                                        processWaitMs = Timeout.Infinite;
                                    }
                                    else
                                    {
                                        long dueAt = Volatile.Read(ref nextUpgradeProbeTicks);
                                        if (now >= dueAt && Interlocked.CompareExchange(ref upgradeProbeInFlight, 1, 0) == 0)
                                        {
                                            // Push the next deadline forward before queuing the ThreadPool probe
                                            // so the capture loop neither busy-spins nor launches overlapping probes.
                                            lock (backoffGate)
                                            {
                                                int delay = upgradeBackoff.CurrentDelayMs > 0
                                                    ? upgradeBackoff.CurrentDelayMs
                                                    : EndpointUpgradeBackoff.InitialDelayMs;
                                                Volatile.Write(ref nextUpgradeProbeTicks, now + EndpointUpgradeBackoff.MsToTicks(delay));
                                            }
                                            ThreadPool.UnsafeQueueUserWorkItem(static probe => probe(), () =>
                                            {
                                                try
                                                {
                                                    if (token.IsCancellationRequested || !CanAutoUpgrade()) return;
                                                    using var mta = new MtaScope();
                                                    string? candidate = TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out var reason);
                                                    if (candidate != null && !token.IsCancellationRequested && CanAutoUpgrade())
                                                    {
                                                        if (controller != null) controller.RequestUpgradeToEndpoint();
                                                        else RequestUpgrade();
                                                    }
                                                    else
                                                    {
                                                        RecordFallbackReason(reason);
                                                        lock (backoffGate)
                                                        {
                                                            upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                                        }
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    RecordFallbackReason(EndpointFallbackReason.ComError);
                                                    AudioDiagnosticHook.Record("Audio.Capture.UpgradeProbe", ex);
                                                    lock (backoffGate)
                                                    {
                                                        upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                                    }
                                                }
                                                finally
                                                {
                                                    Volatile.Write(ref upgradeProbeInFlight, 0);
                                                }
                                            }, preferLocal: false);
                                        }
                                        lock (backoffGate)
                                        {
                                            processWaitMs = Volatile.Read(ref upgradeProbeInFlight) != 0
                                                ? Math.Clamp(upgradeBackoff.CurrentDelayMs > 0 ? upgradeBackoff.CurrentDelayMs : EndpointUpgradeBackoff.InitialDelayMs,
                                                    250, EndpointUpgradeBackoff.MaxDelayMs)
                                                : Math.Max(50, upgradeBackoff.RemainingWaitMs(now));
                                        }
                                    }
                                }

                                if (!capture.WaitForPacket(processWaitMs, out bool processTimedOut)) break;
                                if (!processTimedOut || !capture.EventDriven) capture.DrainShared(EmitBridged);

                                if (Volatile.Read(ref upgradeRequested) != 0)
                                {
                                    Interlocked.Exchange(ref upgradeRequested, 0);
                                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture()) continue;
                                    preopenedFast = TryParallelUpgradeToEndpoint(capture, bridge, packet,
                                        session, sessionSuffix, isTargetProcess, excludedEndpoints, canPassthroughNativeRate,
                                        parallelOpener, token, resume, out var upgradeFailReason);
                                    if (preopenedFast != null)
                                    {
                                        useEndpointFast = true;
                                        DeferDispose(capture);
                                        capture = null;
                                        break;
                                    }
                                    RecordFallbackReason(upgradeFailReason);
                                    lock (backoffGate)
                                    {
                                        upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            controller?.Attach(null);
                            topologyWatch?.Stop();
                            topologySub?.Dispose();
                        }
                    }
                    finally
                    {
                        Interlocked.Add(ref priorDiscontinuities, activeProc?.Discontinuities ?? 0);
                        activeProc = null;
                        capture?.Dispose();
                    }
                }
                catch (COMException error) when (!previouslyStarted && ProcessLoopbackSupport.IsUnsupported(error.HResult))
                {
                    throw ProcessLoopbackSupport.ReportUnavailable(error, false);
                }
                catch (Exception error) when (previouslyStarted &&
                    (error is TimeoutException || error is COMException com && WasapiRecovery.CanReopen(com)))
                {
                    if (Stopwatch.GetElapsedTime(procOpenedAt).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    token.WaitHandle.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        finally
        {
            preopenedFast?.Dispose();
            preopenedProc?.Dispose();
        }
    }

    private static bool RunStrictProcessLoop(uint pid, Guid session, AppCaptureController? controller,
        CancellationToken token, Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        AutoResetEvent resume, Func<bool>? allowEndpointMixedCapture,
        Func<long> readDiscontinuities, Action<ProcessCapture?> setActive,
        ref bool startedReported, ref long priorDiscontinuities)
    {
        ProcessCapture? active = null;
        bool previouslyStarted = startedReported;
        int retries = 0;
        int promoteRequested = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (allowEndpointMixedCapture?.Invoke() == true && Volatile.Read(ref promoteRequested) != 0)
                return true;
            long openedAt = Stopwatch.GetTimestamp();
            try
            {
                using var capture = new ProcessCapture(pid, session, token, excludeProcessTree: false, resume: resume);
                if (controller != null && allowEndpointMixedCapture != null)
                {
                    controller.Attach(null, onRequestUpgrade: () =>
                    {
                        if (allowEndpointMixedCapture() && Interlocked.Exchange(ref promoteRequested, 1) == 0)
                        {
                            try { resume.Set(); } catch (ObjectDisposedException) { }
                        }
                    });
                }
                try
                {
                    // Close the startup race window if the user toggled opt-in on before Attach completed.
                    if (allowEndpointMixedCapture?.Invoke() == true)
                        return true;
                    capture.Start();
                    previouslyStarted = true;
                    active = capture;
                    setActive(capture);
                    if (!startedReported)
                    {
                        startedReported = true;
                        started?.Invoke(new(capture.EventDriven, false, null), readDiscontinuities);
                    }
                    using var priority = AudioThreadPriority.Enter(proAudio: true);
                    while (capture.WaitForPacket(Timeout.Infinite)) capture.DrainShared(packet);
                }
                finally
                {
                    controller?.Attach(null);
                }
                if (Volatile.Read(ref promoteRequested) != 0 && allowEndpointMixedCapture?.Invoke() == true)
                    return true;
            }
            catch (COMException error) when (!previouslyStarted && ProcessLoopbackSupport.IsUnsupported(error.HResult))
            {
                throw ProcessLoopbackSupport.ReportUnavailable(error, false);
            }
            catch (Exception error) when (previouslyStarted &&
                (error is TimeoutException || error is COMException com && WasapiRecovery.CanReopen(com)))
            {
                if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                if (++retries > 3) throw;
                token.WaitHandle.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
            }
            finally
            {
                Interlocked.Add(ref priorDiscontinuities, active?.Discontinuities ?? 0);
                active = null;
                setActive(null);
            }
        }
    }

    // Keep draining the valid stream while activating the replacement on the bounded MTA opener.
    // Publication and abandonment share one lock; a late opener owns its own cleanup.
    private static ProcessCapture? TryParallelFallbackToProcess(ExclusiveEndpointLoopback fast, uint pid, Guid session,
        CaptureTimelineBridge bridge, Action<CapturedPcm> downstream, BoundedParallelOpener parallelOpener,
        CancellationToken token, WaitHandle resume, WaitHandle extraWake)
    {
        ProcessCapture? openedProc = null;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        bool started = parallelOpener.TryStart(() =>
        {
            ProcessCapture? p = null;
            try
            {
                p = new ProcessCapture(pid, session, token, excludeProcessTree: false, resume: resume, extraWake: extraWake);
                p.Start();
                lock (openDone)
                {
                    if (!abandoned && !token.IsCancellationRequested)
                    {
                        openedProc = p;
                        p = null;
                    }
                }
                p?.Dispose();
            }
            catch { p?.Dispose(); }
            finally { try { openDone.Set(); } catch (ObjectDisposedException) { } }
        });
        if (!started)
        {
            bridge.BeginHandoff(toHigherLatency: true);
            return null;
        }

        ProcessCapture? proc = null;
        try
        {
            Action<CapturedPcm> deliver = pcm => bridge.Emit(pcm, downstream);
            var sw = Stopwatch.StartNew();
            WaitHandle[] openWaits = [openDone, fast.BufferEvent, token.WaitHandle];
            while (sw.ElapsedMilliseconds < 600 && !token.IsCancellationRequested)
            {
                fast.DrainShared(deliver, allowNativeRate: false);
                int w = WaitHandle.WaitAny(openWaits, 15);
                if (w == 0 || w == 2) break;
            }
            lock (openDone)
            {
                abandoned = true;
                proc = openedProc;
                openedProc = null;
            }
            if (proc == null || token.IsCancellationRequested)
            {
                bridge.BeginHandoff(toHigherLatency: true);
                return null;
            }

            WaitHandle[] readyWaits = [proc.BufferEvent, fast.BufferEvent, token.WaitHandle];
            bool procReady = false;
            long waitStart = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds < 70 && !token.IsCancellationRequested)
            {
                if (fast.Invalidated) break;
                fast.DrainShared(deliver, allowNativeRate: false);
                int w = WaitHandle.WaitAny(readyWaits, 15);
                if (w == 0) { procReady = true; break; }
                if (w == 2) break;
            }
            token.ThrowIfCancellationRequested();
            fast.DrainShared(deliver, allowNativeRate: false);
            bridge.BeginHandoff(toHigherLatency: true);
            if (procReady) proc.DrainShared(deliver);
            var accepted = proc;
            proc = null;
            return accepted;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            bridge.BeginHandoff(toHigherLatency: true);
            return null;
        }
        finally
        {
            lock (openDone) abandoned = true;
            openedProc?.Dispose();
            proc?.Dispose();
        }
    }

    // Upgrade only with an aligned tail and a still-valid destination. Keep ProcessLB
    // running through discovery, confirmation and correlation of the future buffer.
    private static ExclusiveEndpointLoopback? TryParallelUpgradeToEndpoint(ProcessCapture proc,
        CaptureTimelineBridge bridge, Action<CapturedPcm> downstream, Guid session, string sessionSuffix,
        Func<int, bool> isTargetProcess, Func<HashSet<string>> excludedEndpoints,
        Func<int, bool>? canPassthroughNativeRate, BoundedParallelOpener parallelOpener,
        CancellationToken token, WaitHandle resume, out EndpointFallbackReason failReason)
    {
        failReason = EndpointFallbackReason.None;
        ExclusiveEndpointLoopback? openedFast = null;
        EndpointFallbackReason openFailReason = EndpointFallbackReason.None;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        bool started = parallelOpener.TryStart(() =>
        {
            ExclusiveEndpointLoopback? f = null;
            try
            {
                string? endpointId = TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out var findReason);
                if (endpointId == null || Volatile.Read(ref abandoned) || token.IsCancellationRequested)
                {
                    openFailReason = findReason;
                    return;
                }
                f = new ExclusiveEndpointLoopback(endpointId, session, sessionSuffix,
                    isTargetProcess, excludedEndpoints, canPassthroughNativeRate, token, resume);
                f.Start();
                if (f.ConfirmExclusiveAfterStart())
                {
                    lock (openDone)
                    {
                        if (!abandoned && !token.IsCancellationRequested)
                        {
                            openedFast = f;
                            f = null;
                        }
                    }
                }
                else
                {
                    openFailReason = f.InvalidationReason;
                }
                f?.Dispose();
            }
            catch { openFailReason = EndpointFallbackReason.ComError; f?.Dispose(); }
            finally { try { openDone.Set(); } catch (ObjectDisposedException) { } }
        });
        if (!started)
        {
            failReason = EndpointFallbackReason.ComError;
            return null;
        }

        ExclusiveEndpointLoopback? fast = null;
        float[]? futureBuf = null;
        try
        {
            // Phase 1: Drain ProcessCapture continuously while EndpointLB discovers/opens/confirms.
            Action<CapturedPcm> deliver = pcm => bridge.Emit(pcm, downstream);
            var openSw = Stopwatch.StartNew();
            WaitHandle[] openWaits = [openDone, proc.BufferEvent, token.WaitHandle];
            while (openSw.ElapsedMilliseconds < 600 && !token.IsCancellationRequested)
            {
                proc.DrainShared(deliver);
                int w = WaitHandle.WaitAny(openWaits, 15);
                if (w == 0 || w == 2) break;
            }
            lock (openDone)
            {
                abandoned = true;
                fast = openedFast;
                openedFast = null;
            }
            if (fast == null || fast.Invalidated || token.IsCancellationRequested)
            {
                failReason = fast?.InvalidationReason ?? openFailReason;
                return null;
            }

            // Phase 2: Capture EndpointLB in parallel (at 48 kHz during correlation) while continuing
            // to emit ProcessLB smoothly, until ProcessLB's tail anchor appears in futureBuf.
            futureBuf = ArrayPool<float>.Shared.Rent(CapturedPcm.SampleRate * 280 / 1000 * 2); // 280 ms staging
            int futureFrames = 0;
            int lastSearchedFrames = 0;
            CaptureTiming lastFastTiming = default;
            var sw = Stopwatch.StartNew();

            void CollectFast(CapturedPcm pcm)
            {
                if (futureFrames > 0 && lastFastTiming.Generation != pcm.Timing.Generation)
                {
                    futureFrames = 0;
                    lastSearchedFrames = 0;
                }
                lastFastTiming = pcm.Timing;
                int copy = Math.Min(pcm.Frames, (futureBuf.Length / 2) - futureFrames);
                if (copy <= 0) return;
                if (pcm.Silent) futureBuf.AsSpan(futureFrames * 2, copy * 2).Clear();
                else pcm.Span[..(copy * 2)].CopyTo(futureBuf.AsSpan(futureFrames * 2));
                futureFrames += copy;
            }

            WaitHandle[] waits = [fast.BufferEvent, proc.BufferEvent, token.WaitHandle];
            Action<CapturedPcm> collect = CollectFast;
            const int MinSearchFrames = CapturedPcm.SampleRate * 45 / 1000;
            const int SearchStrideFrames = CapturedPcm.SampleRate / 100; // search at most once per 10 ms of new endpoint audio
            while (sw.ElapsedMilliseconds < 220 && !token.IsCancellationRequested && !fast.Invalidated)
            {
                fast.DrainShared(collect, allowNativeRate: false);
                proc.DrainShared(deliver);

                if (futureFrames >= MinSearchFrames && (lastSearchedFrames == 0 || futureFrames - lastSearchedFrames >= SearchStrideFrames))
                {
                    lastSearchedFrames = futureFrames;
                    if (bridge.TryFindTailInFutureBuffer(futureBuf, futureFrames, out int matchEnd))
                    {
                        if (fast.Invalidated || token.IsCancellationRequested || excludedEndpoints().Contains(fast.EndpointId))
                        {
                            failReason = fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.SinkConflict;
                            return null;
                        }
                        int remain = Math.Max(0, futureFrames - matchEnd);
                        bridge.QueuePacedUpgradeRemainder(
                            remain > 0 ? futureBuf.AsSpan(matchEnd * 2, remain * 2) : ReadOnlySpan<float>.Empty,
                            remain, lastFastTiming);
                        var accepted = fast;
                        fast = null;
                        return accepted;
                    }
                }
                int w = WaitHandle.WaitAny(waits, 15);
                if (w == 2) break;
            }
            failReason = fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.AlignmentFailed;
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            failReason = EndpointFallbackReason.ComError;
            return null;
        }
        finally
        {
            lock (openDone) abandoned = true;
            openedFast?.Dispose();
            fast?.Dispose();
            if (futureBuf != null) ArrayPool<float>.Shared.Return(futureBuf);
        }
    }

    internal static string? TryFindExclusiveEndpoint(Func<int, bool> isTargetProcess,
        HashSet<string> excludedEndpoints, string sessionSuffix) =>
        TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints, sessionSuffix, out _);

    internal static string? TryFindExclusiveEndpoint(Func<int, bool> isTargetProcess,
        HashSet<string> excludedEndpoints, string sessionSuffix, out EndpointFallbackReason reason)
    {
        reason = EndpointFallbackReason.None;
        try
        {
            using var endpoints = new Endpoints();
            string? candidate = null;
            int targetEndpointCount = 0;
            bool candidateContaminated = false;
            bool candidateSystemSound = false;
            bool incomplete = false;

            // Lightweight active walk: skips OpenPropertyStore and duplicate IMMDevice opens,
            // and fails closed if any endpoint or session fails to enumerate completely.
            bool walked = endpoints.ForEachActiveDevice(Flow.Render, (epId, dev) =>
            {
                bool targetHere = false;
                bool otherHere = false;
                bool systemSoundHere = false;
                try
                {
                    bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                    {
                        if (state != 1 || IsOwnLoopback(sessionPid, control, sessionSuffix)) return;
                        if (IsSystemSoundsSession(control) || sessionPid == 0)
                        {
                            otherHere = true;
                            systemSoundHere = true;
                            return;
                        }
                        if (sessionPid == (uint)Environment.ProcessId)
                        {
                            otherHere = true;
                            return;
                        }
                        if (sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                            targetHere = true;
                        else
                            otherHere = true;
                    });
                    if (!complete)
                    {
                        incomplete = true;
                        return false;
                    }
                }
                catch (COMException ex)
                {
                    AudioDiagnosticHook.Record("Audio.Capture.FindExclusiveEndpoint", ex);
                    if (IsEndpointAudioGraphUnavailable(dev, ex.HResult))
                        return true;
                    incomplete = true;
                    return false;
                }

                if (targetHere)
                {
                    targetEndpointCount++;
                    if (targetEndpointCount > 1) return false; // Target plays on multiple endpoints -> must use Process Loopback.
                    candidate = epId;
                    candidateContaminated = otherHere;
                    candidateSystemSound = systemSoundHere;
                }
                return true;
            });

            if (!walked || incomplete) { reason = EndpointFallbackReason.IncompleteEnumeration; return null; }
            if (targetEndpointCount > 1) { reason = EndpointFallbackReason.TargetMultiEndpoint; return null; }
            if (candidate == null) { reason = EndpointFallbackReason.TargetNotActive; return null; }
            if (candidateContaminated)
            {
                reason = candidateSystemSound ? EndpointFallbackReason.SystemSound : EndpointFallbackReason.ForeignSession;
                return null;
            }
            if (excludedEndpoints.Contains(candidate)) { reason = EndpointFallbackReason.SinkConflict; return null; }

            using var devCheck = endpoints.Open(candidate);
            if (SharedAudioBuffers.TryReadEnginePeriods(devCheck, out uint curP, out uint defP) &&
                curP < defP && SharedAudioBuffers.IsShortPeriodLoopbackKnownBroken(candidate))
            {
                reason = EndpointFallbackReason.ShortPeriodBroken;
                return null;
            }

            using var ac = Endpoints.Activate(devCheck, Endpoints.AudioClient);
            nint mix = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)ac.Slot(8))(ac.Handle, &mix);
                if (hr < 0 || mix == 0) { reason = EndpointFallbackReason.FormatUnsupported; return null; }
                if (!SharedAudioBuffers.TryDescribeMix((PcmFormat*)mix, allowSurround: true, out PcmFormat desc, out _))
                {
                    reason = EndpointFallbackReason.FormatUnsupported;
                    return null;
                }
                if (desc.Rate is < 8_000 or > 192_000) { reason = EndpointFallbackReason.FormatUnsupported; return null; }
                return candidate;
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch (COMException ex)
        {
            AudioDiagnosticHook.Record("Audio.Capture.InspectExclusiveEndpoint", ex);
            reason = EndpointFallbackReason.ComError;
            return null;
        }
    }

    internal static bool IsEndpointAudioGraphUnavailable(int hresult, Func<bool> isMixFormatUnavailable)
    {
        const int REGDB_E_CLASSNOTREG = unchecked((int)0x80040154);
        const int E_NOTIMPL = unchecked((int)0x80004001);
        const int ERROR_NOT_FOUND = unchecked((int)0x80070490);
        const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        const int AUDCLNT_E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000F);

        if (hresult is not (REGDB_E_CLASSNOTREG or E_NOTIMPL or ERROR_NOT_FOUND
            or AUDCLNT_E_DEVICE_INVALIDATED or AUDCLNT_E_ENDPOINT_CREATE_FAILED))
            return false;

        return isMixFormatUnavailable();
    }

    private static bool IsEndpointAudioGraphUnavailable(Com dev, int hresult) =>
        IsEndpointAudioGraphUnavailable(hresult, () =>
        {
            try
            {
                using var ac = Endpoints.Activate(dev, Endpoints.AudioClient);
                nint mix = 0;
                try
                {
                    int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)ac.Slot(8))(ac.Handle, &mix);
                    return hr < 0 || mix == 0;
                }
                finally { if (mix != 0) Marshal.FreeCoTaskMem(mix); }
            }
            catch (COMException)
            {
                return true;
            }
        });

    private static bool IsTargetActiveOn(string endpointId, Func<int, bool> isTargetProcess, string sessionSuffix)
    {
        try
        {
            using var endpoints = new Endpoints();
            using var dev = endpoints.Open(endpointId);
            bool active = false;
            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
            {
                if (state == 1 && !IsOwnLoopback(sessionPid, control, sessionSuffix) &&
                    !IsSystemSoundsSession(control) && sessionPid > 0 &&
                    sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                    active = true;
            });
            return complete && active;
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.TargetActiveCheck", ex); return false; }
    }

    private static bool IsSystemSoundsSession(Com control)
    {
        try
        {
            using var control2 = control.Query(Endpoints.SessionControl2);
            // Only S_FALSE positively identifies a non-system session. A failed query
            // must not make an unknown session eligible for the mixed fast path.
            return ((delegate* unmanaged[Stdcall]<nint, int>)control2.Slot(15))(control2.Handle) != 1;
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.SystemSoundsCheck", ex); return true; }
    }

    internal static bool IsOwnLoopback(uint pid, Com control, string sessionSuffix)
    {
        if (pid != (uint)Environment.ProcessId || string.IsNullOrEmpty(sessionSuffix)) return false;
        try
        {
            using var control2 = control.Query(Endpoints.SessionControl2);
            return Endpoints.SessionId(control2, instance: false).EndsWith(sessionSuffix, StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.OwnLoopbackCheck", ex); return false; }
    }
}
