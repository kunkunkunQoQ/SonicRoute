using System.Diagnostics;
using SonicRoute.Native.Audio;

internal static class WindowsLinkRenderChecks
{
    internal static string DescribePlayback(string endpoint)
    {
        using var mta = new MtaScope();
        using var devices = new Endpoints();
        using var device = devices.Open(endpoint);
        using var volume = Endpoints.Activate(device, Endpoints.VolumeInterface);
        var description = new List<string> { $"endpoint={Endpoints.ReadVolume(volume, true)}" };
        Endpoints.VisitSessions(device, (pid, state, control) =>
        {
            if (pid != Environment.ProcessId) return;
            using var identity = control.Query(Endpoints.SessionControl2);
            using var gain = control.Query(Endpoints.SimpleVolume);
            string id = Endpoints.SessionId(identity, instance: false);
            description.Add($"state={state} session={id[(id.LastIndexOf('%') + 1)..]} gain={Endpoints.ReadVolume(gain, false)}");
        });
        return string.Join(" | ", description);
    }

    internal static unsafe bool FixtureSessionMute(string endpoint, bool? mute = null)
    {
        if (!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "WindowsLinkChecks", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Launch the test apphost to keep its Windows audio session separate.");
        using var mta = new MtaScope();
        using var devices = new Endpoints();
        using var device = devices.Open(endpoint);
        using var manager = Endpoints.Activate(device, Endpoints.SessionManager);
        nint control = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint*, int>)manager.Slot(4))
            (manager.Handle, null, 0, &control), "Get fixture default session volume");
        using var volume = new Com(control);
        bool before = Endpoints.ReadVolume(volume, false).Muted;
        if (mute is { } value) Endpoints.SetMute(volume, false, value, Guid.Empty);
        return before;
    }

    internal static Task<float> MeasureToneAsync(string endpoint, int milliseconds) =>
        Task.Run(() => MeasureTone(endpoint, milliseconds));

    private static unsafe float MeasureTone(string endpoint, int milliseconds)
    {
        using var mta = new MtaScope();
        using var devices = new Endpoints();
        using var device = devices.Open(endpoint);
        using var client = Endpoints.Activate(device, Endpoints.AudioClient);
        using var ready = new AutoResetEvent(false);
        // The observer must stay outside the default session whose mute is being tested.
        Com.Check(SharedAudioBuffers.Initialize(client, PcmFormat.Stereo48Float(), 0x20000,
            500_000, Guid.NewGuid(), ready), "Initialize endpoint loopback");
        using var capture = client.Service(14, new("C8ADBD64-E71E-48a0-A4DE-185C395CD317"));
        Com.Check(client.Call(10), "Start endpoint loopback");
        var time = Stopwatch.StartNew();
        const int block = 480;
        const double angle = 2 * Math.PI * 400 / 48000;
        int frame = 0;
        double real = 0, imaginary = 0;
        float peak = 0;
        while (time.ElapsedMilliseconds < milliseconds)
        {
            ready.WaitOne(30);
            while (capture.UInt32(5) != 0)
            {
                nint buffer = 0;
                uint frames = 0, flags = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)capture.Slot(3))
                    (capture.Handle, &buffer, &frames, &flags, null, null);
                Com.Check(hr, "Read endpoint loopback");
                if (hr != 0) break;
                try
                {
                    if ((flags & 3) != 0 || buffer == 0) { frame = 0; real = imaginary = 0; continue; }
                    var samples = new ReadOnlySpan<float>((void*)buffer, checked((int)frames * 2));
                    for (int i = 0; i < samples.Length; i += 2)
                    {
                        float sample = (samples[i] + samples[i + 1]) * .5f;
                        real += sample * Math.Cos(angle * frame);
                        imaginary += sample * Math.Sin(angle * frame);
                        if (++frame < block) continue;
                        peak = Math.Max(peak, (float)(2 * Math.Sqrt(real * real + imaginary * imaginary) / block));
                        frame = 0;
                        real = imaginary = 0;
                    }
                }
                finally
                {
                    Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)capture.Slot(4))(capture.Handle, frames),
                        "Release endpoint loopback");
                }
            }
        }
        Com.Check(client.Call(11), "Stop endpoint loopback");
        return peak;
    }
}
