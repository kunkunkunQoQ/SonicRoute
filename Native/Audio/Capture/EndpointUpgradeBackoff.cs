using System.Diagnostics;

namespace SonicRoute.Native.Audio;

// Debounced exponential backoff for ProcessCapture -> ExclusiveEndpointLoopback recovery.
// Avoids tight COM probing or flapping after transient notification sounds while allowing
// routes to upgrade back once the source endpoint becomes exclusive again.
internal struct EndpointUpgradeBackoff
{
    internal const int InitialDelayMs = 3_000;
    internal const int MaxDelayMs = 30_000;
    internal const int SinkChangeDebounceMs = 1_000;
    internal const int StableEndpointThresholdMs = 10_000;
    internal const int SilentSuspendThresholdMs = 2_000;

    internal int CurrentDelayMs { get; private set; }
    internal long NextProbeTicks { get; private set; }

    internal static long MsToTicks(long ms) =>
        ms <= 0 ? 0 : (long)Math.Ceiling(ms * (Stopwatch.Frequency / 1000.0));

    internal void ArmInitial(long nowTicks)
    {
        CurrentDelayMs = InitialDelayMs;
        NextProbeTicks = nowTicks + MsToTicks(InitialDelayMs);
    }

    internal void RecordEndpointFallback(long nowTicks, long endpointDurationMs, bool controlledFallback)
    {
        if (controlledFallback || endpointDurationMs >= StableEndpointThresholdMs)
        {
            ArmInitial(nowTicks);
            return;
        }
        // Short-lived endpoint runs indicate flapping; escalate instead of resetting.
        RecordProbeFailure(nowTicks);
    }

    internal void RecordProbeFailure(long nowTicks)
    {
        CurrentDelayMs = CurrentDelayMs <= 0
            ? InitialDelayMs
            : Math.Min(MaxDelayMs, CurrentDelayMs * 2);
        NextProbeTicks = nowTicks + MsToTicks(CurrentDelayMs);
    }

    internal void NotifySinksChanged(long nowTicks)
    {
        CurrentDelayMs = InitialDelayMs;
        NextProbeTicks = nowTicks + MsToTicks(SinkChangeDebounceMs);
    }

    internal void NotifyTopologyChanged(long nowTicks) => NotifySinksChanged(nowTicks);

    internal void NotifyAudioResumed(long nowTicks)
    {
        CurrentDelayMs = CurrentDelayMs <= 0 ? InitialDelayMs : Math.Min(CurrentDelayMs, InitialDelayMs);
        NextProbeTicks = nowTicks + MsToTicks(CurrentDelayMs);
    }

    internal static bool IsSuspendedForSilence(long nowTicks, long lastNonSilentTicks, long enteredProcessTicks)
    {
        long reference = lastNonSilentTicks != 0 ? lastNonSilentTicks : enteredProcessTicks;
        return reference != 0 && nowTicks - reference >= MsToTicks(SilentSuspendThresholdMs);
    }

    internal readonly bool IsDue(long nowTicks) =>
        NextProbeTicks != 0 && nowTicks >= NextProbeTicks;

    internal readonly int RemainingWaitMs(long nowTicks)
    {
        if (NextProbeTicks == 0) return InitialDelayMs;
        long remainingTicks = NextProbeTicks - nowTicks;
        if (remainingTicks <= 0) return 0;
        long ms = (long)Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency);
        return (int)Math.Clamp(ms, 50, MaxDelayMs);
    }
}
