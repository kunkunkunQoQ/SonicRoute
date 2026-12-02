using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

// Shared-mode format negotiation and buffer ownership for all Windows renderers.
internal static unsafe class SharedAudioBuffers
{
    private const uint PcmConversion = 0x88000000u;
    private const uint EventCallback = 0x00040000u;
    private static readonly Guid RenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid AudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00AA00389B71");

    internal static int Initialize(Com client, PcmFormat format, uint flags, long duration,
        Guid? session, EventWaitHandle? ready, bool autoConvert = true)
    {
        Guid id = session.GetValueOrDefault();
        int hr = ((delegate* unmanaged[Stdcall]<nint,int,uint,long,long,PcmFormat*,Guid*,int>)client.Slot(3))
            (client.Handle, 0, flags | (autoConvert ? PcmConversion : 0u) | (ready == null ? 0u : EventCallback),
                duration, 0, &format, session.HasValue ? &id : null);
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

    internal static Com OpenSharedRender(Com endpoint, PcmFormat requested, bool preferMix, Guid? session,
        EventWaitHandle ready, int periodFloorMs, ReadOnlySpan<int> fallbackMs, out RenderStreamFormat settings)
    {
        using var query = Endpoints.Activate(endpoint, Endpoints.AudioClient);
        long normal = DefaultPeriod(query);
        Guid id = session.GetValueOrDefault();
        Guid* idPtr = session.HasValue ? &id : null;
        nint mix = 0;
        int lastError;
        try
        {
            if (preferMix)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,int>)query.Slot(8))(query.Handle, &mix);
                if (hr >= 0 && mix != 0 && TryDescribeStereo((PcmFormat*)mix, out PcmFormat native))
                {
                    var output = TryLowLatency(endpoint, (PcmFormat*)mix, idPtr, ready, periodFloorMs, out uint period);
                    if (output != null)
                    {
                        settings = new(native, period, true, 0);
                        return output;
                    }
                }
            }

            var compatible = TryLowLatency(endpoint, &requested, idPtr, ready, periodFloorMs, out uint compatiblePeriod);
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

    private static Com? TryLowLatency(Com endpoint, PcmFormat* format, Guid* session, EventWaitHandle ready,
        int periodFloorMs, out uint period)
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
            hr = InitializeLowLatency(client, format, period, session);
            if (hr < 0)
            {
                // Periods can be locked by another client. Read the engine's active period
                // and retry on a fresh IAudioClient, including after a failed initialization.
                uint active = CurrentPeriod(client, format->Rate);
                uint retry = active != 0 && active != period ? active : normal;
                if (retry == period || retry < minimum || retry > maximum || retry % quantum != 0) return null;
                client.Dispose();
                using var fresh = Endpoints.Activate(endpoint, Endpoints.AudioClient);
                client = fresh.TryQuery(AudioClient3);
                if (client == null || InitializeLowLatency(client, format, retry, session) < 0) return null;
                period = retry;
            }
            if (SetEvent(client, ready) < 0) return null;
            var accepted = client;
            client = null;
            return accepted;
        }
        finally { client?.Dispose(); }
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

    private static bool TryDescribeStereo(PcmFormat* format, out PcmFormat description)
    {
        description = *format;
        if (format->Channels != 2 || format->Rate is < 8_000 or > 384_000) return false;
        if (format->Tag == 0xfffe && format->Extra >= 22)
        {
            byte* extension = (byte*)format + sizeof(PcmFormat);
            // Preserve layouts with nonstandard channel masks through the Windows mixer.
            uint mask = UnsafeReadChannelMask(extension);
            if (mask is not (0 or 3)) return false;
            Guid subtype = *(Guid*)(extension + 6);
            description.Tag = subtype == FloatSubtype ? (ushort)3 : subtype == PcmSubtype ? (ushort)1 : (ushort)0;
            if (*(ushort*)extension != format->Bits) return false;
        }
        return (description.Tag, description.Bits, description.Alignment) is (1, 16, 4) or (3, 32, 8);
    }

    private static uint UnsafeReadChannelMask(byte* extension) =>
        System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(extension + 2);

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
