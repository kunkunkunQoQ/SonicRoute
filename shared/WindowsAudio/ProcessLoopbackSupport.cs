using System;
using System.Threading;
#if !NETFRAMEWORK
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif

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
        int i = 0;
#if !NETFRAMEWORK
        if (Vector256.IsHardwareAccelerated && input.Length >= 8)
        {
            var scale = Vector256.Create(32768f);
            var min = Vector256.Create((float)short.MinValue);
            var max = Vector256.Create((float)short.MaxValue);
            var inf = Vector256.Create(float.PositiveInfinity);
            var zero = Vector256<float>.Zero;
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref short dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 8;
            for (; i <= limit; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var valid = Vector256.LessThan(Vector256.Abs(v), inf); // false for NaN and ±Infinity
                v = Vector256.ConditionalSelect(valid, v * scale, zero);
                v = Vector256.Min(max, Vector256.Max(min, Vector256.Round(v)));
                var ints = Vector256.ConvertToInt32(v);
                var packed = Vector128.Narrow(ints.GetLower(), ints.GetUpper());
                packed.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && input.Length >= 4)
        {
            var scale = Vector128.Create(32768f);
            var min = Vector128.Create((float)short.MinValue);
            var max = Vector128.Create((float)short.MaxValue);
            var inf = Vector128.Create(float.PositiveInfinity);
            var zero = Vector128<float>.Zero;
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref short dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 4;
            for (; i <= limit; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var valid = Vector128.LessThan(Vector128.Abs(v), inf);
                v = Vector128.ConditionalSelect(valid, v * scale, zero);
                v = Vector128.Min(max, Vector128.Max(min, Vector128.Round(v)));
                var ints = Vector128.ConvertToInt32(v);
                var packed = Vector128.Narrow(ints, Vector128<int>.Zero);
                Unsafe.WriteUnaligned(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref dstRef, i)), packed.AsUInt64().GetElement(0));
            }
        }
#endif
        for (; i < input.Length; i++)
        {
            float value = input[i];
            output[i] = float.IsFinite(value)
                ? (short)Math.Min(short.MaxValue, Math.Max(short.MinValue, Math.Round(value * 32768f)))
                : (short)0;
        }
    }
}
