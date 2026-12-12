using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

// Shared-mode format negotiation and buffer ownership for all Windows renderers.
internal static unsafe class SharedAudioBuffers
{
    private const uint LoopbackFlag = 0x00020000u;
    private const uint PcmConversion = 0x88000000u;
    private const uint EventCallback = 0x00040000u;
    private static readonly Guid RenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid CaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid AudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00AA00389B71");

    private readonly record struct LoopbackCacheKey(string EndpointId, uint Rate, ushort Channels, uint NormalPeriod, uint MinPeriod);
    private sealed class LoopbackCacheKeyComparer : IEqualityComparer<LoopbackCacheKey>
    {
        internal static readonly LoopbackCacheKeyComparer Instance = new();
        public bool Equals(LoopbackCacheKey x, LoopbackCacheKey y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.EndpointId, y.EndpointId) &&
            x.Rate == y.Rate && x.Channels == y.Channels && x.NormalPeriod == y.NormalPeriod && x.MinPeriod == y.MinPeriod;
        public int GetHashCode(LoopbackCacheKey obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.EndpointId), obj.Rate, obj.Channels, obj.NormalPeriod, obj.MinPeriod);
    }

    // Per-endpoint (format & period keyed) short-period loopback compatibility cache.
    // Invalidated automatically on power resume, format/period change, and device property/state events.
    private static readonly ConcurrentDictionary<LoopbackCacheKey, bool> ShortPeriodLoopbackCache = new(LoopbackCacheKeyComparer.Instance);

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
        foreach (var key in ShortPeriodLoopbackCache.Keys)
            if (StringComparer.OrdinalIgnoreCase.Equals(key.EndpointId, endpointId))
                ShortPeriodLoopbackCache.TryRemove(key, out _);
    }

    internal static bool IsShortPeriodLoopbackKnownBroken(string endpointId)
    {
        foreach (var entry in ShortPeriodLoopbackCache)
            if (StringComparer.OrdinalIgnoreCase.Equals(entry.Key.EndpointId, endpointId) && !entry.Value)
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
        bool allowSurround = false)
    {
        using var query = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        long normal = DefaultPeriod(query);
        string? endpointId = null;
        try { endpointId = Endpoints.Id(endpoint); } catch (COMException) { }
        Guid id = session.GetValueOrDefault();
        Guid* idPtr = session.HasValue ? &id : null;
        nint mix = 0;
        int lastError;
        try
        {
            if (preferMix)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)query.Slot(8))(query.Handle, &mix);
                if (hr >= 0 && mix != 0 && TryDescribeMix((PcmFormat*)mix, allowSurround, out PcmFormat native))
                {
                    // Native mix format via IAudioClient3 avoids the engine's AUTOCONVERTPCM
                    // pipeline even at default period, while short periods are negotiated per
                    // device after verifying ordinary WASAPI loopback compatibility.
                    var output = TryLowLatency(endpoint, endpointId, (PcmFormat*)mix, idPtr, ready, periodFloorMs, out uint period);
                    if (output != null)
                    {
                        settings = new(native, period, true, 0);
                        return output;
                    }
                }
            }

            var compatible = TryLowLatency(endpoint, endpointId, &requested, idPtr, ready, periodFloorMs, out uint compatiblePeriod);
            if (compatible != null)
            {
                settings = new(requested, compatiblePeriod, true, 0);
                return compatible;
            }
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
        EventWaitHandle ready, int periodFloorMs, out uint period)
    {
        period = 0;
        using var baseClient = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        var client = baseClient.TryQuery(AudioClient3);
        try
        {
            if (client == null) return null;
            uint normal = 0, quantum = 0, minimum = 0, maximum = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint,PcmFormat*,uint*,uint*,uint*,uint*,int>)client.Slot(18))
                (client.Handle, format, &normal, &quantum, &minimum, &maximum);
            if (hr < 0) return null;

            uint floor = (uint)Math.Ceiling(format->Rate * (periodFloorMs / 1000d));
            period = ChoosePeriod(normal, quantum, minimum, maximum, floor);
            if (period == 0) return null;

            // If this endpoint+format is already known to isolate < default periods from ordinary
            // WASAPI endpoint loopback, request default period directly (0 ms overhead).
            LoopbackCacheKey cacheKey = endpointId != null
                ? new(endpointId, format->Rate, format->Channels, normal, minimum)
                : default;
            bool needsProbe = false;
            if (period < normal && endpointId != null)
            {
                if (ShortPeriodLoopbackCache.TryGetValue(cacheKey, out bool cached))
                {
                    if (!cached) period = normal;
                }
                else needsProbe = true;
            }

            hr = InitializeLowLatency(client, format, period, session);
            if (hr < 0)
            {
                // Periods can be locked by another client. Read the engine's active period
                // and retry on a fresh IAudioClient, including after a failed initialization.
                uint active = CurrentPeriod(client, format->Rate);
                uint retry = active != 0 && active != period ? active : normal;
                if (retry == period || retry < minimum || retry > maximum || retry % quantum != 0) return null;
                client.Dispose();
                client = ActivateAudioClient3(endpoint);
                if (client == null || InitializeLowLatency(client, format, retry, session) < 0) return null;
                period = retry;
                needsProbe = period < normal && endpointId != null && !ShortPeriodLoopbackCache.ContainsKey(cacheKey);
            }
            if (SetEvent(client, ready) < 0) return null;

            if (needsProbe && endpointId != null && period < normal)
            {
                ProbeOutcome outcome = VerifyShortPeriodLoopback(endpoint, client, format, ready, period, normal);
                if (outcome != ProbeOutcome.InconclusiveBusy)
                    ShortPeriodLoopbackCache[cacheKey] = outcome == ProbeOutcome.Compatible;
                if (outcome != ProbeOutcome.Compatible)
                {
                    // Reopen cleanly at default period so ordinary endpoint loopback and
                    // endpoint peak meters remain 100% functional.
                    client.Dispose();
                    client = ActivateAudioClient3(endpoint);
                    if (client == null) return null;
                    int normalHr = InitializeLowLatency(client, format, normal, session);
                    if (normalHr < 0)
                    {
                        // If another client locked a shorter period, fall back to the active period.
                        uint active = CurrentPeriod(client, format->Rate);
                        if (active == 0 || active == normal) return null;
                        client.Dispose();
                        client = ActivateAudioClient3(endpoint);
                        if (client == null || InitializeLowLatency(client, format, active, session) < 0) return null;
                        period = active;
                    }
                    else period = normal;
                    if (SetEvent(client, ready) < 0) return null;
                }
            }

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

    private enum ProbeOutcome { Compatible, Incompatible, InconclusiveBusy }

    private static bool HasOtherActiveSessions(Com endpoint)
    {
        try
        {
            uint self = (uint)Environment.ProcessId;
            bool other = false;
            Endpoints.VisitSessions(endpoint, (pid, state, _) =>
            {
                if (state == 1 && pid != self) other = true;
            });
            return other;
        }
        catch (COMException) { return false; }
    }

    // Two-stage behavioral verification:
    // Stage 1 (silent): uses AUDCLNT_BUFFERFLAGS_SILENT only (zero sound). Immediately catches
    //   0-packet broken virtual endpoints (e.g. Sonar) and compliant short-cadence endpoints (e.g. HDA).
    // Stage 2 (sub-audible -86 dBFS DC-balanced MLS pilot, ONLY when Stage 1 sees >= threshold
    //   packets on a quiet endpoint): avoids false negatives on drivers that coalesce 3 ms render
    //   into 10 ms loopback packets, and avoids false positives when another app is playing.
    private static ProbeOutcome VerifyShortPeriodLoopback(Com endpoint, Com renderClient, PcmFormat* format,
        EventWaitHandle renderReady, uint shortPeriod, uint normalPeriod)
    {
        Com? lbClient = null;
        Com? lbService = null;
        Com? renderService = null;
        using var lbReady = new AutoResetEvent(false);
        bool renderStarted = false;
        bool lbStarted = false;
        try
        {
            bool otherActive = HasOtherActiveSessions(endpoint);
            lbClient = Endpoints.Activate(endpoint, Endpoints.AudioClient);
            int hrLb = InitializeRaw(lbClient, format, LoopbackFlag, 0, null, lbReady);
            if (hrLb < 0) return ProbeOutcome.Compatible; // Endpoint cannot open loopback at all; don't block low latency.
            lbService = lbClient.Service(14, CaptureClient);
            if (lbClient.Call(10) < 0) return ProbeOutcome.Compatible;
            lbStarted = true;

            renderService = OpenRenderService(renderClient);
            uint cap = Capacity(renderClient);
            uint prime = Math.Min(cap, shortPeriod);
            if (prime == 0) return ProbeOutcome.Incompatible;
            Acquire(renderService, prime);
            Release(renderService, prime, 2); // AUDCLNT_BUFFERFLAGS_SILENT
            if (renderClient.Call(10) < 0) return ProbeOutcome.Incompatible;
            renderStarted = true;

            uint threshold = (shortPeriod + normalPeriod) / 2;
            int budgetMs = Math.Clamp((int)Math.Ceiling(shortPeriod * 4000d / format->Rate), 24, 42);
            WaitHandle[] waits = [lbReady, renderReady];
            int totalPackets = 0;
            bool sawNonSilentTraffic = false;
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
                    }
                }
                for (int k = 0; k < 16; k++)
                {
                    if (lbService.UInt32(5) == 0) break;
                    nint data = 0;
                    uint frames = 0, flags = 0;
                    ulong pos = 0, qpc = 0;
                    int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,uint*,uint*,ulong*,ulong*,int>)lbService.Slot(3))
                        (lbService.Handle, &data, &frames, &flags, &pos, &qpc);
                    if (hr != 0 || frames == 0) break;
                    totalPackets++;
                    if ((flags & 2) == 0 && data != 0 && format->Bits == 32)
                    {
                        var sp = new ReadOnlySpan<float>((void*)data, (int)Math.Min(frames * format->Channels, 64));
                        for (int i = 0; i < sp.Length; i++)
                            if (MathF.Abs(sp[i]) > 2e-4f) { sawNonSilentTraffic = true; break; }
                    }
                    ((delegate* unmanaged[Stdcall]<nint,uint,int>)lbService.Slot(4))(lbService.Handle, frames);
                    // Compliant endpoints switch loopback cadence to shortPeriod (< threshold).
                    if (frames < threshold) return ProbeOutcome.Compatible;
                }
            }

            if (totalPackets == 0) return ProbeOutcome.Incompatible;
            // Loopback delivered packets, all >= threshold. If loud traffic from another app is
            // already playing on this endpoint, don't risk an audible pilot or poison the cache.
            if (otherActive || sawNonSilentTraffic) return ProbeOutcome.InconclusiveBusy;

            // Stage 2: quiet endpoint delivered coalesced >= threshold packets. Confirm with a
            // -86 dBFS (5e-5f) DC-balanced alternating pilot that our short-period render reaches loopback.
            if (!TryDescribeMix(format, allowSurround: true, out PcmFormat desc) || desc.Tag != 3)
                return ProbeOutcome.Incompatible;

            const float pilotAmp = 5e-5f; // -86 dBFS, completely inaudible
            int ch = desc.Channels;
            int pilotBudgetMs = Math.Clamp((int)Math.Ceiling(normalPeriod * 3000d / format->Rate), 25, 40);
            double corrSum0 = 0, corrSum1 = 0, corrSum2 = 0, corrSum3 = 0;
            int capturedSamples = 0;
            watch.Restart();
            long writtenSample = 0;
            while (watch.ElapsedMilliseconds < pilotBudgetMs)
            {
                uint pad = Padding(renderClient);
                uint fill = Math.Min(cap > pad ? cap - pad : 0, shortPeriod);
                if (fill > 0)
                {
                    nint ptr = Acquire(renderService, fill);
                    var sp = new Span<float>((void*)ptr, (int)(fill * ch));
                    sp.Clear();
                    for (int i = 0; i < fill; i++, writtenSample++)
                    {
                        float v = ((writtenSample & 2) == 0 ? 1f : -1f) * pilotAmp;
                        sp[i * ch] = v;
                        if (ch > 1) sp[i * ch + 1] = v;
                    }
                    Release(renderService, fill, 0);
                }
                int remaining = Math.Max(1, pilotBudgetMs - (int)watch.ElapsedMilliseconds);
                WaitHandle.WaitAny(waits, Math.Min(8, remaining));
                for (int k = 0; k < 16; k++)
                {
                    if (lbService.UInt32(5) == 0) break;
                    nint data = 0;
                    uint frames = 0, flags = 0;
                    ulong pos = 0, qpc = 0;
                    int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,uint*,uint*,ulong*,ulong*,int>)lbService.Slot(3))
                        (lbService.Handle, &data, &frames, &flags, &pos, &qpc);
                    if (hr != 0 || frames == 0) break;
                    if ((flags & 2) == 0 && data != 0)
                    {
                        var sp = new ReadOnlySpan<float>((void*)data, (int)(frames * ch));
                        for (int i = 0; i < frames; i++)
                        {
                            float s = sp[i * ch];
                            int idx = capturedSamples++;
                            corrSum0 += s * (((idx & 2) == 0) ? 1d : -1d);
                            corrSum1 += s * ((((idx + 1) & 2) == 0) ? 1d : -1d);
                            corrSum2 += s * ((((idx + 2) & 2) == 0) ? 1d : -1d);
                            corrSum3 += s * ((((idx + 3) & 2) == 0) ? 1d : -1d);
                        }
                    }
                    ((delegate* unmanaged[Stdcall]<nint,uint,int>)lbService.Slot(4))(lbService.Handle, frames);
                }
            }
            if (capturedSamples >= 64)
            {
                double peakCorr = Math.Max(Math.Max(Math.Abs(corrSum0), Math.Abs(corrSum1)),
                    Math.Max(Math.Abs(corrSum2), Math.Abs(corrSum3))) / capturedSamples;
                if (peakCorr >= pilotAmp * 0.25) return ProbeOutcome.Compatible;
            }
            return ProbeOutcome.Incompatible;
        }
        catch (COMException) { return ProbeOutcome.Compatible; }
        finally
        {
            if (renderStarted)
            {
                try { renderClient.Call(11); renderClient.Call(12); } catch { }
            }
            renderReady.Reset();
            if (lbStarted && lbClient != null)
            {
                try { lbClient.Call(11); } catch { }
            }
            renderService?.Dispose();
            lbService?.Dispose();
            lbClient?.Dispose();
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
    {
        description = *format;
        if (format->Rate is < 8_000 or > 384_000) return false;
        uint mask = 0;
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
    int LegacyBufferRequestMs);
