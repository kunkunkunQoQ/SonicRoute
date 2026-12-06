using System;
using System.Threading;

namespace SonicRoute.Native.Audio;

internal static class ProcessLoopbackSupport
{
    internal const int MinimumBuild = 19041;
    internal const string UnavailableMessage = "Process loopback audio capture is unavailable on this Windows system.";
#if NETFRAMEWORK
    private static readonly bool MeetsMinimum = SonicRoute.Core.Compat.WindowsVersion.Build >= MinimumBuild;
#else
    private static readonly bool MeetsMinimum = OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumBuild);
#endif

    private const int Unverified = 0, Verified = 1, Unavailable = -1;
    private static int _include, _exclude;

    internal static event Action<bool>? AvailabilityChanged;

    private static ref int State(bool excludeProcessTree) => ref (excludeProcessTree ? ref _exclude : ref _include);

    // Eligibility permits an attempt. Only a packet read from IAudioCaptureClient verifies capture.
    internal static bool CanAttempt(bool excludeProcessTree = false) =>
        MeetsMinimum && Volatile.Read(ref State(excludeProcessTree)) != Unavailable;

    internal static void EnsureAvailable(bool excludeProcessTree)
    {
        if (!CanAttempt(excludeProcessTree)) throw new PlatformNotSupportedException(UnavailableMessage);
    }

    internal static bool IsUnsupported(Exception error) =>
        error is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException || IsUnsupported(error.HResult);

    internal static bool IsUnsupported(int hr) => unchecked((uint)hr) is
        0x80004001 or 0x80004002 or 0x80070032 or 0x80070078; // E_NOTIMPL, E_NOINTERFACE, NOT_SUPPORTED, CALL_NOT_IMPLEMENTED

    internal static bool IsFormatRejection(int hr) => unchecked((uint)hr) is 0x88890008 or 0x80070057;

    internal static PlatformNotSupportedException ReportUnavailable(Exception error, bool excludeProcessTree)
    {
        // Per-target errors, timeouts, missing packets and endpoint changes never get here.
        if (error is DllNotFoundException or EntryPointNotFoundException)
        {
            MarkUnavailable(false);
            MarkUnavailable(true);
        }
        else MarkUnavailable(excludeProcessTree);
        return new PlatformNotSupportedException(UnavailableMessage, error);
    }

    private static void MarkUnavailable(bool excludeProcessTree)
    {
        if (Interlocked.CompareExchange(ref State(excludeProcessTree), Unavailable, Unverified) == Unverified)
            Notify(excludeProcessTree);
    }

    internal static void ConfirmPcm(bool excludeProcessTree)
    {
        if (Interlocked.Exchange(ref State(excludeProcessTree), Verified) == Unavailable)
            Notify(excludeProcessTree); // An already-open capture proved a concurrent failure was transient.
    }

    private static void Notify(bool excludeProcessTree)
    {
        var changed = AvailabilityChanged;
        if (changed != null) ThreadPool.QueueUserWorkItem(_ => changed(excludeProcessTree));
    }

    internal static void FloatToPcm16(ReadOnlySpan<float> input, Span<short> output)
    {
        for (int i = 0; i < input.Length; i++)
        {
            float value = input[i];
            output[i] = float.IsNaN(value) ? (short)0 :
                (short)Math.Min(short.MaxValue, Math.Max(short.MinValue, Math.Round(value * 32768f)));
        }
    }
}
