using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SonicRoute.Native.Audio;

// Continuous, band-limited stereo conversion. The fractional phase, FIR history
// and interpolation across table phases survive packet boundaries and ppm changes.
internal sealed class StereoResampler
{
    private const int UnityTaps = 32, Phases = 256;
    private static readonly float[] UnityKernel = CreateKernel(1d, UnityTaps);
    private static readonly float[] UnityStereoKernel = CreateStereoKernel(UnityKernel);
    private readonly int _taps, _half;
    private readonly float[] _kernel;
    private readonly float[] _stereoKernel;
    private readonly float[] _history;
    private int _past;
    private double _position;
    internal int Lookahead => _half;

    internal StereoResampler(double nominalStep)
    {
        _half = Math.Clamp((int)Math.Ceiling(UnityTaps / 2 * nominalStep), UnityTaps / 2, 96);
        _taps = _half * 2;
        _history = new float[_taps];
        _kernel = _taps == UnityTaps ? UnityKernel : CreateKernel(nominalStep, _taps);
        _stereoKernel = _taps == UnityTaps ? UnityStereoKernel : CreateStereoKernel(_kernel);
    }

    internal void Reset()
    {
        _past = 0;
        _position = 0;
    }

    internal int Read(ReadOnlySpan<float> ring, int head, int frames, Span<float> output, double step, out int consumed)
    {
        int produced = 0;
        int maxOut = output.Length / 2;
        double position = _position;
        int limit = frames - _half;
        bool canVec = Vector256.IsHardwareAccelerated;
        bool useFma = Fma.IsSupported;
        ref float ringRef = ref MemoryMarshal.GetReference(ring);
        ref float stereoKernelRef = ref MemoryMarshal.GetArrayDataReference(_stereoKernel);
        ref float outputRef = ref MemoryMarshal.GetReference(output);
        int stereoStride = _taps * 2;

        while (position < limit && produced < maxOut)
        {
            int frame = (int)position;
            double phase = (position - frame) * Phases;
            int phaseIndex = (int)phase;
            float blend = (float)(phase - phaseIndex);
            int firstFrame = frame - (_half - 1);
            int index = head + firstFrame * 2;
            if (index < 0) index += ring.Length;
            else if (index >= ring.Length) index -= ring.Length;

            if (canVec && firstFrame >= 0 && index <= ring.Length - stereoStride)
            {
                // Four adjacent stereo frames per 256-bit vector with pre-duplicated
                // stereo weights (zero shuffles). Fast path when blend == 0 (e.g. exact 2x).
                int sOff = phaseIndex * stereoStride;
                var sum = Vector256<float>.Zero;
                if (blend == 0f)
                {
                    if (useFma)
                    {
                        for (int i = 0; i < stereoStride; i += 8)
                        {
                            var w = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                            var s = Vector256.LoadUnsafe(ref ringRef, (nuint)(index + i));
                            sum = Fma.MultiplyAdd(w, s, sum);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < stereoStride; i += 8)
                        {
                            var w = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                            var s = Vector256.LoadUnsafe(ref ringRef, (nuint)(index + i));
                            sum += w * s;
                        }
                    }
                }
                else
                {
                    var frac = Vector256.Create(blend);
                    if (useFma)
                    {
                        for (int i = 0; i < stereoStride; i += 8)
                        {
                            var a = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                            var b = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + stereoStride + i));
                            var w = Fma.MultiplyAdd(b - a, frac, a);
                            var s = Vector256.LoadUnsafe(ref ringRef, (nuint)(index + i));
                            sum = Fma.MultiplyAdd(w, s, sum);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < stereoStride; i += 8)
                        {
                            var a = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                            var b = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + stereoStride + i));
                            var w = a + (b - a) * frac;
                            var s = Vector256.LoadUnsafe(ref ringRef, (nuint)(index + i));
                            sum += w * s;
                        }
                    }
                }
                var pairs = sum.GetLower() + sum.GetUpper();
                Unsafe.Add(ref outputRef, produced * 2) = pairs[0] + pairs[2];
                Unsafe.Add(ref outputRef, produced * 2 + 1) = pairs[1] + pairs[3];
                produced++;
                position += step;
                continue;
            }

            int tapOffset = phaseIndex * _taps;
            float left = 0, right = 0;
            for (int i = 0; i < _taps; i++)
            {
                int relative = firstFrame + i;
                float weight = _kernel[tapOffset + i];
                if (blend != 0f) weight += (_kernel[tapOffset + i + _taps] - weight) * blend;
                if (relative >= 0)
                {
                    left += ring[index] * weight;
                    right += ring[index + 1] * weight;
                }
                else
                {
                    int history = _history.Length + relative * 2;
                    left += (relative >= -_past ? _history[history] : ring[head]) * weight;
                    right += (relative >= -_past ? _history[history + 1] : ring[head + 1]) * weight;
                }
                index += 2;
                if (index == ring.Length) index = 0;
            }
            output[produced * 2] = left;
            output[produced * 2 + 1] = right;
            produced++;
            position += step;
        }
        consumed = Math.Min(frames, (int)position);
        if (consumed != 0)
        {
            int retain = Math.Min(_half, consumed);
            int fromHistory = Math.Min(_past, _half - retain);
            _history.AsSpan(_history.Length - fromHistory * 2, fromHistory * 2)
                .CopyTo(_history.AsSpan(_history.Length - (fromHistory + retain) * 2));
            int start = (head + (consumed - retain) * 2) % ring.Length;
            int first = Math.Min(retain * 2, ring.Length - start);
            var tail = _history.AsSpan(_history.Length - retain * 2);
            ring.Slice(start, first).CopyTo(tail);
            ring[..(retain * 2 - first)].CopyTo(tail[first..]);
            _past = fromHistory + retain;
        }
        _position = position - consumed;
        return produced;
    }

    private static float[] CreateStereoKernel(float[] mono)
    {
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            float w = mono[i];
            stereo[i * 2] = w;
            stereo[i * 2 + 1] = w;
        }
        return stereo;
    }

    private static float[] CreateKernel(double nominalStep, int taps)
    {
        int half = taps / 2;
        var table = new float[(Phases + 1) * taps];
        // Blackman-windowed sinc with room for the controller's largest rate increase.
        double cutoff = 0.97 / Math.Max(1d, nominalStep * 1.004);
        for (int phase = 0; phase <= Phases; phase++)
        {
            double sum = 0;
            int offset = phase * taps;
            for (int i = 0; i < taps; i++)
            {
                double x = i - (half - 1) - phase / (double)Phases;
                double window = 0.42 + 0.5 * Math.Cos(Math.PI * x / half) + 0.08 * Math.Cos(2 * Math.PI * x / half);
                double sinc = x == 0 ? cutoff : Math.Sin(Math.PI * x * cutoff) / (Math.PI * x);
                table[offset + i] = (float)(sinc * window);
                sum += table[offset + i];
            }
            for (int i = 0; i < taps; i++) table[offset + i] /= (float)sum;
        }
        return table;
    }
}
