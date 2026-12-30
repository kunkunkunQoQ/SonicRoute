namespace SonicRoute.Native.Audio;

internal enum CaptureIsolationMode
{
    // Production default for per-app mirroring: strictly uses Windows VAD\Process_Loopback
    // (PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE). Async COM session notifications
    // cannot guarantee zero-leakage per-app isolation against foreign apps, system sounds,
    // cross-process brokers, or virtual routing chains.
    StrictProcessIsolation = 0,

    // Opt-in ONLY for scenarios that explicitly permit endpoint-level mixed capture.
    // Uses event-driven native WASAPI endpoint loopback (~20 ms) with hardened guards and
    // sample-aligned unified-timeline handoff to/from Process Loopback.
    AllowEndpointMixedCapture = 1
}

internal enum CaptureActivePath : byte
{
    StrictProcess = 0,
    EndpointLoopback = 1,
    ProcessFallback = 2
}

internal enum EndpointFallbackReason : byte
{
    None = 0,
    ConfigDisabled = 1,
    TargetNotActive = 2,
    ForeignSession = 3,
    SystemSound = 4,
    TargetMultiEndpoint = 5,
    SinkConflict = 6,
    ShortPeriodBroken = 7,
    FormatUnsupported = 8,
    IncompleteEnumeration = 9,
    TopologyChanged = 10,
    StartupSilentTimeout = 11,
    AlignmentFailed = 12,
    ComError = 13
}

internal readonly record struct CaptureTelemetrySnapshot(
    CaptureActivePath ActivePath,
    EndpointFallbackReason LastFallbackReason,
    string? SourceEndpointId,
    int SourceSampleRate,
    bool NativeRatePassthrough,
    long EndpointSwitches,
    long AlignedHandoffs,
    long SilentHandoffs,
    long UnalignedFallbacks,
    long PacedOverflowEvents,
    long PacedOverflowFrames);

internal sealed class AppCaptureController
{
    private Action? _onSinksChanged;
    private Action? _onRequestFallback;
    private Action? _onRequestUpgrade;
    private Func<CaptureTelemetrySnapshot>? _readTelemetry;
    internal void Attach(Action? onSinksChanged, Action? onRequestFallback = null, Action? onRequestUpgrade = null)
    {
        Volatile.Write(ref _onSinksChanged, onSinksChanged);
        Volatile.Write(ref _onRequestFallback, onRequestFallback);
        Volatile.Write(ref _onRequestUpgrade, onRequestUpgrade);
    }
    internal void SetTelemetryReader(Func<CaptureTelemetrySnapshot>? reader) =>
        Volatile.Write(ref _readTelemetry, reader);
    internal CaptureTelemetrySnapshot? ReadTelemetry() =>
        Volatile.Read(ref _readTelemetry)?.Invoke();
    internal void NotifySinksChanged() => Volatile.Read(ref _onSinksChanged)?.Invoke();
    internal void RequestFallbackToProcess() => Volatile.Read(ref _onRequestFallback)?.Invoke();
    internal void RequestUpgradeToEndpoint() => Volatile.Read(ref _onRequestUpgrade)?.Invoke();
}

internal readonly record struct CaptureStartInfo(bool EventDriven, bool ExclusiveEndpoint, string? EndpointId);
