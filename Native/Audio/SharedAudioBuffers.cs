using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

// Shared-mode format negotiation and buffer ownership for all Windows renderers.
internal static unsafe class SharedAudioBuffers
{
    internal const int EngineDefault = -1;
    private const uint LoopbackFlag = 0x00020000u;
    private const uint PcmConversion = 0x88000000u;
    private const uint EventCallback = 0x00040000u;
    private static readonly Guid RenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid CaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid AudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly record struct LoopbackCacheKey(string EndpointId, uint Rate, ushort Channels, ushort Tag,
        ushort Bits, uint NormalPeriod, uint ShortPeriod)
    {
        internal uint ChannelMask { get; init; }
        internal LoopbackCacheKey(string endpointId, PcmFormat format, uint normal, uint period)
            : this(endpointId, format.Rate, format.Channels, format.Tag, format.Bits, normal, period) { }
        public bool Equals(LoopbackCacheKey other) =>
            StringComparer.OrdinalIgnoreCase.Equals(EndpointId, other.EndpointId) &&
            Rate == other.Rate && Channels == other.Channels && Tag == other.Tag && Bits == other.Bits &&
            NormalPeriod == other.NormalPeriod && ShortPeriod == other.ShortPeriod && ChannelMask == other.ChannelMask;
        public override int GetHashCode() => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(EndpointId),
            Rate, Channels, Tag, Bits, NormalPeriod, ShortPeriod, ChannelMask);
    }

    internal enum ProbeOutcome { Inconclusive, Compatible, Incompatible }
    internal sealed class ProbeEntry
    {
        internal volatile ProbeOutcome Outcome;
        internal bool NoProgress;
        internal void BackOff() => Volatile.Write(ref RetryAt, Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency);
        internal long RetryAt = long.MaxValue; // probing; other openers use the default period without waiting
    }
    // Invalidation removes the entry itself. A probe that finishes after a format change,
    // hotplug or resume can update only its obsolete entry, never reinsert it.
    private static readonly ConcurrentDictionary<LoopbackCacheKey, ProbeEntry> ShortPeriodLoopbackCache = new();

    static SharedAudioBuffers()
    {
        WasapiRecovery.Resuming += ClearCompatibilityCache;
        DeviceNotificationHub.EndpointInvalidated += InvalidateEndpoint;
    }

    internal static void ClearCompatibilityCache() => ShortPeriodLoopbackCache.Clear();

    internal static void InvalidateEndpoint(nint endpointIdPtr)
    {
        if (endpointIdPtr == 0 || ShortPeriodLoopbackCache.IsEmpty) return;
        string? endpointId = Marshal.PtrToStringUni(endpointIdPtr);
        if (!string.IsNullOrEmpty(endpointId)) InvalidateEndpoint(endpointId);
    }

    internal static void InvalidateEndpoint(string endpointId)
    {
        if (string.IsNullOrEmpty(endpointId) || ShortPeriodLoopbackCache.IsEmpty) return;
        foreach (var entry in ShortPeriodLoopbackCache)
            if (StringComparer.OrdinalIgnoreCase.Equals(entry.Key.EndpointId, endpointId))
                ShortPeriodLoopbackCache.TryRemove(entry);
    }

    internal static bool IsShortPeriodLoopbackKnownBroken(string endpointId)
    {
        foreach (var entry in ShortPeriodLoopbackCache)
            if (StringComparer.OrdinalIgnoreCase.Equals(entry.Key.EndpointId, endpointId) && entry.Value.Outcome == ProbeOutcome.Incompatible)
                return true;
        return false;
    }

    internal static int Initialize(Com client, PcmFormat format, uint flags, long duration,
        Guid? session, EventWaitHandle? ready, bool autoConvert = true)
    {
        Guid id = session.GetValueOrDefault();
        int hr = ((delegate* unmanaged[Stdcall]<nint,int,uint,long,long,PcmFormat*,Guid*,int>)client.Slot(3))
            (client.Handle, 0, flags | (autoConvert ? PcmConversion : 0u) | (ready == null ? 0u : EventCallback),
                duration, 0, &format, session.HasValue ? &id : null);
        return hr < 0 || ready == null ? hr : SetEvent(client, ready);
    }

    internal static int InitializeRaw(Com client, PcmFormat* format, uint flags, long duration,
        Guid? session, EventWaitHandle? ready)
    {
        Guid id = session.GetValueOrDefault();
        int hr = ((delegate* unmanaged[Stdcall]<nint,int,uint,long,long,PcmFormat*,Guid*,int>)client.Slot(3))
            (client.Handle, 0, flags | (ready == null ? 0u : EventCallback),
                duration, 0, format, session.HasValue ? &id : null);
        return hr < 0 || ready == null ? hr : SetEvent(client, ready);
    }

    private static int SetEvent(Com client, EventWaitHandle ready) =>
        ((delegate* unmanaged[Stdcall]<nint,nint,int>)client.Slot(13))
            (client.Handle, ready.SafeWaitHandle.DangerousGetHandle());

    internal static long DefaultPeriod(Com client)
    {
        long duration = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint,long*,long*,int>)client.Slot(9))(client.Handle, &duration, null);
        return hr >= 0 && duration is > 0 and <= 2_000_000 ? duration : 100_000;
    }

    internal static uint ChoosePeriod(uint normal, uint quantum, uint minimum, uint maximum, uint floor)
    {
        if (quantum == 0 || normal == 0 || minimum == 0 || maximum < minimum) return 0;
        ulong frames = Math.Max(minimum, Math.Min(floor, normal));
        ulong period = (frames + quantum - 1) / quantum * quantum;
        return period <= maximum ? (uint)period : normal;
    }

    internal static bool TryReadEnginePeriods(Com endpoint, out uint currentPeriod, out uint defaultPeriod)
    {
        currentPeriod = 0;
        defaultPeriod = 0;
        using var baseClient = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        using var client = baseClient.TryQuery(AudioClient3);
        if (client == null) return false;
        nint mix = 0;
        try
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)baseClient.Slot(8))(baseClient.Handle, &mix);
            if (hr < 0 || mix == 0) return false;
            uint normal = 0, quantum = 0, minimum = 0, maximum = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint,PcmFormat*,uint*,uint*,uint*,uint*,int>)client.Slot(18))
                (client.Handle, (PcmFormat*)mix, &normal, &quantum, &minimum, &maximum);
            if (hr < 0 || normal == 0) return false;
            defaultPeriod = normal;
            currentPeriod = CurrentPeriod(client, ((PcmFormat*)mix)->Rate);
            return currentPeriod != 0;
        }
        finally { Marshal.FreeCoTaskMem(mix); }
    }

    internal static Com OpenSharedRender(Com endpoint, PcmFormat requested, bool preferMix, Guid? session,
        EventWaitHandle ready, int periodFloorMs, ReadOnlySpan<int> fallbackMs, out RenderStreamFormat settings,
        out ProbeEntry? idleRetry, bool allowSurround = false)
    {
        using var query = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        long normal = DefaultPeriod(query);
        string? endpointId = null;
        try { endpointId = Endpoints.Id(endpoint); }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.SharedBuffers.EndpointId", ex); }
        Guid id = session.GetValueOrDefault();
        Guid* idPtr = session.HasValue ? &id : null;
        nint mix = 0;
        int lastError;
        try
        {
            if (preferMix)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)query.Slot(8))(query.Handle, &mix);
                if (hr >= 0 && mix != 0 && TryDescribeMix((PcmFormat*)mix, allowSurround, out PcmFormat native, out uint mask))
                {
                    // Native mix format via IAudioClient3 avoids the engine's AUTOCONVERTPCM
                    // pipeline even at default period, while short periods are negotiated per
                    // device after verifying ordinary WASAPI loopback compatibility.
                    var output = TryLowLatency(endpoint, endpointId, (PcmFormat*)mix, idPtr, ready, periodFloorMs, out uint period, out bool isDefault, out idleRetry, mask);
                    if (output != null)
                    {
                        settings = new(native, period, true, 0) { IsEngineDefault = isDefault };
                        return output;
                    }
                }
            }

            var compatible = TryLowLatency(endpoint, endpointId, &requested, idPtr, ready, periodFloorMs, out uint compatiblePeriod, out bool isCompatibleDefault, out idleRetry);
            if (compatible != null)
            {
                settings = new(requested, compatiblePeriod, true, 0) { IsEngineDefault = isCompatibleDefault };
                return compatible;
            }
            idleRetry = null;
            lastError = unchecked((int)0x88890008); // AUDCLNT_E_UNSUPPORTED_FORMAT
            foreach (int duration in fallbackMs)
            {
                var output = Endpoints.Activate(endpoint, Endpoints.AudioClient);
                try
                {
                    lastError = Initialize(output, requested, 0, duration * 10_000L, session, ready);
                    if (lastError < 0) continue;
                    settings = new(requested, Math.Max(1u, (uint)Math.Round(normal * requested.Rate / 10_000_000d)),
                        false, duration);
                    var accepted = output;
                    output = null;
                    return accepted;
                }
                finally { output?.Dispose(); }
            }
        }
        finally { Marshal.FreeCoTaskMem(mix); }
        Com.Check(lastError, "Initialize shared WASAPI render stream");
        throw new InvalidOperationException("No shared WASAPI render settings were supplied.");
    }

    private static Com? TryLowLatency(Com endpoint, string? endpointId, PcmFormat* format, Guid* session,
        EventWaitHandle ready, int periodFloorMs, out uint period, out bool isDefault, out ProbeEntry? idleRetry, uint channelMask = 0)
    {
        period = 0;
        isDefault = false;
        idleRetry = null;
        var client = ActivateAudioClient3(endpoint);
        try
        {
            if (client == null) return null;
            uint normal = 0, quantum = 0, minimum = 0, maximum = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint,PcmFormat*,uint*,uint*,uint*,uint*,int>)client.Slot(18))
                (client.Handle, format, &normal, &quantum, &minimum, &maximum);
            if (hr < 0) return null;

            uint floor = periodFloorMs == EngineDefault ? normal : (uint)Math.Ceiling(format->Rate * (periodFloorMs / 1000d));
            period = ChoosePeriod(normal, quantum, minimum, maximum, floor);
            if (period == 0) return null;

            // A fallback must not undo the per-device 3 -> 5 -> default ladder or bypass
            // failed loopback verification by silently retrying the active short period.
            if (period < normal && (string.IsNullOrEmpty(endpointId) ||
                !CanTryShortPeriod(new(endpointId, *format, normal, period) { ChannelMask = channelMask }, out idleRetry)))
                period = normal;

            hr = InitializeLowLatency(client, format, period, session);
            if (hr < 0)
            {
                uint active = CurrentPeriod(client, format->Rate);
                uint retry = active > period && active <= maximum && active % quantum == 0 ? active : normal;
                if (retry < normal && !CanTryShortPeriod(new(endpointId!, *format, normal, retry) { ChannelMask = channelMask }, out idleRetry)) retry = normal;
                if (retry == period || retry < minimum || retry > maximum || retry % quantum != 0) return null;
                client.Dispose();
                client = ActivateAudioClient3(endpoint);
                if (client == null || InitializeLowLatency(client, format, retry, session) < 0) return null;
                period = retry;
            }
            if (SetEvent(client, ready) < 0) return null;

            if (period < normal && !VerifyOrReuse(new(endpointId!, *format, normal, period) { ChannelMask = channelMask }, endpoint, client, format, ready, out idleRetry))
            {
                client.Dispose();
                client = ActivateAudioClient3(endpoint);
                if (client == null || InitializeLowLatency(client, format, normal, session) < 0 ||
                    SetEvent(client, ready) < 0) return null; // caller tries standard shared mode on a fresh client
                period = normal;
            }

            if (period != normal) idleRetry = null;
            isDefault = period >= normal;
            var accepted = client;
            client = null;
            return accepted;
        }
        finally { client?.Dispose(); }
    }

    private static Com? ActivateAudioClient3(Com endpoint)
    {
        using var fresh = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        return fresh.TryQuery(AudioClient3);
    }

    private static bool CanTryShortPeriod(LoopbackCacheKey key, out ProbeEntry? idleRetry)
    {
        idleRetry = null;
        if (!ShortPeriodLoopbackCache.TryGetValue(key, out var entry)) return true;
        if (entry.Outcome == ProbeOutcome.Compatible) return true;
        // Never poll. A later open may retry an inconclusive result after the cooldown.
        if (entry.Outcome != ProbeOutcome.Inconclusive) return false;
        long retry = Volatile.Read(ref entry.RetryAt);
        if (Stopwatch.GetTimestamp() >= retry)
            return ShortPeriodLoopbackCache.TryRemove(new KeyValuePair<LoopbackCacheKey, ProbeEntry>(key, entry));
        if (retry != long.MaxValue && entry.NoProgress) idleRetry = entry;
        return false;
    }

    private static bool VerifyOrReuse(LoopbackCacheKey key, Com endpoint, Com client, PcmFormat* format, EventWaitHandle ready, out ProbeEntry? idleRetry)
    {
        idleRetry = null;
        if (ShortPeriodLoopbackCache.TryGetValue(key, out var cached))
            return cached.Outcome == ProbeOutcome.Compatible;
        var entry = new ProbeEntry();
        if (!ShortPeriodLoopbackCache.TryAdd(key, entry)) return false;
        try
        {
            ProbeOutcome outcome = VerifyShortPeriodLoopback(endpoint, client, format, ready, key.ShortPeriod,
                key.NormalPeriod, out bool reusable, out bool noProgress);
            if (reusable) entry.Outcome = outcome;
            // Only a clean, inconclusive zero/zero probe qualifies. Never extend a busy,
            // contaminated, failed or coalesced attempt, and never cache this as a failure.
            if (reusable && noProgress)
            {
                entry.NoProgress = true;
                idleRetry = entry;
            }
            return entry.Outcome == ProbeOutcome.Compatible &&
                ShortPeriodLoopbackCache.TryGetValue(key, out var current) && ReferenceEquals(entry, current);
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.SharedBuffers.VerifyLoopback", ex); return false; } // an API failure is not evidence of loopback support
        finally
        {
            if (entry.Outcome == ProbeOutcome.Inconclusive)
                entry.BackOff();
        }
    }

    private static bool IsQuietEndpoint(Com endpoint)
    {
        bool active = false;
        // Before starting the probe, an existing stream even from this process can
        // produce unrelated packets. Unknown state is not evidence of compatibility.
        return Endpoints.TryVisitSessions(endpoint, (_, state, _) =>
        {
            if (state == 1) active = true;
        }) && !active;
    }

    private static bool ReadProbePacket(Com service, out nint data, out uint frames, out uint flags)
    {
        data = 0;
        frames = flags = 0;
        if (service.UInt32(5) == 0) return false;
        nint ptr = 0;
        uint count = 0, status = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,uint*,uint*,ulong*,ulong*,int>)service.Slot(3))
            (service.Handle, &ptr, &count, &status, null, null);
        Com.Check(hr, "Get loopback probe packet");
        data = ptr;
        frames = count;
        flags = status;
        return hr == 0 && count != 0;
    }

    private static void ReleaseProbePacket(Com service, uint frames) =>
        Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,int>)service.Slot(4))(service.Handle, frames),
            "Release loopback probe packet");

    // Send silence only: an apparently idle endpoint may still be recorded. A
    // coalesced default-period read cannot identify this stream, so it is not
    // enough to cache either success or a permanent failure.
    private static ProbeOutcome VerifyShortPeriodLoopback(Com endpoint, Com renderClient, PcmFormat* format,
        EventWaitHandle renderReady, uint shortPeriod, uint normalPeriod, out bool reusable, out bool noProgress)
    {
        noProgress = false;
        reusable = true;
        Com? lbClient = null;
        Com? lbService = null;
        Com? renderService = null;
        using var lbReady = new AutoResetEvent(false);
        bool renderStarted = false;
        bool lbStarted = false;
        try
        {
            if (!IsQuietEndpoint(endpoint)) return ProbeOutcome.Inconclusive;
            lbClient = Endpoints.Activate(endpoint, Endpoints.AudioClient);
            int hrLb = InitializeRaw(lbClient, format, LoopbackFlag, 0, null, lbReady);
            if (hrLb < 0) return ProbeOutcome.Inconclusive;
            lbService = lbClient.Service(14, CaptureClient);
            if (lbClient.Call(10) < 0) return ProbeOutcome.Inconclusive;
            lbStarted = true;

            renderService = OpenRenderService(renderClient);
            uint cap = Capacity(renderClient);
            uint prime = Math.Min(cap, shortPeriod);
            if (prime == 0) return ProbeOutcome.Inconclusive;
            Acquire(renderService, prime);
            Release(renderService, prime, 2); // AUDCLNT_BUFFERFLAGS_SILENT
            if (renderClient.Call(10) < 0) return ProbeOutcome.Inconclusive;
            renderStarted = true;

            uint threshold = shortPeriod + (normalPeriod - shortPeriod + 1) / 2;
            int budgetMs = Math.Clamp((int)Math.Ceiling(shortPeriod * 4000d / format->Rate), 24, 42);
            WaitHandle[] waits = [lbReady, renderReady];
            int totalPackets = 0, renderedPeriods = 0, shortPackets = 0;
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < budgetMs)
            {
                int remaining = Math.Max(1, budgetMs - (int)watch.ElapsedMilliseconds);
                int signaled = WaitHandle.WaitAny(waits, Math.Min(10, remaining));
                if (signaled == 1)
                {
                    uint pad = Padding(renderClient);
                    uint avail = cap > pad ? cap - pad : 0;
                    uint fill = Math.Min(avail, shortPeriod);
                    if (fill > 0)
                    {
                        Acquire(renderService, fill);
                        Release(renderService, fill, 2);
                        renderedPeriods++;
                    }
                }
                for (int k = 0; k < 16; k++)
                {
                    if (!ReadProbePacket(lbService, out nint data, out uint frames, out uint flags)) break;
                    try
                    {
                        totalPackets++;
                        if ((flags & 4) != 0) return ProbeOutcome.Inconclusive; // timestamp error
                        if ((flags & 2) == 0)
                        {
                            if (data == 0) return ProbeOutcome.Inconclusive;
                            // A transient from another stream can occur after a quiet prefix.
                            // Scan the whole packet; reject implausible lengths without reading.
                            ulong length = (ulong)frames * format->Channels;
                            if (length > 65_536) return ProbeOutcome.Inconclusive;
                            int samples = (int)length;
                            if (format->Bits == 32)
                            {
                                var values = new ReadOnlySpan<float>((void*)data, samples);
                                foreach (float sample in values)
                                    if (!(MathF.Abs(sample) <= 2e-4f)) return ProbeOutcome.Inconclusive;
                            }
                            else if (format->Bits != 16 || new ReadOnlySpan<short>((void*)data, samples)
                                .ContainsAnyExceptInRange((short)-6, (short)6)) return ProbeOutcome.Inconclusive;
                        }
                    }
                    finally { ReleaseProbePacket(lbService, frames); }
                    // A single truncated packet at startup is not a short cadence.
                    // An initial discontinuity may start a streak but cannot join a previous one.
                    if ((flags & 1) != 0) shortPackets = 0;
                    shortPackets = frames >= shortPeriod / 2 && frames < threshold ? shortPackets + 1 : 0;
                    if (shortPackets >= 2) return ProbeOutcome.Compatible;
                }
            }
            noProgress = totalPackets == 0 && renderedPeriods == 0;
            return totalPackets == 0 && renderedPeriods >= 2
                ? ProbeOutcome.Incompatible : ProbeOutcome.Inconclusive;
        }
        finally
        {
            // The verified client is reused for real audio only after the probe was drained.
            if (renderStarted) reusable = renderClient.Call(11) >= 0 && renderClient.Call(12) >= 0;
            if (lbStarted && lbClient!.Call(11) < 0) reusable = false;
            renderService?.Dispose();
            lbService?.Dispose();
            lbClient?.Dispose();
            renderReady.Reset();
        }
    }

    private static int InitializeLowLatency(Com client, PcmFormat* format, uint period, Guid* session) =>
        ((delegate* unmanaged[Stdcall]<nint,uint,uint,PcmFormat*,Guid*,int>)client.Slot(20))
            (client.Handle, EventCallback, period, format, session);

    private static uint CurrentPeriod(Com client, uint sampleRate)
    {
        PcmFormat* format = null;
        uint period = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint,PcmFormat**,uint*,int>)client.Slot(19))(client.Handle, &format, &period);
        try { return hr >= 0 && format != null && format->Rate == sampleRate ? period : 0; }
        finally { Marshal.FreeCoTaskMem((nint)format); }
    }

    internal static bool TryDescribeMix(PcmFormat* format, bool allowSurround, out PcmFormat description)
        => TryDescribeMix(format, allowSurround, out description, out _);

    internal static bool TryDescribeMix(PcmFormat* format, bool allowSurround, out PcmFormat description, out uint mask)
    {
        description = *format;
        mask = 0;
        if (format->Rate is < 8_000 or > 384_000) return false;
        if (format->Tag == 0xfffe && format->Extra >= 22)
        {
            byte* extension = (byte*)format + sizeof(PcmFormat);
            mask = UnsafeReadChannelMask(extension);
            Guid subtype = *(Guid*)(extension + 6);
            description.Tag = subtype == FloatSubtype ? (ushort)3 : subtype == PcmSubtype ? (ushort)1 : (ushort)0;
            if (*(ushort*)extension != format->Bits) return false;
        }
        if (format->Channels == 2)
            return mask is 0 or 3 && (description.Tag, description.Bits, description.Alignment) is (1, 16, 4) or (3, 32, 8);

        // Standard 5.1/7.1 masks put front left and right first. Leave custom
        // layouts, unknown channel order and higher rates to the Windows mixer.
        return allowSurround && description.Rate <= 96_000 && description.Tag == 3 && description.Bits == 32 &&
            description.Alignment == description.Channels * sizeof(float) &&
            (description.Channels, mask) is (6, 0x3F or 0x60F) or (8, 0xFF or 0x63F);
    }

    private static uint UnsafeReadChannelMask(byte* extension) =>
        Unsafe.ReadUnaligned<uint>(extension + 2);

    internal static Com OpenRenderService(Com client) => client.Service(14, RenderClient);
    internal static uint Capacity(Com client) => client.UInt32(4);
    internal static uint Padding(Com client) => client.UInt32(6);

    internal static nint Acquire(Com render, uint frames)
    {
        nint buffer = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)render.Slot(3))
            (render.Handle, frames, &buffer), "IAudioRenderClient.GetBuffer");
        return buffer;
    }

    internal static void Release(Com render, uint frames, uint flags) =>
        Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,uint,int>)render.Slot(4))
            (render.Handle, frames, flags), "IAudioRenderClient.ReleaseBuffer");

    internal static int Write(Com render, ReadOnlySpan<byte> bytes, int frameSize)
    {
        if (frameSize <= 0 || bytes.Length % frameSize != 0) throw new ArgumentException("Partial PCM frame.");
        uint requested = (uint)(bytes.Length / frameSize);
        if (requested == 0) return 0;

        nint buffer = Acquire(render, requested);
        uint committed = 0;
        try
        {
            bytes.CopyTo(new Span<byte>((void*)buffer, bytes.Length));
            committed = requested;
        }
        finally
        {
            Release(render, committed, 0);
        }
        return (int)committed;
    }
}

internal readonly record struct RenderStreamFormat(PcmFormat Format, uint PeriodFrames, bool NegotiatedPeriod,
    int LegacyBufferRequestMs)
{
    internal bool IsEngineDefault { get; init; }
}
