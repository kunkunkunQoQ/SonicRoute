#if SONICROUTE_PHONE
using System.Buffers;
using SonicRoute.AirPlay;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

// The capture worker owns COM, the WASAPI client and the monitor lease on one MTA thread.
internal sealed unsafe class BluetoothCapture : AudioStream
{
    private readonly PcmFormat _format;

    internal BluetoothCapture(Com endpoint)
    {
        try
        {
            _format = PcmFormat.Stereo48Float();
            Client = Endpoints.Activate(endpoint, Endpoints.AudioClient);
            int result = SharedAudioBuffers.Initialize(Client, _format, 0, 0, null, BufferEvent);
            if (result < 0 && ProcessLoopbackSupport.IsFormatRejection(result))
            {
                Client.Dispose();
                Client = Endpoints.Activate(endpoint, Endpoints.AudioClient);
                _format = PcmFormat.Stereo48();
                _format.Rate = 44100;
                _format.AverageBytes = _format.Rate * _format.Alignment;
                result = SharedAudioBuffers.Initialize(Client, _format, 0, 0, null, BufferEvent);
            }
            Com.Check(result, "IAudioClient.Initialize Bluetooth capture");
            Service = Client.Service(14, new("C8ADBD64-E71E-48a0-A4DE-185C395CD317"));
        }
        catch { Dispose(); throw; }
    }

    internal void Pump(AirPlayAudioOutput output, CancellationToken token)
    {
        WaitHandle[] waits = [token.WaitHandle, BufferEvent];
        using var priority = AudioThreadPriority.Enter();
        while (WaitHandle.WaitAny(waits) == 1)
        {
            while (!token.IsCancellationRequested && Service!.UInt32(5) != 0)
                ReadPacket(output);
        }
    }

    private void ReadPacket(AirPlayAudioOutput output)
    {
        var reader = Service!;
        nint data = 0;
        uint frames = 0, flags = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)reader.Slot(3))
            (reader.Handle, &data, &frames, &flags, null, null);
        Com.Check(result, "IAudioCaptureClient.GetBuffer (Bluetooth)");
        if (result == 0x08890001) return; // AUDCLNT_S_BUFFER_EMPTY
        try
        {
            if (frames == 0) return;
            if (frames > _format.Rate) throw new InvalidDataException("Unexpected Bluetooth capture packet size.");
            const int chunkFrames = 4096; // Match the shared renderer's 44.1 kHz resampler.
            int channels = _format.Channels;
            for (int offset = 0; offset < frames; offset += chunkFrames)
            {
                int samples = Math.Min(chunkFrames, (int)frames - offset) * channels;
                bool silent = (flags & 2) != 0;
                if (!silent && data == 0) throw new InvalidDataException("Missing Bluetooth capture samples.");
                if (_format.Tag == 3 && !silent)
                {
                    output.Write(new ReadOnlySpan<float>((float*)data + offset * channels, samples), (int)_format.Rate);
                    continue;
                }
                float[] rented = ArrayPool<float>.Shared.Rent(samples);
                try
                {
                    Span<float> block = rented.AsSpan(0, samples);
                    if (silent) block.Clear();
                    else
                    {
                        var pcm = new ReadOnlySpan<short>((short*)data + offset * channels, samples);
                        for (int i = 0; i < samples; i++) block[i] = pcm[i] * (1f / 32768);
                    }
                    output.Write(block, (int)_format.Rate);
                }
                finally { ArrayPool<float>.Shared.Return(rented); }
            }
        }
        finally
        {
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)reader.Slot(4))(reader.Handle, frames),
                "IAudioCaptureClient.ReleaseBuffer (Bluetooth)");
        }
    }
}
#endif
