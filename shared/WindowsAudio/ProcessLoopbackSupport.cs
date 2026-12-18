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

#if !NETFRAMEWORK
    internal const float SoftLimiterKnee = 0.75f;
    internal const float SoftLimiterHeadroom = 1f - SoftLimiterKnee;
    private const float SoftLimiterInvHeadroom = 1f / SoftLimiterHeadroom;

    // C^2-continuous zero-latency algebraic soft-knee limiter for >100% forwarding gain.
    // Linear below SoftLimiterKnee (-2.5 dBFS); smoothly compresses peaks toward +/-1.0 without hard clipping.
#if !NETFRAMEWORK
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
    internal static float SoftLimitSample(float x)
    {
        if (!float.IsFinite(x)) return float.IsNaN(x) ? 0f : (x > 0f ? 1f : -1f);
        float abs = MathF.Abs(x);
        if (abs <= SoftLimiterKnee) return x;
        float clamped = abs > 1e6f ? 1e6f : abs;
        float u = (clamped - SoftLimiterKnee) * SoftLimiterInvHeadroom;
        float limited = SoftLimiterKnee + SoftLimiterHeadroom * (u / MathF.Sqrt(1f + u * u));
        return x < 0f ? -limited : limited;
    }

#if !NETFRAMEWORK
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> SoftLimitVector256(Vector256<float> v)
    {
        var abs = Vector256.Abs(v);
        var knee = Vector256.Create(SoftLimiterKnee);
        if (Vector256.LessThanOrEqualAll(abs, knee)) return v;
        var zero = Vector256<float>.Zero;
        var one = Vector256.Create(1f);
        var negOne = Vector256.Create(-1f);
        var maxAbs = Vector256.Create(1e6f);
        var headroom = Vector256.Create(SoftLimiterHeadroom);
        var invHeadroom = Vector256.Create(SoftLimiterInvHeadroom);
        var clampedAbs = Vector256.Min(abs, maxAbs);
        var u = Vector256.Max(clampedAbs - knee, zero) * invHeadroom;
        var limitedAbs = knee + headroom * (u / Vector256.Sqrt(one + u * u));
        var outAbs = Vector256.ConditionalSelect(Vector256.GreaterThan(abs, knee), limitedAbs, abs);
        var signed = Vector256.ConditionalSelect(Vector256.LessThan(v, zero), -outAbs, outAbs);
        var isFinite = Vector256.LessThan(abs, Vector256.Create(float.PositiveInfinity));
        var isNotNaN = Vector256.Equals(v, v);
        var infFallback = Vector256.ConditionalSelect(isNotNaN,
            Vector256.ConditionalSelect(Vector256.LessThan(v, zero), negOne, one), zero);
        var result = Vector256.ConditionalSelect(isFinite, signed, infFallback);
        return Vector256.MinNative(one, Vector256.MaxNative(negOne, result));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<float> SoftLimitVector128(Vector128<float> v)
    {
        var abs = Vector128.Abs(v);
        var knee = Vector128.Create(SoftLimiterKnee);
        if (Vector128.LessThanOrEqualAll(abs, knee)) return v;
        var zero = Vector128<float>.Zero;
        var one = Vector128.Create(1f);
        var negOne = Vector128.Create(-1f);
        var maxAbs = Vector128.Create(1e6f);
        var headroom = Vector128.Create(SoftLimiterHeadroom);
        var invHeadroom = Vector128.Create(SoftLimiterInvHeadroom);
        var clampedAbs = Vector128.Min(abs, maxAbs);
        var u = Vector128.Max(clampedAbs - knee, zero) * invHeadroom;
        var limitedAbs = knee + headroom * (u / Vector128.Sqrt(one + u * u));
        var outAbs = Vector128.ConditionalSelect(Vector128.GreaterThan(abs, knee), limitedAbs, abs);
        var signed = Vector128.ConditionalSelect(Vector128.LessThan(v, zero), -outAbs, outAbs);
        var isFinite = Vector128.LessThan(abs, Vector128.Create(float.PositiveInfinity));
        var isNotNaN = Vector128.Equals(v, v);
        var infFallback = Vector128.ConditionalSelect(isNotNaN,
            Vector128.ConditionalSelect(Vector128.LessThan(v, zero), negOne, one), zero);
        var result = Vector128.ConditionalSelect(isFinite, signed, infFallback);
        return Vector128.MinNative(one, Vector128.MaxNative(negOne, result));
    }
#endif

    internal static void ApplyGainFloat(ReadOnlySpan<float> input, Span<float> output, float gain)
    {
        int i = 0;
        bool softLimit = gain > 1f;
#if !NETFRAMEWORK
        if (Vector256.IsHardwareAccelerated && input.Length >= 8)
        {
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 8;
            if (softLimit)
            {
                var vGain = Vector256.Create(gain);
                for (; i <= limit; i += 8)
                    SoftLimitVector256(Vector256.LoadUnsafe(ref srcRef, (nuint)i) * vGain).StoreUnsafe(ref dstRef, (nuint)i);
            }
            else if (gain == 1f)
            {
                var vMin = Vector256.Create(-1f);
                var vMax = Vector256.Create(1f);
                for (; i <= limit; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                    Vector256.MinNative(vMax, Vector256.MaxNative(vMin, v)).StoreUnsafe(ref dstRef, (nuint)i);
                }
            }
            else
            {
                var vGain = Vector256.Create(gain);
                var vMin = Vector256.Create(-1f);
                var vMax = Vector256.Create(1f);
                for (; i <= limit; i += 8)
                {
                    var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i) * vGain;
                    Vector256.MinNative(vMax, Vector256.MaxNative(vMin, v)).StoreUnsafe(ref dstRef, (nuint)i);
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && input.Length >= 4)
        {
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 4;
            if (softLimit)
            {
                var vGain = Vector128.Create(gain);
                for (; i <= limit; i += 4)
                    SoftLimitVector128(Vector128.LoadUnsafe(ref srcRef, (nuint)i) * vGain).StoreUnsafe(ref dstRef, (nuint)i);
            }
            else if (gain == 1f)
            {
                var vMin = Vector128.Create(-1f);
                var vMax = Vector128.Create(1f);
                for (; i <= limit; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    Vector128.MinNative(vMax, Vector128.MaxNative(vMin, v)).StoreUnsafe(ref dstRef, (nuint)i);
                }
            }
            else
            {
                var vGain = Vector128.Create(gain);
                var vMin = Vector128.Create(-1f);
                var vMax = Vector128.Create(1f);
                for (; i <= limit; i += 4)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i) * vGain;
                    Vector128.MinNative(vMax, Vector128.MaxNative(vMin, v)).StoreUnsafe(ref dstRef, (nuint)i);
                }
            }
        }
#endif
        if (softLimit)
        {
            for (; i < input.Length; i++) output[i] = SoftLimitSample(input[i] * gain);
        }
        else
        {
            for (; i < input.Length; i++) output[i] = Math.Clamp(input[i] * gain, -1f, 1f);
        }
    }

    internal static void SanitizeFloat(ReadOnlySpan<float> input, Span<float> output)
    {
        int i = 0;
#if !NETFRAMEWORK
        if (Vector256.IsHardwareAccelerated && input.Length >= 8)
        {
            var inf = Vector256.Create(float.PositiveInfinity);
            var zero = Vector256<float>.Zero;
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 8;
            for (; i <= limit; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var valid = Vector256.LessThan(Vector256.Abs(v), inf);
                Vector256.ConditionalSelect(valid, v, zero).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && input.Length >= 4)
        {
            var inf = Vector128.Create(float.PositiveInfinity);
            var zero = Vector128<float>.Zero;
            ref float srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 4;
            for (; i <= limit; i += 4)
            {
                var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var valid = Vector128.LessThan(Vector128.Abs(v), inf);
                Vector128.ConditionalSelect(valid, v, zero).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
#endif
        for (; i < input.Length; i++)
        {
            float v = input[i];
            output[i] = float.IsFinite(v) ? v : 0f;
        }
    }

    internal static void Pcm16ToFloat(ReadOnlySpan<short> input, Span<float> output)
    {
        int i = 0;
#if !NETFRAMEWORK
        if (Vector256.IsHardwareAccelerated && input.Length >= 8)
        {
            var scale = Vector256.Create(1f / 32768f);
            ref short srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 8;
            for (; i <= limit; i += 8)
            {
                var s16 = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var (lo, hi) = Vector128.Widen(s16);
                (Vector256.ConvertToSingle(Vector256.Create(lo, hi)) * scale).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && input.Length >= 4)
        {
            var scale = Vector128.Create(1f / 32768f);
            ref short srcRef = ref MemoryMarshal.GetReference(input);
            ref float dstRef = ref MemoryMarshal.GetReference(output);
            int limit = input.Length - 4;
            for (; i <= limit; i += 4)
            {
                var s16 = Vector128.Create(
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<short, byte>(ref Unsafe.Add(ref srcRef, i))), 0UL).AsInt16();
                var (lo, _) = Vector128.Widen(s16);
                (Vector128.ConvertToSingle(lo) * scale).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
#endif
        for (; i < input.Length; i++) output[i] = input[i] * (1f / 32768f);
    }

    internal static bool IsFloatSilent(ReadOnlySpan<float> samples)
    {
        if (!samples.ContainsAnyExcept(0f)) return true;
        for (int i = 0; i < samples.Length; i++)
            if (MathF.Abs(samples[i]) > 1e-5f) return false;
        return true;
    }
#endif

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
