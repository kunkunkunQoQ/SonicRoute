using System.Diagnostics;
using System.Text.Json;
using SonicRoute;
using SonicRoute.Core;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private static void CheckCaptureIsolation()
    {
        CheckDefaultIsolationConfig();
        CheckMirrorLockSafetyAndRuntimeToggle();
        CheckDisposeQueue();
        CheckBoundedParallelOpener();
        CheckSurroundDownmix();
        CheckTimelineBridgeBoundaries();
        CheckUpgradeBackoffPolicy();
    }

    private static void CheckDefaultIsolationConfig()
    {
        var config = new AppConfig();
        Check(!config.ExperimentalEndpointLoopback,
            "Endpoint Loopback is disabled by the default AppConfig");
        Check(!LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled,
            "mirror runtime defaults to StrictProcessIsolation before opt-in");
        Check(AppAudioCapture.SelectIsolationMode(config.ExperimentalMode && config.ExperimentalEndpointLoopback) ==
            CaptureIsolationMode.StrictProcessIsolation,
            "disabled ExperimentalMode keeps Endpoint Loopback inactive");
        config.ExperimentalEndpointLoopback = true;
        Check(AppAudioCapture.SelectIsolationMode(config.ExperimentalMode && config.ExperimentalEndpointLoopback) ==
            CaptureIsolationMode.StrictProcessIsolation,
            "ExperimentalEndpointLoopback requires ExperimentalMode to activate");
        config.ExperimentalMode = true;
        Check(AppAudioCapture.SelectIsolationMode(config.ExperimentalMode && config.ExperimentalEndpointLoopback) ==
            CaptureIsolationMode.AllowEndpointMixedCapture,
            "ExperimentalMode plus ExperimentalEndpointLoopback activates AllowEndpointMixedCapture");
        Check((int)CaptureIsolationMode.StrictProcessIsolation == 0 &&
            (int)CaptureIsolationMode.AllowEndpointMixedCapture == 1,
            "capture isolation enum keeps strict as the zero-cost default and endpoint as opt-in");
        Check(AppAudioCapture.SelectIsolationMode(false) == CaptureIsolationMode.StrictProcessIsolation &&
            AppAudioCapture.SelectIsolationMode(true) == CaptureIsolationMode.AllowEndpointMixedCapture,
            "capture mode selection passes the configured opt-in without changing the strict default");

        using var legacyJson = JsonDocument.Parse("{\"Language\":\"en-US\"}");
        var legacy = ConfigService.ReadTransferConfig(legacyJson.RootElement);
        Check(!legacy.ExperimentalEndpointLoopback,
            "legacy configuration omitting ExperimentalEndpointLoopback stays strictly isolated");

        string priorLang = L10n.CurrentLanguage;
        try
        {
            foreach (var lang in L10n.SupportedLanguages)
            {
                L10n.Instance.SetLanguage(lang.Code);
                string title = L10n.T("St.EndpointLoopback");
                string hint = L10n.T("St.EndpointLoopbackHint");
                Check(!string.IsNullOrWhiteSpace(title) && title != "St.EndpointLoopback" &&
                    !string.IsNullOrWhiteSpace(hint) && hint != "St.EndpointLoopbackHint",
                    $"{lang.Code} provides Endpoint Loopback label and hint");
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(priorLang)) L10n.Instance.SetLanguage(priorLang);
        }
    }

    private static void CheckMirrorLockSafetyAndRuntimeToggle()
    {
        int sinkChanges = 0, fallbacks = 0, upgrades = 0;
        bool gateHeldDuringNotify = false;
        bool gateContendedDuringNotify = false;
        bool gateHeldDuringControl = false;

        var route = new LocalAppOutputMirrors.RouteIsolationTestHandle();

        static bool IsGateBusyOnAnotherThread() => Task.Run(() =>
        {
            if (!Monitor.TryEnter(CaptureForwardGainPreferences.Gate, 0)) return true;
            Monitor.Exit(CaptureForwardGainPreferences.Gate);
            return false;
        }).GetAwaiter().GetResult();

        route.Controller.Attach(
            onSinksChanged: () =>
            {
                sinkChanges++;
                if (Monitor.IsEntered(CaptureForwardGainPreferences.Gate)) gateHeldDuringNotify = true;
                if (IsGateBusyOnAnotherThread()) gateContendedDuringNotify = true;
            },
            onRequestFallback: () =>
            {
                fallbacks++;
                if (Monitor.IsEntered(CaptureForwardGainPreferences.Gate)) gateHeldDuringControl = true;
            },
            onRequestUpgrade: () =>
            {
                upgrades++;
                if (Monitor.IsEntered(CaptureForwardGainPreferences.Gate)) gateHeldDuringControl = true;
            });

        try
        {
            // Initialize runtime state cleanly to false before testing transitions.
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(false);
            Check(!LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled && fallbacks == 0 && upgrades == 0,
                "initializing strict mode on an unregistered route emits no spurious control signals");

            // 1. OfferFirst path must notify outside CaptureForwardGainPreferences.Gate.
            bool offered = route.OfferFirst("test-sink-a", "test:offer-app");
            Check(offered && sinkChanges == 1 && !gateHeldDuringNotify && !gateContendedDuringNotify,
                "OfferFirst publishes pending sink and calls NotifySinksChanged outside GainPreferences.Gate");

            // Runtime toggle while route is in pre-commit opening state also notifies cleanly outside the lock.
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(true);
            Check(LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled && upgrades == 1 && fallbacks == 0 && !gateHeldDuringControl,
                "enabling opt-in notifies an opening route to upgrade outside GainPreferences.Gate");
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(false);
            Check(!LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled && fallbacks == 1 && upgrades == 1 && !gateHeldDuringControl,
                "disabling opt-in notifies an opening route to fall back outside GainPreferences.Gate");

            // 2. RevokeFirst path must notify outside CaptureForwardGainPreferences.Gate.
            route.RevokeFirst();
            Check(sinkChanges == 2 && route.DeliveryCount == 0 && !gateHeldDuringNotify && !gateContendedDuringNotify,
                "RevokeFirst clears pending delivery and calls NotifySinksChanged outside GainPreferences.Gate");

            // 3. PublishSinks path must notify outside CaptureForwardGainPreferences.Gate.
            route.PublishSink("test-sink-b", register: true);
            Check(sinkChanges == 3 && route.DeliveryCount == 1 && !gateHeldDuringNotify && !gateContendedDuringNotify,
                "PublishSinks registers active route and calls NotifySinksChanged outside GainPreferences.Gate");

            // 4. Runtime toggle on active registered route: ON -> upgrade, repeated ON -> no-op, OFF -> fallback.
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(true);
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(true);
            Check(upgrades == 2 && fallbacks == 1 && LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled,
                "enabling opt-in triggers RequestUpgradeToEndpoint once on active route");

            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(false);
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(false);
            Check(fallbacks == 2 && upgrades == 2 && !LocalAppOutputMirrors.ExperimentalEndpointLoopbackEnabled,
                "disabling opt-in triggers RequestFallbackToProcess once on active route");

            // 5. Capture telemetry flows into MirrorStatus (AOT JSON) and AudioDiagnostics summary.
            route.Controller.SetTelemetryReader(static () => new CaptureTelemetrySnapshot(
                CaptureActivePath.EndpointLoopback, EndpointFallbackReason.None,
                "ep-native-44k", 44_100, NativeRatePassthrough: true,
                EndpointSwitches: 2, AlignedHandoffs: 3, SilentHandoffs: 1,
                UnalignedFallbacks: 0, PacedOverflowEvents: 0, PacedOverflowFrames: 0));
            var status = LocalAppOutputMirrors.Status(Environment.ProcessId);
            string statusJson = JsonSerializer.Serialize(status, RoutingJson.Default.MirrorStatus);
            string runtimeSummary = AudioDiagnostics.FormatRuntimeSummary();
            Check(status.CapturePath == "EndpointLoopback" && status.FallbackReason == "None" &&
                status.SourceSampleRate == 44_100 && status.NativeRatePassthrough == true &&
                status.EndpointSwitches == 2 && status.AlignedHandoffs == 3 &&
                statusJson.Contains("\"CapturePath\":\"EndpointLoopback\"", StringComparison.Ordinal) &&
                runtimeSummary.Contains("path=EndpointLoopback", StringComparison.Ordinal) &&
                runtimeSummary.Contains("44100Hz (native-passthrough)", StringComparison.Ordinal),
                "capture telemetry surfaces in MirrorStatus AOT JSON and AudioDiagnostics runtime summary");
        }
        finally
        {
            route.Controller.SetTelemetryReader(null);
            route.Dispose();
            LocalAppOutputMirrors.ApplyCaptureIsolationSetting(false);
        }
    }

    private static void CheckDisposeQueue()
    {
        // Unused queue creates zero background threads.
        using (var unused = new CaptureDisposeQueue())
        {
            Check(unused.WorkerThreadsCreated == 0 && !unused.WorkerAlive,
                "idle CaptureDisposeQueue allocates zero worker threads");
        }

        // High-frequency burst uses exactly one controlled worker thread and exits cleanly on Dispose.
        int disposed = 0;
        CaptureDisposeQueue burstQueue;
        using (burstQueue = new CaptureDisposeQueue())
        {
            using var completed = new ManualResetEventSlim();
            for (int i = 0; i < 128; i++)
                burstQueue.Enqueue(new CallbackDisposable(() =>
                {
                    if (Interlocked.Increment(ref disposed) == 128) completed.Set();
                }));
            Check(completed.Wait(TimeSpan.FromSeconds(3)),
                "CaptureDisposeQueue drains a 128-item handoff burst");
            Check(burstQueue.WorkerThreadsCreated == 1,
                "high-frequency DeferDispose burst creates exactly one worker thread");
        }
        Check(disposed == 128 && !burstQueue.WorkerAlive,
            "CaptureDisposeQueue completes all disposals with zero residual threads after stop");

        // Bounded queue sheds overflow inline and bounds Dispose() even when one COM Release stalls.
        using var blockerStarted = new ManualResetEventSlim();
        using var releaseBlocker = new ManualResetEventSlim();
        int overflowDone = 0;
        var bounded = new CaptureDisposeQueue(maxQueued: 2, joinTimeoutMs: 60);
        bounded.Enqueue(new CallbackDisposable(() =>
        {
            blockerStarted.Set();
            releaseBlocker.Wait(TimeSpan.FromSeconds(3));
            Interlocked.Increment(ref overflowDone);
        }));
        Check(blockerStarted.Wait(TimeSpan.FromSeconds(2)),
            "bounded dispose worker starts processing first item");
        for (int i = 0; i < 6; i++)
            bounded.Enqueue(new CallbackDisposable(() => Interlocked.Increment(ref overflowDone)));
        Check(bounded.InlineOverflowDisposals == 4 && bounded.WorkerThreadsCreated == 1,
            "bounded CaptureDisposeQueue disposes items above capacity inline without extra threads");

        var sw = Stopwatch.StartNew();
        bounded.Dispose();
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 500 && Volatile.Read(ref overflowDone) >= 6,
            "CaptureDisposeQueue bounds shutdown wait and drains remaining unstarted items");
        releaseBlocker.Set();
        SpinWait.SpinUntil(() => !bounded.WorkerAlive, TimeSpan.FromSeconds(2));
        Check(!bounded.WorkerAlive && Volatile.Read(ref overflowDone) == 7,
            "stalled dispose worker exits cleanly once released without double-disposing");
    }

    private static void CheckBoundedParallelOpener()
    {
        var opener = new BoundedParallelOpener();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Check(opener.TryStart(() =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(3));
        }), "BoundedParallelOpener accepts initial MTA activation");
        Check(started.Wait(TimeSpan.FromSeconds(2)) && opener.IsBusy,
            "BoundedParallelOpener reports busy while activation is in flight");
        Check(!opener.TryStart(() => { }) && opener.RejectedOverlaps == 1,
            "BoundedParallelOpener rejects overlapping handoff activation instead of piling threads");
        release.Set();
        SpinWait.SpinUntil(() => !opener.IsBusy, TimeSpan.FromSeconds(2));
        using var secondDone = new ManualResetEventSlim();
        Check(opener.TryStart(() => secondDone.Set()) && secondDone.Wait(TimeSpan.FromSeconds(2)),
            "BoundedParallelOpener accepts new activation once prior attempt completes");
    }

    private static void CheckSurroundDownmix()
    {
        // 5.1 center-only dialogue must fold equally into L/R at -3 dB (~0.7071).
        float[] src51 = [0f, 0f, 0.5f, 0.9f, 0f, 0f]; // FL, FR, FC, LFE, BL, BR
        float[] dst = new float[2];
        AppAudioCapture.DownmixSurroundFloatToStereo(src51, 6, 0x3F, dst);
        float expectedCenter = 0.5f * 0.70710678f;
        Check(MathF.Abs(dst[0] - expectedCenter) < 1e-4f && MathF.Abs(dst[1] - expectedCenter) < 1e-4f,
            "5.1 ITU-R BS.775 downmix preserves center dialogue into both L and R");

        // 7.1 Home Theater (0x63F): FL+FC+BL+SL hot mix must soft-limit below 1.0 and sanitize NaN/Inf.
        float[] src71 = [0.9f, 0.2f, 0.9f, 0.5f, 0.9f, float.NaN, 0.9f, float.PositiveInfinity];
        AppAudioCapture.DownmixSurroundFloatToStereo(src71, 8, 0x63F, dst);
        Check(float.IsFinite(dst[0]) && dst[0] > 0.75f && dst[0] < 1.0f &&
            float.IsFinite(dst[1]) && dst[1] > 0.75f && dst[1] < 1.0f,
            "7.1 (0x63F) downmix combines all rear/side/center channels with soft limiting and NaN sanitization");

        // 7.1 Wide (0xFF): FLC/FRC fold into left and right independently.
        float[] src71Wide = [0f, 0f, 0f, 0f, 0f, 0f, 0.4f, -0.3f];
        AppAudioCapture.DownmixSurroundFloatToStereo(src71Wide, 8, 0xFF, dst);
        Check(MathF.Abs(dst[0] - 0.4f * 0.70710678f) < 1e-4f && MathF.Abs(dst[1] - (-0.3f * 0.70710678f)) < 1e-4f,
            "7.1 Wide (0xFF) downmix preserves FLC and FRC channels");
    }

    private static void CheckTimelineBridgeBoundaries()
    {
        // 0. Steady-state zero-copy passthrough (both 48 kHz and native non-48 kHz passthrough).
        using (var zeroCopyBridge = new CaptureTimelineBridge())
        {
            var pool = new CapturedPcmPool();
            var t48 = new CaptureTiming(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp(), 5, 1, 1.0);
            var pkt48 = pool.Rent(480, t48, silent: false);
            CapturedPcm? delivered48 = null;
            try
            {
                pkt48.Samples.AsSpan(0, 480 * 2).Fill(0.2f);
                zeroCopyBridge.Emit(pkt48, p => delivered48 = p);
                Check(ReferenceEquals(delivered48, pkt48) && zeroCopyBridge.SteadyStateZeroCopyPackets == 1 &&
                    delivered48!.Timing.Generation != 5 && delivered48.Timing.Sequence == 1,
                    "CaptureTimelineBridge passes 48 kHz steady-state packets zero-copy with unified timing");
            }
            finally { pkt48.Release(); }

            long gen48 = delivered48!.Timing.Generation;
            var pkt44 = pool.Rent(441, t48 with { Sequence = 2 }, silent: false, sampleRate: 44_100);
            CapturedPcm? delivered44 = null;
            try
            {
                pkt44.Samples.AsSpan(0, 441 * 2).Fill(0.3f);
                zeroCopyBridge.Emit(pkt44, p => delivered44 = p);
                Check(ReferenceEquals(delivered44, pkt44) && delivered44!.SampleRateHz == 44_100 &&
                    delivered44.Timing.Generation != gen48 && zeroCopyBridge.SteadyStateZeroCopyPackets == 2,
                    "CaptureTimelineBridge supports native non-48 kHz zero-copy passthrough with clean epoch bump");
            }
            finally { pkt44.Release(); }
        }
        // 1. Silent history branch in TryFindTailInFutureBuffer must NOT miscount AlignedHandoffs.
        using (var silentBridge = new CaptureTimelineBridge())
        {
            var pool = new CapturedPcmPool();
            var timing = new CaptureTiming(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp(), 1, 1, 1.0);
            var silentPkt = pool.Rent(960, timing, silent: true);
            try
            {
                silentPkt.Samples.AsSpan(0, 960 * 2).Clear();
                silentBridge.Emit(silentPkt, _ => { });
            }
            finally { silentPkt.Release(); }

            const int leadingSilence = 240;
            const int totalFuture = 960;
            float[] future = new float[totalFuture * 2];
            for (int i = leadingSilence; i < totalFuture; i++)
            {
                float s = MathF.Sin(i * 0.13f) * 0.25f;
                future[i * 2] = s;
                future[i * 2 + 1] = s;
            }
            bool matched = silentBridge.TryFindTailInFutureBuffer(future, totalFuture, out int resumePos);
            Check(matched && resumePos == leadingSilence &&
                silentBridge.SilentHandoffs == 1 && silentBridge.SkippedSilentFrames == leadingSilence &&
                silentBridge.AlignedHandoffs == 0 && silentBridge.SkippedDuplicateFrames == 0,
                "TryFindTailInFutureBuffer records silent-history skips separately from AlignedHandoffs");
        }

        // 2. Active history correlation branch increments AlignedHandoffs and locates exact tail.
        using (var activeBridge = new CaptureTimelineBridge())
        {
            var pool = new CapturedPcmPool();
            const int histFrames = 960;
            float[] signal = new float[2400 * 2];
            uint lfsr = 0xACE1u;
            for (int i = 0; i < 2400; i++)
            {
                lfsr = (lfsr >> 1) ^ (uint)(-(int)(lfsr & 1u) & 0xB400u);
                float sample = ((lfsr & 0xFF) / 128f - 1f) * 0.35f;
                signal[i * 2] = sample;
                signal[i * 2 + 1] = sample;
            }
            var timing = new CaptureTiming(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp(), 10, 1, 1.0);
            var activePkt = pool.Rent(histFrames, timing, silent: false);
            try
            {
                signal.AsSpan(0, histFrames * 2).CopyTo(activePkt.Samples);
                activeBridge.Emit(activePkt, _ => { });
            }
            finally { activePkt.Release(); }

            // Future buffer starts at an odd non-multiple-of-4 offset (203) to prove exact pruning never misses wideband peaks.
            const int futureOffset = 203;
            const int futureLen = 1400;
            bool correlated = activeBridge.TryFindTailInFutureBuffer(
                signal.AsSpan(futureOffset * 2, futureLen * 2), futureLen, out int resumePos);
            int expectedResume = histFrames - futureOffset;
            Check(correlated && resumePos == expectedResume &&
                activeBridge.AlignedHandoffs == 1 && activeBridge.SkippedDuplicateFrames == expectedResume &&
                activeBridge.SilentHandoffs == 0,
                "TryFindTailInFutureBuffer correlates wideband LFSR tail at odd offset with exact Cauchy-Schwarz pruning");
        }

        // 2b. Out-of-phase stereo (L == -R, so MonoSum == 0) must still correlate via side-channel fallback.
        using (var antiPhaseBridge = new CaptureTimelineBridge())
        {
            var pool = new CapturedPcmPool();
            const int histFrames = 960;
            float[] antiSignal = new float[2400 * 2];
            uint lfsr = 0x5D31u;
            for (int i = 0; i < 2400; i++)
            {
                lfsr = (lfsr >> 1) ^ (uint)(-(int)(lfsr & 1u) & 0xB400u);
                float sample = ((lfsr & 0xFF) / 128f - 1f) * 0.4f;
                antiSignal[i * 2] = sample;
                antiSignal[i * 2 + 1] = -sample;
            }
            var timing = new CaptureTiming(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp(), 15, 1, 1.0);
            var antiPkt = pool.Rent(histFrames, timing, silent: false);
            try
            {
                antiSignal.AsSpan(0, histFrames * 2).CopyTo(antiPkt.Samples);
                antiPhaseBridge.Emit(antiPkt, _ => { });
            }
            finally { antiPkt.Release(); }

            const int antiOffset = 175;
            const int antiLen = 1400;
            bool antiMatched = antiPhaseBridge.TryFindTailInFutureBuffer(
                antiSignal.AsSpan(antiOffset * 2, antiLen * 2), antiLen, out int antiResume);
            Check(antiMatched && antiResume == histFrames - antiOffset &&
                antiPhaseBridge.AlignedHandoffs == 1 && antiPhaseBridge.SilentHandoffs == 0,
                "TryFindTailInFutureBuffer correlates anti-phase stereo (L == -R) accurately");
        }

        // 2c. EmitWithPacedDrain compensates SampleTime for queued lead and trims ultra-quiet gaps.
        using (var pacedTimingBridge = new CaptureTimelineBridge())
        {
            var pool = new CapturedPcmPool();
            long now = Stopwatch.GetTimestamp();
            var baseTiming = new CaptureTiming(now, now, 33, 1, 1.0);
            float[] queuedActive = new float[1440 * 2];
            Array.Fill(queuedActive, 0.2f);
            pacedTimingBridge.QueuePacedUpgradeRemainder(queuedActive, 1440, baseTiming);
            var nextPkt = pool.Rent(480, baseTiming with { Sequence = 2 }, silent: false);
            long emittedSampleTime = 0;
            try
            {
                nextPkt.Samples.AsSpan(0, 480 * 2).Fill(0.2f);
                pacedTimingBridge.Emit(nextPkt, p => emittedSampleTime = p.Timing.SampleTime);
            }
            finally { nextPkt.Release(); }
            long expectedLeadTicks = 1440L * Stopwatch.Frequency / CapturedPcm.SampleRate;
            Check(now - emittedSampleTime >= expectedLeadTicks - Stopwatch.Frequency / 2000 &&
                now - emittedSampleTime <= expectedLeadTicks + Stopwatch.Frequency / 2000,
                "EmitWithPacedDrain shifts SampleTime back by queued lead for accurate multi-sink sync");

            // Ultra-quiet gap (-66 dBFS = 0.0005f, above 6.5e-5 digital silence) trims without overflow.
            float[] quietPlusActive = new float[1440 * 2];
            Array.Fill(quietPlusActive, 0.0005f, 0, 960 * 2);
            Array.Fill(quietPlusActive, 0.3f, 960 * 2, 480 * 2);
            pacedTimingBridge.QueuePacedUpgradeRemainder(quietPlusActive, 1440, baseTiming with { Generation = 34, Sequence = 1 });
            var tailPkt = pool.Rent(480, baseTiming with { Generation = 34, Sequence = 2 }, silent: false);
            float firstActiveSample = 0;
            try
            {
                tailPkt.Samples.AsSpan(0, 480 * 2).Fill(0.3f);
                pacedTimingBridge.Emit(tailPkt, p => firstActiveSample = p.Span[100 * 2]);
            }
            finally { tailPkt.Release(); }
            Check(firstActiveSample > 0.2f && pacedTimingBridge.PacedOverflowEvents == 0,
                "EmitWithPacedDrain trims sustained -60 dBFS quiet gaps smoothly without overflow");
        }

        // 3. EmitWithPacedDrain overflow boundary compacts buffer, keeps newest audio, counts & logs.
        int diagnosticCount = 0;
        string? diagnosticCategory = null;
        AudioDiagnosticHook.Attach((category, _) =>
        {
            if (category == "Audio.CaptureTimeline.PacedOverflow")
            {
                diagnosticCategory = category;
                Interlocked.Increment(ref diagnosticCount);
            }
        });
        try
        {
            using var overflowBridge = new CaptureTimelineBridge();
            var pool = new CapturedPcmPool();
            var baseTiming = new CaptureTiming(Stopwatch.GetTimestamp(), Stopwatch.GetTimestamp(), 77, 1, 1.0);

            // Seed history with a non-silent packet so overflow crossfade path is also exercised.
            var seedPkt = pool.Rent(480, baseTiming, silent: false);
            try
            {
                seedPkt.Samples.AsSpan(0, 480 * 2).Fill(0.1f);
                overflowBridge.Emit(seedPkt, _ => { });
            }
            finally { seedPkt.Release(); }

            // Queue remainder and trigger an exact 416-frame overflow above the rented paced capacity.
            const int queuedFrames = 14_000;
            float[] queued = new float[queuedFrames * 2];
            for (int i = 0; i < queuedFrames; i++)
            {
                queued[i * 2] = 0.25f;
                queued[i * 2 + 1] = 0.25f;
            }
            overflowBridge.QueuePacedUpgradeRemainder(queued, queuedFrames, baseTiming);
            int pacedCap = overflowBridge.PacedCapacityFrames;
            const int expectedOverflow = 416;
            int incomingFrames = (pacedCap - queuedFrames) + expectedOverflow;
            var incoming = pool.Rent(incomingFrames, baseTiming with { Sequence = 2 }, silent: false);
            int emittedFrames = 0;
            try
            {
                incoming.Samples.AsSpan(0, incomingFrames * 2).Fill(0.75f);
                overflowBridge.Emit(incoming, pcm => emittedFrames += pcm.Frames);
            }
            finally { incoming.Release(); }

            Check(overflowBridge.PacedOverflowEvents == 1 && overflowBridge.PacedOverflowFrames == expectedOverflow &&
                emittedFrames == incomingFrames &&
                diagnosticCategory == "Audio.CaptureTimeline.PacedOverflow" && diagnosticCount == 1,
                "EmitWithPacedDrain sheds oldest lead on overflow, compacts cleanly, counts and logs once");
        }
        finally
        {
            AudioDiagnosticHook.Attach(null);
        }
    }

    private static void CheckUpgradeBackoffPolicy()
    {
        EndpointUpgradeBackoff backoff = default;
        long t0 = 10_000_000;
        backoff.ArmInitial(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.InitialDelayMs &&
            !backoff.IsDue(t0) &&
            backoff.IsDue(t0 + EndpointUpgradeBackoff.MsToTicks(EndpointUpgradeBackoff.InitialDelayMs)),
            "upgrade backoff starts with 3s initial cooldown");

        // Consecutive probe failures double up to 30s cap: 3s -> 6s -> 12s -> 24s -> 30s -> 30s.
        backoff.RecordProbeFailure(t0);
        Check(backoff.CurrentDelayMs == 6_000, "first probe failure backs off to 6s");
        backoff.RecordProbeFailure(t0);
        Check(backoff.CurrentDelayMs == 12_000, "second probe failure backs off to 12s");
        backoff.RecordProbeFailure(t0);
        Check(backoff.CurrentDelayMs == 24_000, "third probe failure backs off to 24s");
        backoff.RecordProbeFailure(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.MaxDelayMs, "fourth probe failure caps at 30s");
        backoff.RecordProbeFailure(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.MaxDelayMs, "further failures remain capped at 30s");

        // Stable endpoint fallback (>= 10s) resets delay back to 3s.
        backoff.RecordEndpointFallback(t0, EndpointUpgradeBackoff.StableEndpointThresholdMs, controlledFallback: false);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.InitialDelayMs,
            "fallback after a stable endpoint run resets cooldown to 3s");

        // Rapid flap fallback (< 10s) escalates backoff instead of resetting.
        backoff.RecordEndpointFallback(t0, 1_500, controlledFallback: false);
        Check(backoff.CurrentDelayMs == 6_000,
            "rapid endpoint invalidation escalates backoff to prevent flapping");

        // Sink/topology change resets backoff to initial and schedules 1s debounce.
        backoff.NotifySinksChanged(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.InitialDelayMs &&
            !backoff.IsDue(t0 + EndpointUpgradeBackoff.MsToTicks(EndpointUpgradeBackoff.SinkChangeDebounceMs - 50)) &&
            backoff.IsDue(t0 + EndpointUpgradeBackoff.MsToTicks(EndpointUpgradeBackoff.SinkChangeDebounceMs)),
            "sink change resets backoff with 1s debounce");

        backoff.RecordProbeFailure(t0);
        backoff.NotifyTopologyChanged(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.InitialDelayMs &&
            backoff.IsDue(t0 + EndpointUpgradeBackoff.MsToTicks(EndpointUpgradeBackoff.SinkChangeDebounceMs)),
            "topology change resets backoff with 1s debounce");

        // Sustained silence (>= 2s) suspends periodic probing; audio resume restores cooldown.
        long twoSecTicks = EndpointUpgradeBackoff.MsToTicks(EndpointUpgradeBackoff.SilentSuspendThresholdMs);
        Check(!EndpointUpgradeBackoff.IsSuspendedForSilence(t0 + twoSecTicks / 2, t0, t0) &&
            EndpointUpgradeBackoff.IsSuspendedForSilence(t0 + twoSecTicks, t0, t0),
            "upgrade probing suspends after 2s of continuous target silence");
        backoff.RecordProbeFailure(t0); // 6s
        backoff.RecordProbeFailure(t0); // 12s
        backoff.NotifyAudioResumed(t0);
        Check(backoff.CurrentDelayMs == EndpointUpgradeBackoff.InitialDelayMs,
            "resuming non-silent audio restores initial upgrade cooldown");

        // Unplayable sibling endpoint detection: skips only when BOTH known graph-unavailable HRESULT and GetMixFormat fails.
        const int REGDB_E_CLASSNOTREG = unchecked((int)0x80040154);
        const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        const int E_ACCESSDENIED = unchecked((int)0x80070005);
        Check(AppAudioCapture.IsEndpointAudioGraphUnavailable(REGDB_E_CLASSNOTREG, () => true) &&
            AppAudioCapture.IsEndpointAudioGraphUnavailable(AUDCLNT_E_DEVICE_INVALIDATED, () => true),
            "broken sibling endpoint with graph-unavailable HRESULT and unreadable mix format is safely skippable");
        Check(!AppAudioCapture.IsEndpointAudioGraphUnavailable(REGDB_E_CLASSNOTREG, () => false),
            "endpoint with valid mix format still fails closed even on REGDB_E_CLASSNOTREG");
        bool probedUnexpectedHr = false;
        Check(!AppAudioCapture.IsEndpointAudioGraphUnavailable(E_ACCESSDENIED, () => { probedUnexpectedHr = true; return true; }) &&
            !probedUnexpectedHr,
            "unexpected/access-denied HRESULT always fails closed without skipping");
    }

    private sealed class CallbackDisposable(Action callback) : IDisposable
    {
        public void Dispose() => callback();
    }
}
