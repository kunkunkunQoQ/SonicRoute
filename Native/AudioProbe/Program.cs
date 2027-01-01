using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using SonicRoute.Native.Audio;

internal static class Program
{
    private static int _failed;
    private static int _skipped;
    private static void Pass(string group,string details) => Console.WriteLine($"PASS {group} {details}");
    private static void Skip(string group,string details) { _skipped++; Console.WriteLine($"PENDING {group} {details}"); }
    private static void Case(string group,Action action)
    {
        try { action(); }
        catch (Exception ex) { _failed++; Console.WriteLine($"FAIL {group} hr=0x{ex.HResult:X8} {ex}"); }
    }
    private static void Require(bool result,string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private static int Main(string[] args)
    {
        try
        {
            using var mta = new MtaScope();
            if (args.FirstOrDefault() == "--source")
                return RunSource(args.Length >= 2 ? Math.Clamp(int.Parse(args[1]), 1, 512) : 16,
                    args.ElementAtOrDefault(2), args.Length >= 4 ? Math.Clamp(int.Parse(args[3]), 1, 86400) : 12);
            using (var devices = new Endpoints())
            {
                if (args.FirstOrDefault() == "--watch")
                {
                    int seconds = args.Length == 2 ? Math.Clamp(int.Parse(args[1]),1,300) : 20;
                    var events = new Notice();
                    using (Subscription.ForDevices(devices.Enumerator,events))
                    {
                        Console.WriteLine("READY hardware device notice window");
                        Thread.Sleep(TimeSpan.FromSeconds(seconds));
                    }
                    Console.WriteLine($"WATCH callbackCount={events.Count} added={events.Added} removed={events.Removed} stateChanges={events.StateChanges}");
                    return events.Added + events.Removed + events.StateChanges > 0 ? 0 : 2;
                }
                Console.WriteLine($"RUN AudioProbe os={Environment.OSVersion.Version} arch={RuntimeInformation.ProcessArchitecture} dynamicCode={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported} process={Environment.ProcessId}");
                if (args.FirstOrDefault() == "--process-loopback-compat")
                {
                    Case("process-loopback-compat", () => CheckProcessLoopback(devices, args.ElementAtOrDefault(1)));
                    Case("cancelled-activation", TestCancelledActivation);
                    devices.Dispose();
                    Case("dispose", () => Require(Com.Owners == 0, "unbalanced native interface owners"));
                    return _failed == 0 ? 0 : 1;
                }
                if (args.FirstOrDefault() == "--stream-metrics")
                {
                    Case("process-loopback-fanout",() => CaptureAndForward(devices,true));
                    Case("cancelled-activation",TestCancelledActivation);
                    devices.Dispose();
                    Case("dispose",() => { Require(Com.Owners == 0,"unbalanced owners"); Pass("dispose","remaining=0"); });
                    Console.WriteLine($"RESULT failed={_failed} pending={_skipped}");
                    return _failed == 0 ? 0 : 1;
                }
                bool sameValue = args.Contains("--same-value",StringComparer.Ordinal);
                foreach (Flow flow in Enum.GetValues<Flow>())
                {
                    Case($"endpoints-{flow}",() => Inspect(devices,flow,sameValue));
                    Case($"app-routes-{flow}",() => CheckRouting(devices,flow));
                }
                Case("device-callback",() => TestDeviceCallback(devices));
                Case("own-session",() => TestSession(devices));
                Case("process-loopback-fanout",() => CaptureAndForward(devices));
                Case("cancelled-activation",TestCancelledActivation);
                Skip("physical-device-change","current devices preserved; no manual unplug or replug");
                Skip("different-system-default-and-master-level","existing device routes and global volume preserved; same-value writes only");
            }
            Case("dispose",() => { Require(Com.Owners == 0,"unbalanced native interface owners"); Pass("dispose","owned wrappers remaining=0"); });
            Console.WriteLine($"RESULT failed={_failed} pending={_skipped}");
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex) { Console.WriteLine($"FATAL {ex}"); return 1; }
    }

    private static void Inspect(Endpoints devices,Flow flow,bool sameValue)
    {
        var rows = devices.Active(flow);
        Pass($"enumerate-{flow}",$"active={rows.Length} friendlyNames={rows.Count(r => r.Name.Length != 0)}");
        foreach (var role in Enum.GetValues<Role>())
        {
            using var device = devices.Default(flow,role);
            string id = Endpoints.Id(device);
            Require(rows.Any(x => x.Id.Equals(id,StringComparison.OrdinalIgnoreCase)),"default missing from active list");
            if (sameValue && role != Role.Communications)
            {
                using var beforeWrite = devices.Default(flow,role);
                Require(Endpoints.Id(beforeWrite) == id,"default changed concurrently; cancelling write");
                Endpoints.SetDefault(id,role);
                using var after = devices.Default(flow,role);
                Require(Endpoints.Id(after) == id,"default same-ID readback mismatch");
            }
            Pass($"default-{flow}-{role}",sameValue && role != Role.Communications ? "same-ID write and readback" : "read-only");
        }
        using var def = devices.Default(flow,Role.Multimedia);
        using var volume = Endpoints.Activate(def,Endpoints.VolumeInterface);
        var before = Endpoints.ReadVolume(volume,true);
        Require(before.Level >= 0 && before.Level <= 1,"volume out of range");
        var sink = new Notice();
        using (Subscription.ForEndpoint(volume,sink))
        {
            if (sameValue)
            {
                var context = Guid.NewGuid();
                Require(Endpoints.ReadVolume(volume,true) == before,"volume changed concurrently; cancelling write");
                Endpoints.SetVolume(volume,true,before.Level,context);
                Require(Endpoints.ReadVolume(volume,true) == before,"volume changed concurrently; cancelling mute write");
                Endpoints.SetMute(volume,true,before.Muted,context);
                Require(Endpoints.ReadVolume(volume,true) == before,"endpoint state changed");
            }
        }
        Pass($"endpoint-volume-{flow}",$"level={before.Level:R} mute={before.Muted} same-value-write={sameValue} notices={sink.Count} registered-and-unregistered=true");
        if (flow == Flow.Render)
        {
            int sessions = 0;
            foreach (var endpoint in rows)
            {
                using var device = devices.Open(endpoint.Id);
                sessions += Endpoints.Sessions(device).Count;
            }
            Pass("render-sessions",$"count={sessions} endpoints={rows.Length}");
        }
    }

    private static void CheckRouting(Endpoints devices,Flow flow)
    {
        uint pid = (uint)Environment.ProcessId;
        using var device = devices.Default(flow,Role.Multimedia);
        using var policy = new Policy();
        string defaultId = Endpoints.Id(device);
        string target = devices.Active(flow).Select(endpoint => endpoint.Id)
            .FirstOrDefault(id => !string.Equals(defaultId,id,StringComparison.OrdinalIgnoreCase)) ?? defaultId;
        string full = Policy.FullId(target,flow);
        foreach (Role role in new[] {Role.Console,Role.Multimedia})
        {
            string? previous = policy.Read(pid,flow,role);
            bool written = false;
            try
            {
                policy.Write(pid,flow,role,full);
                written = true;
                Require(string.Equals(policy.Read(pid,flow,role),full,StringComparison.OrdinalIgnoreCase),"per-application route mismatch");
            }
            finally
            {
                if (written && string.Equals(policy.Read(pid,flow,role),full,StringComparison.OrdinalIgnoreCase))
                    policy.Write(pid,flow,role,previous);
            }
            Require(string.Equals(policy.Read(pid,flow,role),previous,StringComparison.OrdinalIgnoreCase),"per-application route restoration mismatch");
            Pass($"app-route-{flow}-{role}",$"own PID write/read/compare-and-restore targetDifferentFromSystemDefault={defaultId != target}");
        }
    }

    private static unsafe void TestDeviceCallback(Endpoints devices)
    {
        var sink = new Notice();
        nint callback = (nint)ComInterfaceMarshaller<IDeviceNotifications>.ConvertToUnmanaged(sink);
        try
        {
            using (Subscription.ForDevices(devices.Enumerator,sink))
            {
                // Hold an explicit OS-equivalent reference for deterministic late delivery.
                ((delegate* unmanaged[Stdcall]<nint,nint,int>)Com.Slot(callback,4))(callback,0);
                Require(sink.Count >= 1,"native-to-managed callback was not observed");
            }
            int count = sink.Count;
            ((delegate* unmanaged[Stdcall]<nint,nint,int>)Com.Slot(callback,5))(callback,0);
            Require(sink.Count == count && sink.Late >= 1,"late device callback accepted after unregistration");
            Pass("device-notifications","actual system register/unregister; injected ABI add/remove with late delivery safely rejected; hardware event not generated");
        }
        finally { Com.Release(callback); }
    }

    private static void TestSession(Endpoints devices)
    {
        using var endpoint = devices.Default(Flow.Render,Role.Multimedia);
        using var render = new PcmRender(endpoint,Guid.NewGuid());
        render.Write(new short[960]);
        render.Start();
        using var volume = render.GetSimpleVolume();
        using var control = render.GetControl();
        var before = Endpoints.ReadVolume(volume,false);
        var context = Guid.NewGuid();
        var changed = new Notice();
        float target = before.Level > .5f ? .37f : .67f;
        bool muteChanged = false, volumeChanged = false;
        using (Subscription.ForSession(control,changed))
        {
            try
            {
                int previous = changed.Count;
                Endpoints.SetVolume(volume,false,target,context);
                volumeChanged = true;
                Require(changed.WaitForNext(previous,TimeSpan.FromSeconds(3)),"missing real session volume callback");
                previous = changed.Count;
                Endpoints.SetMute(volume,false,!before.Muted,context);
                muteChanged = true;
                Require(changed.WaitForNext(previous,TimeSpan.FromSeconds(3)),"missing real session mute callback");
                var current = Endpoints.ReadVolume(volume,false);
                Require(Math.Abs(current.Level-target) < .001 && current.Muted != before.Muted,"own session readback");
                Require(Endpoints.Sessions(endpoint).Any(x => x.ProcessId == Environment.ProcessId),"own session not enumerated");
            }
            finally
            {
                var current = Endpoints.ReadVolume(volume,false);
                if (muteChanged && current.Muted != before.Muted) Endpoints.SetMute(volume,false,before.Muted,context);
                if (volumeChanged && Math.Abs(current.Level-target) < .001) Endpoints.SetVolume(volume,false,before.Level,context);
            }
        }
        Require(Endpoints.ReadVolume(volume,false) == before,"own session state restoration");
        Pass("own-session",$"discovered=true changedVolume=true changedMute=true callbacks={changed.Count} restored=true");
    }

    private static void TestCancelledActivation()
    {
        using var cancelled = new CancellationTokenSource();
        var observer = new LoopbackCompletion();
        var delay = new DelayedDelivery(observer);
        using var operation = ProcessCapture.Begin((uint)Environment.ProcessId,delay);
        try
        {
            delay.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            cancelled.Cancel();
            try { using var unexpected = observer.Take(TimeSpan.FromSeconds(5),cancelled.Token); throw new InvalidOperationException("cancelled wait returned a client"); }
            catch (OperationCanceledException) { observer.Abandon(); }
        }
        finally { delay.Resume.TrySetResult(); }
        observer.Completed.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Require(observer.LateResultReleased,"late IAudioClient result was not released");
        Pass("activation-race","real OS completion, test gate deferred delivery until cancelled wait abandoned; late owned IAudioClient released");
    }

    private static int RunSource(int level, string? endpointId, int durationSeconds)
    {
        try
        {
            Console.InputEncoding = new System.Text.UTF8Encoding(false);
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        }
        catch { }
        using var endpoints = new Endpoints();
        const int framesPerChunk = 4800; // 100 ms at 48 kHz; exact integer cycles (40) of 400 Hz
        short[] tone = new short[framesPerChunk * 2];
        for (int i = 0; i < tone.Length; i += 2)
        {
            // Identifiable low-level 400 Hz signal, emitted by this disposable test session.
            tone[i] = tone[i + 1] = (short)(level * Math.Sin(2 * Math.PI * 400 * (i / 2) / 48000));
        }
        var deadline = Stopwatch.StartNew();
        string? policyTarget = null;
        do
        {
            string? selected = policyTarget ?? endpointId;
            using var endpoint = string.IsNullOrEmpty(selected)
                ? endpoints.Default(Flow.Render, Role.Multimedia) : endpoints.Open(selected);
            using var render = new PcmRender(endpoint, Guid.NewGuid());
            int phaseFrame = 0;
            void WriteContinuous()
            {
                ReadOnlySpan<short> tail = tone.AsSpan(phaseFrame * 2);
                int written = render.Write(tail);
                if (written > 0)
                {
                    phaseFrame = (phaseFrame + written) % framesPerChunk;
                    if (phaseFrame == 0 && written < tail.Length / 2) return;
                }
            }
            WriteContinuous();
            render.Start();
            Console.WriteLine(policyTarget == null ? "READY" : "ACTIVE " + Endpoints.Id(endpoint));
            Console.Out.Flush();
            // EOF and legacy callers' 'stop' command both end playback.
            var input = Task.Run(Console.ReadLine);
            while (!input.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(durationSeconds))
            {
                render.BufferEvent.WaitOne(100);
                WriteContinuous();
            }
            string? cmd = input.IsCompleted ? input.Result?.Trim().TrimStart('\uFEFF') : null;
            if (!input.IsCompleted || cmd != "reopen-policy") break;
            using var policy = new Policy();
            string? saved = policy.Read((uint)Environment.ProcessId, Flow.Render, Role.Multimedia);
            var matched = string.IsNullOrEmpty(saved)
                ? null
                : endpoints.Active(Flow.Render)
                    .FirstOrDefault(device => string.Equals(Policy.FullId(device.Id, Flow.Render), saved, StringComparison.OrdinalIgnoreCase));
            if (matched == null)
            {
                Console.Error.WriteLine($"AudioProbe reopen-policy could not match saved policy '{saved ?? "<none>"}' to any active render endpoint.");
                return 2;
            }
            policyTarget = matched.Id;
        } while (deadline.Elapsed < TimeSpan.FromSeconds(durationSeconds));
        return 0;
    }

    private static void CheckProcessLoopback(Endpoints devices, string? endpointName)
    {
        Require(ProcessLoopbackSupport.MinimumBuild == 19041 && ProcessLoopbackSupport.CanAttempt(), "19041 eligibility");
        Require(!ProcessLoopbackSupport.IsUnsupported(unchecked((int)0x80070005)) &&
            !ProcessLoopbackSupport.IsUnsupported(unchecked((int)0x88890004)) &&
            !ProcessLoopbackSupport.IsUnsupported(new TimeoutException()), "target and endpoint failures are retryable");
        Span<short> converted = stackalloc short[5];
        ProcessLoopbackSupport.FloatToPcm16([float.NegativeInfinity, -.5f, float.NaN, .5f, float.PositiveInfinity], converted);
        ReadOnlySpan<short> expected = [short.MinValue, -16384, 0, 16384, short.MaxValue];
        Require(converted.SequenceEqual(expected), "float fallback normalization");

        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        info.ArgumentList.Add("--source");
        info.ArgumentList.Add("512");
        if (endpointName != null)
            info.ArgumentList.Add(devices.Active(Flow.Render).Single(endpoint =>
                endpoint.Name.Contains(endpointName, StringComparison.OrdinalIgnoreCase)).Id);

        using var source = Process.Start(info) ?? throw new InvalidOperationException("Could not start PCM fixture.");
        try
        {
            Require(source.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == "READY",
                "PCM fixture did not open");
            var time = Stopwatch.StartNew();
            using var capture = new ProcessCapture((uint)source.Id, Guid.NewGuid(), CancellationToken.None);
            capture.Start();
            int peak = 0;
            PcmPacket observe = pcm =>
            {
                foreach (short sample in pcm) peak = Math.Max(peak, Math.Abs((int)sample));
            };
            // Ignore the audio engine's least-significant-bit dither.
            while (peak < 64 && time.Elapsed < TimeSpan.FromSeconds(5))
                if (capture.WaitForPacket(200)) capture.Drain(observe);
            Require(peak >= 64, "The real capture must deliver the fixture's PCM");
            Pass("capture", $"peak={peak} eventDriven={capture.EventDriven} requestToSignalMs={time.Elapsed.TotalMilliseconds:F2}");

            var missing = new EntryPointNotFoundException();
            Require(ProcessLoopbackSupport.IsUnsupported(missing), "missing export is distinguished");
            _ = ProcessLoopbackSupport.ReportUnavailable(missing, excludeProcessTree: false);
            Require(ProcessLoopbackSupport.CanAttempt(), "PCM proof survives a later failure");
            _ = ProcessLoopbackSupport.ReportUnavailable(missing, excludeProcessTree: true);
            Require(!ProcessLoopbackSupport.CanAttempt(excludeProcessTree: true) && ProcessLoopbackSupport.CanAttempt(),
                "capture mode eligibility is independent");
            Pass("capability", "unsupported HRESULT policy and explicit float fallback conversion");
        }
        finally
        {
            if (!source.HasExited)
            {
                source.StandardInput.Close();
                if (!source.WaitForExit(3000)) { source.Kill(); source.WaitForExit(); }
            }
        }
    }

    private static void CaptureAndForward(Endpoints devices,bool sampleMetrics = false)
    {
        string binary = Environment.ProcessPath!;
        using var source = Process.Start(new ProcessStartInfo(binary,"--source") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("could not launch test source");
        var outputs = new List<PcmRender>();
        try
        {
            Require(source.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult() == "READY","own test source did not start");
            var all = devices.Active(Flow.Render);
            foreach (var endpoint in all)
            {
                if (outputs.Count == 2) break;
                try
                {
                    using var target = devices.Open(endpoint.Id);
                    var output = new PcmRender(target,Guid.NewGuid());
                    try { output.Start(); outputs.Add(output); }
                    catch { output.Dispose(); throw; }
                }
                catch (COMException ex)
                {
                    Console.WriteLine($"DETAIL renderer-open hr=0x{ex.HResult:X8}");
                }
            }
            Require(outputs.Count > 0,"no active output could render");
            var request = Stopwatch.StartNew();
            using var capture = new ProcessCapture((uint)source.Id,Guid.NewGuid(),CancellationToken.None);
            int nonzero = 0, packets = 0, frames = 0, peak = 0;
            using var process = Process.GetCurrentProcess();
            long[] written = new long[outputs.Count], nonSilentPackets = new long[outputs.Count];
            long[] perPacketTicks = new long[16384];
            long firstPacket = 0, firstSignal = 0, firstWrite = 0;
            var duration = new Stopwatch();
            PcmPacket forward = samples =>
            {
                    long begin = Stopwatch.GetTimestamp();
                    if (firstPacket == 0) firstPacket = request.ElapsedTicks;
                    packets++;
                    frames += samples.Length/2;
                    bool signal = false;
                    foreach (var sample in samples)
                    {
                        if (sample != 0) { nonzero++; signal = true; }
                        peak = Math.Max(peak,Math.Abs((int)sample));
                    }
                    if (signal && firstSignal == 0) firstSignal = request.ElapsedTicks;
                    for (int i=0; i<outputs.Count; i++)
                    {
                        int sent = outputs[i].Write(samples);
                        written[i] += sent;
                        if (signal && sent > 0) nonSilentPackets[i]++;
                    }
                    if (signal && firstWrite == 0 && nonSilentPackets[^1] != 0) firstWrite = request.ElapsedTicks;
                    if (packets <= perPacketTicks.Length) perPacketTicks[packets-1] = Stopwatch.GetTimestamp() - begin;
            };
            double initializedMs = request.Elapsed.TotalMilliseconds;
            Console.WriteLine($"ACTIVE parentPid={Environment.ProcessId} sourcePid={source.Id} expectedWindowSeconds={(sampleMetrics ? 6 : 2)} method=event-driven-preferred");
            Console.Out.Flush();
            TimeSpan cpuBefore = process.TotalProcessorTime;
            capture.Start();
            long startTicks = request.ElapsedTicks;
            long allocationBefore = GC.GetAllocatedBytesForCurrentThread();
            duration.Start();
            while (duration.Elapsed < TimeSpan.FromSeconds(sampleMetrics ? 6 : 2))
            {
                if (capture.WaitForPacket(250)) capture.Drain(forward);
            }
            long elapsed = duration.ElapsedMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
            process.Refresh();
            TimeSpan cpu = process.TotalProcessorTime - cpuBefore;
            var drain = Stopwatch.StartNew();
            foreach (var output in outputs)
                while (output.Padding > 0 && drain.Elapsed < TimeSpan.FromMilliseconds(500)) output.BufferEvent.WaitOne(30);
            uint[] padding = outputs.Select(output => output.Padding).ToArray();
            Console.WriteLine($"MEASURE loopback pid={source.Id} ms={elapsed} packets={packets} frames={frames} nonzero={nonzero} peak={peak} distinctEndpoints={outputs.Count} framesSubmitted={string.Join(',',written)} packetsWithSignalSubmitted={string.Join(',',nonSilentPackets)} remainingEndpointFrames={string.Join(',',padding)} consumerCpuMs={cpu.TotalMilliseconds:F3} dispatchThreadAllocatedBytes={allocated}");
            int timingCount = Math.Min(packets,perPacketTicks.Length);
            if (timingCount > 0)
            {
                Array.Sort(perPacketTicks,0,timingCount);
                double ms = 1000.0 / Stopwatch.Frequency;
                Console.WriteLine($"TIMING eventDriven={capture.EventDriven} initializeMs={initializedMs:F3} startToFirstPacketMs={(firstPacket-startTicks)*ms:F3} requestToFirstNonzeroMs={firstSignal*ms:F3} requestToFirstNonzeroFanoutMs={firstWrite*ms:F3} packetPathP50Ms={perPacketTicks[(timingCount-1)/2]*ms:F3} packetPathP99Ms={perPacketTicks[(int)Math.Ceiling(timingCount*.99)-1]*ms:F3}");
            }
            Require(nonzero > 0 && nonSilentPackets.All(count => count > 0),"non-silent end-to-end frames missing");
            Require(written.All(value => value == frames),"a sink did not accept every source frame in this run");
            Require(padding.All(value => value == 0),"the engine did not consume all submitted frames");
            Pass("wasapi-forward","own separate source PID; process-only PCM consumed by endpoint engines");
            if (outputs.Count < 2) Skip("multi-output","fewer than two usable endpoints");
            else Pass("multi-output","same captured PCM written to two distinct render clients; physical listening not measured");
            capture.Dispose();
            if (sampleMetrics) CheckNonEventFallback((uint)source.Id);
        }
        finally
        {
            foreach (var output in outputs) output.Dispose();
            try { source.StandardInput.WriteLine("stop"); source.StandardInput.Close(); } catch (IOException) {}
            if (!source.WaitForExit(15_000)) throw new TimeoutException("owned temporary playback fixture did not exit");
        }
    }

    private static void CheckNonEventFallback(uint sourcePid)
    {
        using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var fallback = new ProcessCapture(sourcePid,Guid.NewGuid(),cancelled.Token,preferEvents:false);
        fallback.Start();
        int nonzero = 0;
        PcmPacket inspect = samples => { foreach (short sample in samples) if (sample != 0) nonzero++; };
        while (nonzero == 0)
        {
            fallback.WaitForPacket(100);
            fallback.Drain(inspect);
        }
        cancelled.Cancel();
        try { fallback.WaitForPacket(Timeout.Infinite); throw new InvalidOperationException("fallback wait ignored cancellation"); }
        catch (OperationCanceledException) { }
        Pass("non-event-fallback",$"forced real 20 ms non-event initialization, 10 ms active-only fallback, nonzeroSamples={nonzero}, cancelled infinite-deadline wait handled");
    }
}
