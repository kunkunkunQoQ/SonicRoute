using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SonicRoute.Native.Audio;

// Continuous, band-limited stereo conversion. The fractional phase, FIR history
// and interpolation across table phases survive packet boundaries and ppm changes.
internal sealed class StereoResampler
{
    private const int UnityTaps = 32, Phases = 256, MaxHalf = 96;
    private sealed class Coefficients
    {
        internal readonly double Step;
        internal readonly float[] Mono, Stereo;
        internal Coefficients(double step, int taps)
        {
            Step = step;
            Mono = CreateKernel(step, taps);
            Stereo = CreateStereoKernel(Mono);
        }
    }

    private static readonly Coefficients UnityKernel = new(1d, UnityTaps);
    // Only immutable coefficients are shared. One weak slot per filter width avoids
    // pinning large tables after the last route closes. Concurrent misses may compute
    // twice rather than block a capture thread on another endpoint's initialization.
    private static readonly WeakReference<Coefficients>?[] Downsample = new WeakReference<Coefficients>?[MaxHalf + 1];
    private static Coefficients GetKernel(double step, int taps)
    {
        if (taps == UnityTaps) return UnityKernel;
        ref var slot = ref Downsample[taps / 2];
        var weak = Volatile.Read(ref slot);
        if (weak != null && weak.TryGetTarget(out var cached) && cached.Step == step) return cached;
        var table = new Coefficients(step, taps);
        Volatile.Write(ref slot, new WeakReference<Coefficients>(table));
        return table;
    }

    private readonly int _taps, _half;
    private readonly Coefficients _kernel;
    private readonly float[] _history;
    private int _past;
    private double _position;
    internal int Lookahead => _half;

    internal StereoResampler(double nominalStep)
    {
        _half = Math.Clamp((int)Math.Ceiling(UnityTaps / 2 * nominalStep), UnityTaps / 2, MaxHalf);
        _taps = _half * 2;
        // First _taps samples hold the left half-window. The appended ring prefix lets
        // the SIMD loop process packet boundaries without per-tap history checks.
        _history = new float[_taps * 3];
        _kernel = GetKernel(nominalStep, _taps);
    }

    internal void Reset()
    {
        _past = 0;
        _position = 0;
    }

    // A shared nominal-rate stream may hand off to an independently drifting sink.
    // Preserve the left side of the filter window as well as its fractional position.
    internal (int Past, double Position) SaveHistory(Span<float> target)
    {
        _history.AsSpan(_taps - _past * 2, _past * 2).CopyTo(target);
        return (_past, _position);
    }

    internal void RestoreHistory(ReadOnlySpan<float> history, double position)
    {
        history.CopyTo(_history.AsSpan(_taps - history.Length));
        _past = history.Length / 2;
        _position = position;
    }

    internal int Read(ReadOnlySpan<float> ring, int head, int frames, Span<float> output, double step, out int consumed)
    {
        int produced = 0;
        int maxOut = output.Length / 2;
        double position = _position;
        int limit = frames - _half;
        bool canVec = Vector256.IsHardwareAccelerated;
        ref float ringRef = ref MemoryMarshal.GetReference(ring);
        ref float stereoKernelRef = ref MemoryMarshal.GetArrayDataReference(_kernel.Stereo);
        var mono = _kernel.Mono;
        ref float outputRef = ref MemoryMarshal.GetReference(output);
        int stereoStride = _taps * 2;
        int vectorEnd = stereoStride & ~7;

        // Preserve the exact phase and leave filter tails intact. Skip the convolution
        // only if every accessible input and history sample is digital zero.
        if (position < limit && maxOut > 0)
        {
            int prefix = Math.Min(frames * 2, ring.Length - head);
            if (!ring.Slice(head, prefix).ContainsAnyExcept(0f) &&
                !ring[..(frames * 2 - prefix)].ContainsAnyExcept(0f) &&
                !_history.AsSpan(_taps - _past * 2, _past * 2).ContainsAnyExcept(0f))
            {
                while (position < limit && produced < maxOut) { produced++; position += step; }
                output[..(produced * 2)].Clear();
            }
            else if (canVec && _past >= _half - 1)
            {
                int copy = Math.Min(frames * 2, stereoStride);
                int first = Math.Min(copy, prefix);
                ring.Slice(head, first).CopyTo(_history.AsSpan(_taps));
                ring[..(copy - first)].CopyTo(_history.AsSpan(_taps + first));
            }
        }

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

            bool fromPast = firstFrame < 0;
            if (canVec && (fromPast ? _past >= _half - 1 : index <= ring.Length - stereoStride))
            {
                ref float source = ref ringRef;
                if (fromPast)
                {
                    index = _taps + firstFrame * 2;
                    source = ref MemoryMarshal.GetArrayDataReference(_history);
                }
                int sOff = phaseIndex * stereoStride;
                var sum = Vector256<float>.Zero;
                if (blend == 0f)
                {
                    for (int i = 0; i < vectorEnd; i += 8)
                    {
                        var w = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                        var s = Vector256.LoadUnsafe(ref source, (nuint)(index + i));
                        sum = Vector256.MultiplyAddEstimate(w, s, sum);
                    }
                }
                else
                {
                    var frac = Vector256.Create(blend);
                    for (int i = 0; i < vectorEnd; i += 8)
                    {
                        var a = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + i));
                        var b = Vector256.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + stereoStride + i));
                        var w = Vector256.MultiplyAddEstimate(b - a, frac, a);
                        var s = Vector256.LoadUnsafe(ref source, (nuint)(index + i));
                        sum = Vector256.MultiplyAddEstimate(w, s, sum);
                    }
                }
                // Some downsampling ratios (e.g. 48 → 22.05 kHz) end with two
                // stereo taps. A full-width load would cross the phase and ring boundary.
                if (vectorEnd != stereoStride)
                {
                    var w = Vector128.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + vectorEnd));
                    if (blend != 0f)
                    {
                        var b = Vector128.LoadUnsafe(ref stereoKernelRef, (nuint)(sOff + stereoStride + vectorEnd));
                        w = Vector128.MultiplyAddEstimate(b - w, Vector128.Create(blend), w);
                    }
                    var s = Vector128.LoadUnsafe(ref source, (nuint)(index + vectorEnd));
                    sum = sum.WithLower(Vector128.MultiplyAddEstimate(w, s, sum.GetLower()));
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
                float weight = mono[tapOffset + i];
                if (blend != 0f) weight += (mono[tapOffset + i + _taps] - weight) * blend;
                if (relative >= 0)
                {
                    left += ring[index] * weight;
                    right += ring[index + 1] * weight;
                }
                else
                {
                    int history = _taps + relative * 2;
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
            _history.AsSpan(_taps - fromHistory * 2, fromHistory * 2)
                .CopyTo(_history.AsSpan(_taps - (fromHistory + retain) * 2));
            int start = (head + (consumed - retain) * 2) % ring.Length;
            int first = Math.Min(retain * 2, ring.Length - start);
            var tail = _history.AsSpan(_taps - retain * 2, retain * 2);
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
