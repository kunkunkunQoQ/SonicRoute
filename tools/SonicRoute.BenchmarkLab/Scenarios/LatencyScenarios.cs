using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Helpers;

namespace SonicRoute.BenchmarkLab.Scenarios;

/// <summary>
/// Reproducible End-to-End &amp; Staged Latency Scenarios with strict measurement provenance:
/// DirectEndToEnd vs InProcessTimestamp vs OsProxy vs CrossDeviceEstimated vs Unmeasured.
/// </summary>
public abstract class BaseLatencyScenario : BaseScenario
{
    public override TestCategory Category => TestCategory.Latency;
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.DirectEndToEnd;

    protected static double TicksToMs(long deltaTicks) => deltaTicks * 1000.0 / Stopwatch.Frequency;
}

public sealed class StartupUiLatencyScenario : BaseLatencyScenario
{
    public override string Id => "startup_ui_latency";
    public override string Name => "Startup, IPC & UI Action Latency";
    public override string Description => "Measures startup readiness latency (RulePipe, NativeControl, WaitForInputIdle proxy), NativeControl IPC RTT, and UI activation latency (when desktop interaction allowed).";
    public override BenchmarkModule Module => BenchmarkModule.Ui;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "startup", "ipc", "ui" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "IPC / UI 延迟采样次数" }
    };

    public override int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 5,
        TestProfile.Standard => 20,
        TestProfile.Full => 40,
        _ => 20
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int samples = Math.Max(3, ResolveIterations(context));
        var dispatch = new List<double>();
        int dispatchMisses = 0;
        double warmup = ResolveWarmup(context);
        var ruleReadyMs = new List<double>();
        var controlReadyMs = new List<double>();
        var trayReadyMs = new List<double>();
        var inputIdleMs = new List<double>();
        var ipcPingMs = new List<double>();
        var windowOpenMs = new List<double>();
        var windowFirstOpenMs = new List<double>();
        var windowWarmOpenMs = new List<double>();
        var panelToggleMs = new List<double>();
        var panelVisibleFirstMs = new List<double>();
        var panelVisibleWarmMs = new List<double>();
        var osdTriggerMs = new List<double>();
        int ipcDropped = 0, windowDropped = 0, panelDropped = 0, panelVisDropped = 0, osdDropped = 0;
        int panelWindowCountObserved = 0;
        var unmeasured = new List<string>();

        ProcessMetricSummary? finalMetrics = null;
        IReadOnlyList<ProcessSample> finalTimeseries = Array.Empty<ProcessSample>();

        {
            context.CancellationToken.ThrowIfCancellationRequested();
            using var sandbox = new SonicRouteSandbox();
            var control = sandbox.CreateControlClient(context.TargetExecutable);

            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, measureStartupLatency: true);
            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            double ruleMs = monitor.LaunchElapsedMs;
            ruleReadyMs.Add(ruleMs);

            var status = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            bool ctrlOk = status != null;
            double observedControlMs = monitor.LaunchElapsedMs;
            if (status?.TrayRegistered == true)
                trayReadyMs.Add(observedControlMs);
            await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
            monitor.Start();
            if (ctrlOk)
            {
                controlReadyMs.Add(observedControlMs);
                sandbox.MarkNativeControlAvailable();

                for (int k = 0; k < samples && !context.CancellationToken.IsCancellationRequested; k++)
                {
                    var (st, rtt) = await control.TryGetStatusAsync(monitor.ProcessId, context.CancellationToken).ConfigureAwait(false);
                    if (st != null) ipcPingMs.Add(rtt); else ipcDropped++;
                    if (st != null && WindowProbe.MeasureDispatch(st.Window, monitor.ProcessId) is double ms)
                        dispatch.Add(ms);
                    else dispatchMisses++;
                    await Task.Delay(20, context.CancellationToken).ConfigureAwait(false);
                }

                if (context.AllowDesktopInteraction)
                {
                    int uiCount = Math.Clamp(samples / 3, 2, 10);
                    for (int k = 0; k < uiCount && !context.CancellationToken.IsCancellationRequested; k++)
                    {
                        if (WindowProbe.FindMainWindow(monitor.ProcessId) != IntPtr.Zero) throw new InvalidOperationException("Main window was already visible before activation.");
                        var wsw = Stopwatch.StartNew();
                        var (actReply, _) = await control.SendControlAsync(monitor.ProcessId, "activate", null, context.CancellationToken).ConfigureAwait(false);
                        bool vis = actReply == "ok" && await WindowProbe.WaitForMainWindowAsync(monitor.Process, context.CancellationToken, 3000).ConfigureAwait(false);
                        wsw.Stop();
                        if (vis)
                        {
                            double ms = wsw.Elapsed.TotalMilliseconds;
                            windowOpenMs.Add(ms);
                            if (k == 0) windowFirstOpenMs.Add(ms); else windowWarmOpenMs.Add(ms);
                        }
                        else windowDropped++;
                        IntPtr hwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
                        if (hwnd != IntPtr.Zero) WindowProbe.TryCloseWindow(hwnd, monitor.ProcessId);
                        if (!await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken, 2000).ConfigureAwait(false))
                            throw new InvalidOperationException("Activation probe did not return to tray.");

                        var psw = Stopwatch.StartNew();
                        var (pReply, pMs) = await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
                        if (pReply == "ok") panelToggleMs.Add(pMs); else panelDropped++;
                        bool pVis = pReply == "ok" && await WindowProbe.WaitForQuickPanelAsync(monitor.Process, context.CancellationToken, 3000).ConfigureAwait(false);
                        psw.Stop();
                        if (pVis)
                        {
                            panelWindowCountObserved = Math.Max(panelWindowCountObserved, WindowProbe.FindQuickPanelWindows(monitor.ProcessId).Count);
                            double ms = psw.Elapsed.TotalMilliseconds;
                            if (k == 0) panelVisibleFirstMs.Add(ms); else panelVisibleWarmMs.Add(ms);
                        }
                        else panelVisDropped++;
                        await control.RequireOkAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
                        await WindowProbe.WaitForQuickPanelHiddenAsync(monitor.Process, context.CancellationToken, 2000).ConfigureAwait(false);

                        var (oReply, oMs) = await control.SendControlAsync(monitor.ProcessId, "osd", null, context.CancellationToken).ConfigureAwait(false);
                        if (oReply == "ok") osdTriggerMs.Add(oMs); else osdDropped++;
                    }
                }
                else
                {
                    unmeasured.Add("MainWindow open / QuickPanel / OSD visual latency skipped (pass --allow-desktop-interaction to measure).");
                }
            }
            else
            {
                unmeasured.Add("NativeControl IPC ping unavailable (target lacks SonicRoute 2.00+ NativeControl pipe).");
            }

            await monitor.CompleteObservationAsync(context.CancellationToken).ConfigureAwait(false);
            await monitor.WaitForStartupInputIdleAsync(300, context.CancellationToken).ConfigureAwait(false);
            if (monitor.StartupLatencyMs is double idle) inputIdleMs.Add(idle);
            finalMetrics = await monitor.StopAsync().ConfigureAwait(false);
            await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            finalTimeseries = monitor.Samples;
        }

        unmeasured.Add("GPU present / D2D first-rendered-frame photon latency (requires in-process DWM Present hook or high-speed camera).");

        var seriesList = new List<LatencySeries>
        {
            LatencySeries.FromSamples("Launch to RulePipe Ready", "Startup", ruleReadyMs, LatencyMeasurementMethod.DirectEndToEnd, notes: "Process.Start to verified RuleCommand named-pipe response."),
            LatencySeries.FromSamples("Launch to WaitForInputIdle", "StartupProxy", inputIdleMs, LatencyMeasurementMethod.OsProxy, droppedSamples: 1 - inputIdleMs.Count, notes: "Win32 WaitForInputIdle proxy; does not prove D2D first frame.")
        };
        if (controlReadyMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("Launch to NativeControl Ready", "Startup", controlReadyMs, LatencyMeasurementMethod.DirectEndToEnd, notes: "Process.Start to first verified status after RulePipe response. Upper observation bound, not independent pipe startup."));
        if (trayReadyMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("Launch to Tray Registered", "Startup", trayReadyMs, LatencyMeasurementMethod.DirectEndToEnd, notes: "Process.Start to verified NativeControl status reporting TrayRegistered=true."));
        if (ipcPingMs.Count > 0 || ipcDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("NativeControl Status IPC RTT", "ControlIPC", ipcPingMs, LatencyMeasurementMethod.DirectEndToEnd, ipcDropped, notes: "Named pipe request -> STA owner dispatch -> JSON status reply."));
        if (dispatch.Count + dispatchMisses > 0)
            seriesList.Add(LatencySeries.FromSamples("Host window WM_NULL RTT", "UIThread", dispatch, LatencyMeasurementMethod.OsProxy, dispatchMisses,
                notes: "SendMessageTimeout WM_NULL to verified host HWND and return. Separate from IPC serialization, excludes input queue, rendering and presentation."));
        if (windowOpenMs.Count > 0 || windowDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("MainWindow Activate to Visible HWND", "UIWindow", windowOpenMs, LatencyMeasurementMethod.OsProxy, windowDropped, notes: "NativeControl activate -> EnumWindows visible >=500x300 HWND proxy (2 ms hi-res poll)."));
        if (windowFirstOpenMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("MainWindow First Open to Visible HWND", "UIWindow", windowFirstOpenMs, LatencyMeasurementMethod.OsProxy, notes: "First lazy MainWindow creation & ShowWindow visible HWND."));
        if (windowWarmOpenMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("MainWindow Warm Reopen to Visible HWND", "UIWindow", windowWarmOpenMs, LatencyMeasurementMethod.OsProxy, notes: "Subsequent MainWindow reopen after hide/D2D resource release."));
        if (panelVisibleFirstMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("QuickPanel First Open to Visible HWND", "UIWindow", panelVisibleFirstMs, LatencyMeasurementMethod.OsProxy, notes: $"First lazy QuickPanel open to visible LayeredWindow HWND (observed visible panel windows: {panelWindowCountObserved})."));
        if (panelVisibleWarmMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("QuickPanel Warm Reopen to Visible HWND", "UIWindow", panelVisibleWarmMs, LatencyMeasurementMethod.OsProxy, panelVisDropped, notes: "Repeated QuickPanel toggle to visible LayeredWindow HWND (2 ms hi-res poll)."));
        if (panelToggleMs.Count > 0 || panelDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("QuickPanel Control IPC Dispatch RTT", "UIControl", panelToggleMs, LatencyMeasurementMethod.OsProxy, panelDropped, notes: "Control IPC Dispatch RTT for QuickPanel toggle."));
        if (osdTriggerMs.Count > 0 || osdDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("OSD Control IPC Dispatch RTT", "UIControl", osdTriggerMs, LatencyMeasurementMethod.OsProxy, osdDropped, notes: "Control IPC Dispatch RTT for OSD preview trigger."));

        const string primary = "NativeControl Status IPC RTT";
        bool complete = ipcPingMs.Count == samples && dispatch.Count == samples && windowDropped + panelDropped + osdDropped == 0;
        if (!complete) unmeasured.Add("Incomplete owner-thread IPC or window observations. No startup series substituted.");
        var report = new LatencyReport
        {
            PrimaryMetricName = primary,
            Series = seriesList,
            Stages = seriesList.Where(s => s.ValidSampleCount > 0).Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            UnmeasuredSegments = unmeasured,
            BottleneckSummary = BuildBottleneckNote(seriesList)
        };

        return BuildResult(context, finalMetrics?.DurationSeconds ?? 0, warmup, finalMetrics ?? new ProcessMetricSummary { MeasurementValid = false },
            finalTimeseries, new Dictionary<string, object> { ["LaunchIterations"] = 1, ["IpcSamples"] = ipcPingMs.Count, ["Requested"] = samples, ["QuickPanelVisibleWindows"] = panelWindowCountObserved },
            success: complete, errorMessage: complete ? null : "Incomplete status, window dispatch or requested desktop action evidence.",
            latency: report, state: complete ? ScenarioExecutionState.Completed : ScenarioExecutionState.EvidenceInsufficient);
    }

    private static string BuildBottleneckNote(List<LatencySeries> series) =>
        string.Join(" · ", series.Where(s => s.ValidSampleCount > 0 && s.Stage is "ControlIPC" or "UIThread" or "UIWindow")
            .Select(s => $"{s.Name} P50={s.P50:F2}ms (n={s.ValidSampleCount})"));
}

public sealed class VolumeRoutingLatencyScenario : BaseLatencyScenario
{
    public override string Id => "volume_routing_latency";
    public override string Name => "Volume Control, Audio Routing & Rule Execution Latency";
    public override string Description => "Measures true end-to-end volume effectiveness (verified via WASAPI ISimpleAudioVolume inside owned worker), coalesced volume flush, per-app route switch, device/session enumeration and readback overhead.";
    public override BenchmarkModule Module => BenchmarkModule.Audio;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "audio_render_endpoint" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "volume", "routing", "automation", "wasapi" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "音量/路由/规则执行延迟采样次数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = (context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints())
            .Where(e => e.Flow == "Render").ToList();
        if (endpoints.Count == 0)
            return UnsupportedResult(context, "No active render audio endpoint available.", "audio_render_endpoint");

        int iterations = Math.Max(5, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        var defaultEp = endpoints.FirstOrDefault(e => e.IsDefaultMultimedia) ?? endpoints[0];
        var routeTargets = endpoints.Where(e => !string.Equals(e.Id, defaultEp.Id, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.IsVirtualHint)
            .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (routeTargets.Count == 0) routeTargets = endpoints;

        double warmup = ResolveWarmup(context);

        long workerDurationMs = Math.Clamp((long)((warmup + iterations * 3.5 + 45.0) * 1000.0), 40_000L, 86_400_000L);
        using var worker = await IsolatedAudioSourceHandle.StartAsync(sandbox.CreateProbeExecutable(), workerDurationMs, 0.015f, token: context.CancellationToken).ConfigureAwait(false);
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        string pidStr = worker.ProcessId.ToString();
        var deviceEnumMs = new List<double>();
        var appEnumMs = new List<double>();
        var volumeE2eMs = new List<double>();
        var volumeAudioMs = new List<double>();
        var muteSessionMs = new List<double>();
        var muteAudioMs = new List<double>();
        var volumeFlushMs = new List<double>();
        var routeSwitchMs = new List<double>();
        var routeAudioArrivalMs = new List<double>();
        var volumeReadMs = new List<double>();
        int devDropped = 0, appDropped = 0, volDropped = 0, flushDropped = 0, routeDropped = 0;
        int volAudioDropped = 0, muteSessDropped = 0, muteAudioDropped = 0, routeAudioDropped = 0;

        using var defaultLoopback = new WasapiAudioHarness.LoopbackPulseDetector(defaultEp.Id, 0.002f);
        bool hasDefaultLoopback = await defaultLoopback.WaitReadyAsync(3000, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        var totalSw = Stopwatch.StartNew();

        for (int i = 0; i < iterations && !context.CancellationToken.IsCancellationRequested; i++)
        {
            // 1. Device enumeration latency
            var (dReply, dMs) = await control.SendControlAsync(monitor.ProcessId, "devices", new[] { "render" }, context.CancellationToken).ConfigureAwait(false);
            if (dReply.StartsWith('[') && dReply.Length > 2) deviceEnumMs.Add(dMs); else devDropped++;

            // 2. App session enumeration latency
            var (aReply, aMs) = await control.SendControlAsync(monitor.ProcessId, "apps", null, context.CancellationToken).ConfigureAwait(false);
            if (SonicRouteControlClient.HasSession(aReply, worker.ProcessId)) appEnumMs.Add(aMs); else appDropped++;

            // 3. Volume Control Effectiveness Latency (COM session readback + audio-plane loopback RMS confirmation)
            int targetVol = i % 2 == 0 ? 25 : 85;
            long readStart = Stopwatch.GetTimestamp();
            var initial = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
            if (initial != null) volumeReadMs.Add(Stopwatch.GetElapsedTime(readStart).TotalMilliseconds);
            if (initial != null && Math.Abs(initial.Value.Percent - targetVol) <= 10) targetVol = targetVol == 25 ? 85 : 25;
            float beforeRms = hasDefaultLoopback ? defaultLoopback.LastPacketRms : 0f;
            long volReqQpc = Stopwatch.GetTimestamp();
            if (hasDefaultLoopback && beforeRms > 0.001f)
            {
                bool steppingUp = initial.HasValue && targetVol > initial.Value.Percent;
                defaultLoopback.ArmRmsCondition(volReqQpc, rms => steppingUp ? rms >= beforeRms * 1.45f : rms <= beforeRms * 0.65f);
            }
            var vsw = Stopwatch.StartNew();
            var (vReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume", new[] { "render", pidStr, "level", targetVol.ToString() }, context.CancellationToken).ConfigureAwait(false);
            bool volConfirmed = false;
            if (initial.HasValue && IsVolumeWriteAccepted(vReply))
            {
                while (vsw.ElapsedMilliseconds < 1000)
                {
                    var actual = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
                    if (actual.HasValue && Math.Abs(actual.Value.Percent - targetVol) <= 1) { volConfirmed = true; break; }
                    await Task.Delay(2, context.CancellationToken).ConfigureAwait(false);
                }
            }
            vsw.Stop();
            if (volConfirmed) volumeE2eMs.Add(vsw.Elapsed.TotalMilliseconds); else volDropped++;
            if (hasDefaultLoopback && beforeRms > 0.001f)
            {
                long? audioQpc = await defaultLoopback.WaitForRmsConditionAsync(350, context.CancellationToken).ConfigureAwait(false);
                defaultLoopback.DisarmRmsCondition();
                if (audioQpc.HasValue && audioQpc.Value >= volReqQpc)
                    volumeAudioMs.Add(TicksToMs(audioQpc.Value - volReqQpc));
                else volAudioDropped++;
            }

            // 4. Coalesced volume-queue burst (15 rapid queued slider steps) + flush latency
            int queuedVol = i % 2 == 0 ? 55 : 75;
            var fqSw = Stopwatch.StartNew();
            bool queueAccepted = true;
            for (int step = 0; step < 15; step++)
            {
                int v = step == 14 ? queuedVol : 40 + (step * 3) % 45;
                var (vqReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume-queue", new[] { pidStr, v.ToString() }, context.CancellationToken).ConfigureAwait(false);
                bool okStep = vqReply == "ok" || (int.TryParse(vqReply.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int qVer) && qVer >= 0);
                if (!okStep) queueAccepted = false;
            }
            var (vfReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume-flush", null, context.CancellationToken).ConfigureAwait(false);
            fqSw.Stop();
            var flushed = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
            if (queueAccepted && vfReply == "ok" && flushed.HasValue && Math.Abs(flushed.Value.Percent - queuedVol) <= 1)
                volumeFlushMs.Add(fqSw.Elapsed.TotalMilliseconds);
            else flushDropped++;

            // 5. Mute / Unmute session & audio-plane latency (sample up to 10 mute/unmute pairs)
            if (i < Math.Min(iterations, 10))
            {
                foreach (bool wantMute in new[] { true, false })
                {
                    long mStart = Stopwatch.GetTimestamp();
                    if (hasDefaultLoopback)
                        defaultLoopback.ArmRmsCondition(mStart, rms => wantMute ? rms < 0.0005f : rms > 0.003f);
                    var (mReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume", new[] { "render", pidStr, "mute", wantMute ? "true" : "false" }, context.CancellationToken).ConfigureAwait(false);
                    bool mConfirmed = false;
                    var mSw = Stopwatch.StartNew();
                    if (IsVolumeWriteAccepted(mReply))
                    {
                        while (mSw.ElapsedMilliseconds < 1000)
                        {
                            var st = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
                            if (st.HasValue && st.Value.Muted == wantMute) { mConfirmed = true; break; }
                            await Task.Delay(2, context.CancellationToken).ConfigureAwait(false);
                        }
                    }
                    mSw.Stop();
                    if (mConfirmed) muteSessionMs.Add(mSw.Elapsed.TotalMilliseconds); else muteSessDropped++;
                    if (hasDefaultLoopback)
                    {
                        long? mAudioQpc = await defaultLoopback.WaitForRmsConditionAsync(350, context.CancellationToken).ConfigureAwait(false);
                        defaultLoopback.DisarmRmsCondition();
                        if (mAudioQpc.HasValue && mAudioQpc.Value >= mStart)
                            muteAudioMs.Add(TicksToMs(mAudioQpc.Value - mStart));
                        else muteAudioDropped++;
                    }
                    await Task.Delay(25, context.CancellationToken).ConfigureAwait(false);
                }
            }

            // 6. Per-app audio routing switch latency (non-default render endpoint, guaranteed restore)
            var ep = routeTargets[i % routeTargets.Count];
            double? routeMs = await control.MeasureRouteChangeAsync(monitor.Process, pidStr, ep.Id, context.CancellationToken).ConfigureAwait(false);
            if (routeMs.HasValue) routeSwitchMs.Add(routeMs.Value); else routeDropped++;
        }

        // 7. True Audio-Plane Native Route Switch Arrival (up to 6 trials: route -> worker stream reopen -> chirp confirmed on target loopback)
        if (routeTargets.Count > 0 && !string.Equals(routeTargets[0].Id, defaultEp.Id, StringComparison.OrdinalIgnoreCase))
        {
            var targetEp = routeTargets[0];
            using var targetLoopback = new WasapiAudioHarness.LoopbackPulseDetector(targetEp.Id, 0.002f);
            if (await targetLoopback.WaitReadyAsync(3000, context.CancellationToken).ConfigureAwait(false))
            {
                await worker.SetBaseAmplitudeAsync(0.0004f, context.CancellationToken).ConfigureAwait(false);
                await Task.Delay(40, context.CancellationToken).ConfigureAwait(false);
                int audioRouteTrials = Math.Min(6, iterations);
                for (int r = 0; r < audioRouteTrials && !context.CancellationToken.IsCancellationRequested; r++)
                {
                    int dir = r % 2 == 0 ? 1 : -1;
                    long startQpc = Stopwatch.GetTimestamp();
                    try
                    {
                        var (setReply, _) = await control.SendControlAsync(monitor.ProcessId, "route", [pidStr, "render", targetEp.Id], context.CancellationToken).ConfigureAwait(false);
                        if (setReply == "ok")
                        {
                            targetLoopback.Arm(startQpc, dir);
                            var reopened = await worker.ReopenStreamAsync(context.CancellationToken).ConfigureAwait(false);
                            if (reopened.HasValue && string.Equals(reopened.Value.EndpointId, targetEp.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                var emitted = await worker.EmitPulseDetailedAsync(dir, context.CancellationToken).ConfigureAwait(false);
                                var det = await targetLoopback.WaitForDetectionAsync(600, context.CancellationToken).ConfigureAwait(false);
                                if (emitted != null && det != null && det.OnsetQpc >= startQpc)
                                    routeAudioArrivalMs.Add(TicksToMs(det.OnsetQpc - startQpc));
                                else routeAudioDropped++;
                            }
                            else routeAudioDropped++;
                            targetLoopback.Disarm();
                        }
                        else routeAudioDropped++;
                    }
                    finally
                    {
                        await control.SendControlAsync(monitor.ProcessId, "route", [pidStr, "render", "default"], CancellationToken.None, 3000).ConfigureAwait(false);
                        await worker.ReopenStreamAsync(CancellationToken.None).ConfigureAwait(false);
                        await Task.Delay(40, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }

        await monitor.CompleteObservationAsync(context.CancellationToken).ConfigureAwait(false);
        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var series = new List<LatencySeries>
        {
            LatencySeries.FromSamples("Volume request to first confirmed session readback", "VolumeE2E", volumeE2eMs, LatencyMeasurementMethod.DirectEndToEnd, volDropped,
                notes: "Before NativeControl write to first confirmed ISimpleAudioVolume readback in owned worker. Includes polling and IPC."),
            LatencySeries.FromSamples("Coalesced Volume Burst (15x Queue + Flush)", "VolumeCoalesced", volumeFlushMs, LatencyMeasurementMethod.DirectEndToEnd, flushDropped,
                notes: "15 rapid NativeControl volume-queue calls + volume-flush round-trip + final session volume verification."),
            LatencySeries.FromSamples("Per-App Audio Route Switch + Verify", "Routing", routeSwitchMs, LatencyMeasurementMethod.DirectEndToEnd, routeDropped,
                notes: "AudioPolicyConfig route write + persisted endpoint readback verification on non-default render endpoint."),
            LatencySeries.FromSamples("Worker volume readback RTT", "Probe", volumeReadMs, LatencyMeasurementMethod.DirectEndToEnd, iterations - volumeReadMs.Count,
                notes: "Independent read-only IPC cost. Included in the volume confirmation upper bound, never subtracted."),
            LatencySeries.FromSamples("Audio Device Enumeration (render)", "Enumeration", deviceEnumMs, LatencyMeasurementMethod.DirectEndToEnd, devDropped,
                notes: "NativeControl devices render round-trip."),
            LatencySeries.FromSamples("Audio Session Enumeration (apps)", "Enumeration", appEnumMs, LatencyMeasurementMethod.DirectEndToEnd, appDropped,
                notes: "NativeControl apps enumeration round-trip.")
        };
        if (volumeAudioMs.Count > 0 || volAudioDropped > 0)
            series.Add(LatencySeries.FromSamples("Volume Audio-Plane Effective Latency", "VolumeAudio", volumeAudioMs, LatencyMeasurementMethod.OsProxy, volAudioDropped,
                notes: "Before NativeControl volume write to loopback RMS amplitude step crossing on active endpoint (QPC)."));
        if (muteSessionMs.Count > 0 || muteSessDropped > 0)
            series.Add(LatencySeries.FromSamples("Mute/Unmute Session Effective Latency", "MuteSession", muteSessionMs, LatencyMeasurementMethod.DirectEndToEnd, muteSessDropped,
                notes: "NativeControl mute true/false to confirmed ISimpleAudioVolume.GetMute readback."));
        if (muteAudioMs.Count > 0 || muteAudioDropped > 0)
            series.Add(LatencySeries.FromSamples("Mute/Unmute Audio-Plane Effective Latency", "MuteAudio", muteAudioMs, LatencyMeasurementMethod.OsProxy, muteAudioDropped,
                notes: "NativeControl mute/unmute to loopback RMS silence/resume confirmation (QPC)."));
        if (routeAudioArrivalMs.Count > 0 || routeAudioDropped > 0)
            series.Add(LatencySeries.FromSamples("Native Route Switch Audio-Plane Arrival", "RoutingAudio", routeAudioArrivalMs, LatencyMeasurementMethod.OsProxy, routeAudioDropped,
                notes: "AudioPolicyConfig route switch -> worker WASAPI stream reopen on new endpoint -> directional chirp confirmed in target loopback (QPC)."));

        var report = new LatencyReport
        {
            PrimaryMetricName = "Volume request to first confirmed session readback",
            Series = series,
            Stages = series.Where(s => s.ValidSampleCount > 0).Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            BottleneckSummary = string.Join(" · ", series.Where(s => s.ValidSampleCount > 0).Select(s => $"{s.Name} P50={s.P50:F2}ms (n={s.ValidSampleCount})"))
        };

        bool allCoreMeasured = !worker.HasExited
            && volumeE2eMs.Count == iterations && volumeFlushMs.Count == iterations
            && routeSwitchMs.Count == iterations && deviceEnumMs.Count == iterations && appEnumMs.Count == iterations;
        bool anyMeasured = volumeE2eMs.Count > 0 || volumeFlushMs.Count > 0 || routeSwitchMs.Count > 0;
        var execState = allCoreMeasured ? ScenarioExecutionState.Completed
            : anyMeasured ? ScenarioExecutionState.EvidenceInsufficient
            : ScenarioExecutionState.Failed;
        string? errMsg = allCoreMeasured ? null
            : $"Incomplete volume/routing latency measurements: volumeE2E={volumeE2eMs.Count}/{iterations}, volumeFlush={volumeFlushMs.Count}/{iterations}, routeSwitch={routeSwitchMs.Count}/{iterations}.";

        return BuildResult(context, totalSw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["Iterations"] = iterations,
            ["VolumeConfirmedSamples"] = volumeE2eMs.Count,
            ["VolumeAudioSamples"] = volumeAudioMs.Count,
            ["MuteSessionSamples"] = muteSessionMs.Count,
            ["MuteAudioSamples"] = muteAudioMs.Count,
            ["VolumeFlushSamples"] = volumeFlushMs.Count,
            ["RouteConfirmedSamples"] = routeSwitchMs.Count,
            ["RouteAudioArrivalSamples"] = routeAudioArrivalMs.Count
        }, success: allCoreMeasured, errorMessage: errMsg, latency: report, state: execState);
    }

    internal static bool IsVolumeWriteAccepted(string reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return false;
        string trimmed = reply.Trim();
        if (trimmed == "ok") return true;
        if (!trimmed.StartsWith('{')) return false;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("Count", out var countProp) && countProp.ValueKind == JsonValueKind.Number)
                return countProp.GetInt32() > 0;
            if (doc.RootElement.TryGetProperty("count", out var lowerCount) && lowerCount.ValueKind == JsonValueKind.Number)
                return lowerCount.GetInt32() > 0;
            return true;
        }
        catch { return false; }
    }
}

public sealed class AudioForwardingLatencyScenario : BaseLatencyScenario
{
    public override string Id => "audio_forwarding_latency";
    private const int PulseObservationMs = 500;
    private const int NegativeControlMs = 1000;
    private const string PrimaryMetric = "Source to forwarded sink WASAPI onset";
    public override string Name => "Digital Forwarding · Calibrated Chirp QPC Onsets";
    public override string Description => "Measures reference direct render-to-loopback baselines, calibrated directional chirp QPC onsets (Stage 1->2, Stage 1->8, Stage 2->8), startup-to-first-audio, signed & absolute inter-sink skew, drift, negative controls, and right-censored tails. Excludes physical playout.";
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.OsProxy;
    public override BenchmarkModule Module => BenchmarkModule.Forwarding;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "process_loopback", "multi_audio_endpoints" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "audio", "forwarding", "loopback", "e2e", "sync-skew", "chirp" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "30", Description = "端到端音频脉冲测量次数（建议 Full >= 100）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 10,
        TestProfile.Standard => 30,
        TestProfile.Full => 100,
        _ => 30
    };

    private static AudioEndpointDescriptor? MatchEndpoint(List<AudioEndpointDescriptor> renders, string selector)
    {
        string s = selector.Trim();
        return renders.FirstOrDefault(e => string.Equals(e.Id, s, StringComparison.OrdinalIgnoreCase))
            ?? renders.FirstOrDefault(e => string.Equals(e.Name, s, StringComparison.OrdinalIgnoreCase))
            ?? renders.FirstOrDefault(e => e.Name.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints();
        var renders = endpoints.Where(e => e.Flow == "Render").ToList();

        AudioEndpointDescriptor? origin = !string.IsNullOrWhiteSpace(context.SourceEndpoint)
            ? MatchEndpoint(renders, context.SourceEndpoint)
            : renders.SingleOrDefault(e => e.IsDefaultMultimedia);
        if (origin == null)
            return UnsupportedResult(context, "No uniquely identified source render endpoint.", "audio_render_endpoint");

        List<AudioEndpointDescriptor> extras;
        if (!string.IsNullOrWhiteSpace(context.SinkEndpoints))
        {
            extras = new List<AudioEndpointDescriptor>();
            foreach (string token in context.SinkEndpoints.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var found = MatchEndpoint(renders, token);
                if (found == null)
                    return UnsupportedResult(context, $"Requested sink endpoint not found: '{token}'.", "multi_audio_endpoints");
                if (string.Equals(found.Id, origin.Id, StringComparison.OrdinalIgnoreCase))
                    return UnsupportedResult(context, $"Requested sink endpoint matches source endpoint: '{found.Name}'.", "multi_audio_endpoints");
                if (!extras.Any(x => string.Equals(x.Id, found.Id, StringComparison.OrdinalIgnoreCase)))
                    extras.Add(found);
            }
        }
        else
        {
            extras = PickSecondaryRenderEndpoints(endpoints, 2);
        }
        if (extras.Count < 1)
            return UnsupportedResult(context, "Requires at least 2 active render audio endpoints (source + >=1 secondary) for forwarding latency.", "multi_audio_endpoints");

        int pulses = Math.Max(4, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox(experimentalEndpointLoopback: context.ExperimentalEndpointLoopback);
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);

        string probeExe = sandbox.CreateProbeExecutable();
        var referenceSeries = new List<LatencySeries>();
        var referenceRecords = new List<object>();

        // Phase 0: Reference Chain (No SonicRoute Forwarding) - direct render submit -> direct endpoint loopback
        if (!context.SkipReferenceChain)
        {
            var refTargets = new List<(string Label, AudioEndpointDescriptor Ep)> { ("Origin", origin) };
            for (int idx = 0; idx < Math.Min(extras.Count, 3); idx++)
                refTargets.Add(($"Sink {idx + 1}", extras[idx]));

            foreach (var (label, ep) in refTargets)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var refSubmitToLoopMs = new List<double>();
                var refResidualMs = new List<double>();
                int refDropped = 0, refCensored = 0;
                using var refDet = new WasapiAudioHarness.LoopbackPulseDetector(ep.Id, 0.0025f);
                if (!await refDet.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
                {
                    referenceRecords.Add(new { Label = label, Endpoint = ep.Name, Error = refDet.InitError ?? "init failed" });
                    continue;
                }
                using var refSrc = await IsolatedAudioSourceHandle.StartAsync(probeExe, 30_000L, 0.0004f, endpointId: ep.Id, token: context.CancellationToken).ConfigureAwait(false);
                await Task.Delay(150, context.CancellationToken).ConfigureAwait(false);
                int refPulses = 16;
                for (int r = 0; r < refPulses; r++)
                {
                    int dir = r % 2 == 0 ? 1 : -1;
                    long arm = Stopwatch.GetTimestamp();
                    refDet.Arm(arm, dir);
                    var emitted = await refSrc.EmitPulseDetailedAsync(dir, context.CancellationToken).ConfigureAwait(false);
                    var det = await refDet.WaitForDetectionAsync(PulseObservationMs + 60, context.CancellationToken).ConfigureAwait(false);
                    refDet.Disarm();
                    if (emitted != null && det != null && det.OnsetQpc >= emitted.SubmitQpc)
                    {
                        double submitDelay = TicksToMs(det.OnsetQpc - emitted.SubmitQpc);
                        if (submitDelay <= PulseObservationMs)
                        {
                            refSubmitToLoopMs.Add(submitDelay);
                            refResidualMs.Add(TicksToMs(det.OnsetQpc - emitted.PredictedPlayoutQpc));
                        }
                        else { refDropped++; refCensored++; }
                    }
                    else { refDropped++; if (emitted != null && det == null) refCensored++; }
                    if (r + 1 < refPulses) await Task.Delay(90, context.CancellationToken).ConfigureAwait(false);
                }
                var diag = refDet.StreamDiagnostics;
                double uncMs = (1000.0 / Stopwatch.Frequency) + (diag != null ? 500.0 / diag.SampleRate : 0.015);
                var refSer = LatencySeries.FromSamples(
                    $"Reference Direct Render->Loopback ({label})",
                    "ReferenceChain",
                    refSubmitToLoopMs,
                    LatencyMeasurementMethod.OsProxy,
                    refDropped,
                    notes: $"No SonicRoute forwarding. Direct WASAPI render ReleaseBuffer -> same-endpoint loopback chirp onset on '{ep.Name}'. Never subtracted from forwarding results.",
                    timeoutCensoredCount: refCensored,
                    observationWindowMs: PulseObservationMs,
                    measurementUncertaintyMs: uncMs,
                    attemptedCount: refPulses);
                if (diag != null)
                    refSer.CaptureFormat = $"{diag.SampleRate}Hz/{diag.Channels}ch/{diag.BitsPerSample}b {diag.SampleFormat} period={diag.DefaultPeriodMs:F2}ms";
                referenceSeries.Add(refSer);
                referenceRecords.Add(new
                {
                    Label = label,
                    Endpoint = ep.Name,
                    Valid = refSubmitToLoopMs.Count,
                    Attempted = refPulses,
                    SubmitToLoopbackP50Ms = refSer.ValidSampleCount > 0 ? (double?)refSer.P50 : null,
                    SubmitToLoopbackP95Ms = refSer.ValidSampleCount > 0 ? (double?)refSer.P95 : null,
                    PlayoutResidualP50Ms = refResidualMs.Count > 0 ? (double?)MetricStatistics.Percentile(refResidualMs.OrderBy(x => x).ToList(), 0.5) : null,
                    SourceReadyDiagnostics = refSrc.ReadyDiagnostics,
                    LoopbackDiagnostics = diag,
                    DiscontinuityPackets = refDet.DiscontinuityPackets,
                    RejectedTimestampPackets = refDet.RejectedTimestampPackets
                });
            }
        }

        // Dynamic worker lifetime without 10-min cap (each pulse ~220-700ms across 2 phases + warmup + negative controls)
        long workerDurationMs = Math.Clamp((long)((warmup + pulses * 2.2 + 90.0) * 1000.0), 60_000L, 86_400_000L);
        using var source = await IsolatedAudioSourceHandle.StartAsync(probeExe, workerDurationMs, 0.0004f, endpointId: origin.Id, token: context.CancellationToken).ConfigureAwait(false);
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        const string sentinel = "@@SYSTEM_DEFAULT@@";
        string primaryArg = origin.IsDefaultMultimedia ? sentinel : origin.Id;
        string pidStr = source.ProcessId.ToString();
        var setupLatencies = new List<double>();
        var startupFirstAudioMs = new List<double>();
        var singleStage1To2Ms = new List<double>();
        var singleStage1To8Ms = new List<double>();
        var singleE2eMs = new List<double>();
        var singleAdjacentDeltas = new List<double>();
        var singleStage1To8Adj = new List<double>();

        int sinkCount = extras.Count;
        var multiSinkE2eMs = Enumerable.Range(0, sinkCount).Select(_ => new List<double>()).ToArray();
        var multiSinkStage1To8Ms = Enumerable.Range(0, sinkCount).Select(_ => new List<double>()).ToArray();
        var multiSinkAdj = Enumerable.Range(0, sinkCount).Select(_ => new List<double>()).ToArray();
        var multiSinkCensored = new int[sinkCount];
        var signedSkewMs = new List<double>();
        var signedSkewTimesSec = new List<double>();
        var absSkewMs = new List<double>();
        var signedSkewAdj = new List<double>();
        var absSkewAdj = new List<double>();

        int singleAttempts = 0, dualAttempts = 0;
        int singleCensored = 0, singleSourceMiss = 0, singleResidualReject = 0;
        int dualSourceMiss = 0, dualResidualReject = 0, dualPairCensored = 0;
        var attempts = new List<PulseRecord>();
        var controls = new List<object>();
        var formats = new List<string>();
        var endpointDiags = new Dictionary<string, object>();
        bool quiet = true;

        using ILoopbackPulseProbe sourceDetector = (context.InSourceLoopback || context.ExperimentalEndpointLoopback)
            ? await source.CreateInProcessLoopbackProbeAsync(origin.Id, context.CancellationToken).ConfigureAwait(false)
            : new WasapiAudioHarness.LoopbackPulseDetector(origin.Id, 0.0025f);
        if (!await sourceDetector.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
            return UnsupportedResult(context, "Source WASAPI loopback unavailable: " + sourceDetector.InitError, "audio_render_endpoint");
        endpointDiags["Source"] = new { Endpoint = origin.Name, Ready = source.ReadyDiagnostics, Loopback = sourceDetector.StreamDiagnostics };

        int singleRejectedPackets = 0, singleDiscontinuities = 0;
        int[] multiRejectedPackets = new int[sinkCount];
        int[] multiDiscontinuities = new int[sinkCount];
        var unmeasured = new List<string>();
        var caveats = new List<string>
        {
            "Calibrated directional 12 ms linear FM chirps (1800<->4200 Hz, alternating up/down) detected via quadrature normalized cross-correlation with parabolic sub-sample onset localization on the same host QPC timeline.",
            "Reports BOTH Stage 1->8 (source WASAPI ReleaseBuffer to target loopback onset) and Stage 2->8 (paired source-mix loopback onset to target-mix loopback onset), alongside independent no-SonicRoute ReferenceChain baselines (never subtracted).",
            "DATA_DISCONTINUITY is tracked separately from TIMESTAMP_ERROR; right-censored timeouts (>500 ms) are retained explicitly and never dropped silently from tail checks. External DAC, speaker, air, and microphone delay remain unmeasured."
        };

        monitor.Start();
        var totalSw = Stopwatch.StartNew();

        MirrorObservation? singleStart = null, singleEnd = null, multiStart = null, multiEnd = null;
        try
        {
            // Phase 1: Single forwarded sink
            using var detector1 = new WasapiAudioHarness.LoopbackPulseDetector(extras[0].Id, 0.0025f);
            if (!await detector1.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
            {
                unmeasured.Add("First sink loopback unavailable: " + detector1.InitError);
            }
            else
            {
                endpointDiags["Sink1"] = new { Endpoint = extras[0].Name, Loopback = detector1.StreamDiagnostics };
                long startRouteQpc = Stopwatch.GetTimestamp();
                var setSw = Stopwatch.StartNew();
                var (set1, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, primaryArg, primaryArg, extras[0].Id }, context.CancellationToken).ConfigureAwait(false);
                setSw.Stop();
                if (set1 != "ok")
                {
                    await monitor.StopAsync().ConfigureAwait(false);
                    await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
                    return BuildResult(context, totalSw.Elapsed.TotalSeconds, warmup, new ProcessMetricSummary { MeasurementValid = false, MeasurementError = set1 },
                        monitor.Samples, new Dictionary<string, object> { ["OutputsSetReply"] = set1 }, success: false, errorMessage: $"Failed to configure forwarding: {set1}");
                }
                setupLatencies.Add(setSw.Elapsed.TotalMilliseconds);

                // Measure forwarding startup-to-first-audio on Sink 1
                double? firstAudio1 = await MeasureStartupToFirstAudioAsync(detector1, startRouteQpc, context.CancellationToken).ConfigureAwait(false);
                if (firstAudio1.HasValue) startupFirstAudioMs.Add(firstAudio1.Value);

                await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
                singleStart = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
                await MeasureGroupAsync("Single", new[] { detector1 }).ConfigureAwait(false);
                singleRejectedPackets = detector1.RejectedTimestampPackets;
                singleDiscontinuities = detector1.DiscontinuityPackets;
                singleEnd = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
            }

            // Cleanly reset route between Phase 1 and Phase 2 so Phase 2 MirrorTelemetry landmarks (FirstSignalMs, P99DispatchMs) are uncontaminated!
            if (extras.Count >= 2)
            {
                await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, primaryArg, primaryArg }, context.CancellationToken, 3000).ConfigureAwait(false);
                await Task.Delay(350, context.CancellationToken).ConfigureAwait(false);

                var multiDetectors = new List<WasapiAudioHarness.LoopbackPulseDetector>();
                try
                {
                    bool allMultiReady = true;
                    for (int s = 0; s < extras.Count; s++)
                    {
                        var det = new WasapiAudioHarness.LoopbackPulseDetector(extras[s].Id, 0.0025f);
                        multiDetectors.Add(det);
                        if (!await det.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
                        {
                            allMultiReady = false;
                            unmeasured.Add($"Sink {s + 1} ({extras[s].Name}) loopback unavailable: {det.InitError}");
                            break;
                        }
                        endpointDiags[$"Sink{s + 1}"] = new { Endpoint = extras[s].Name, Loopback = det.StreamDiagnostics };
                    }

                    if (allMultiReady)
                    {
                        var setArgs = new List<string> { pidStr, primaryArg, primaryArg };
                        setArgs.AddRange(extras.Select(e => e.Id));
                        long startMultiQpc = Stopwatch.GetTimestamp();
                        var set2Sw = Stopwatch.StartNew();
                        var (set2, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", setArgs.ToArray(), context.CancellationToken).ConfigureAwait(false);
                        set2Sw.Stop();
                        if (set2 == "ok")
                        {
                            setupLatencies.Add(set2Sw.Elapsed.TotalMilliseconds);
                            double? firstAudio2 = await MeasureStartupToFirstAudioAsync(multiDetectors[1], startMultiQpc, context.CancellationToken).ConfigureAwait(false);
                            if (firstAudio2.HasValue) startupFirstAudioMs.Add(firstAudio2.Value);

                            await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
                            multiStart = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
                            await MeasureGroupAsync("Multi", multiDetectors.ToArray()).ConfigureAwait(false);
                            for (int s = 0; s < multiDetectors.Count; s++)
                            {
                                multiRejectedPackets[s] = multiDetectors[s].RejectedTimestampPackets;
                                multiDiscontinuities[s] = multiDetectors[s].DiscontinuityPackets;
                            }
                            multiEnd = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            unmeasured.Add($"Multi-sink forwarding setup failed: {set2}");
                        }
                    }
                }
                finally
                {
                    foreach (var det in multiDetectors) det.Dispose();
                }
            }
            else
            {
                unmeasured.Add("Multi-output inter-device sync skew requires >=2 non-default active render endpoints.");
            }
        }
        finally
        {
            if (!monitor.Process.HasExited)
            {
                try { await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, primaryArg, primaryArg }, CancellationToken.None, 3000).ConfigureAwait(false); } catch { }
            }
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        async Task<double?> MeasureStartupToFirstAudioAsync(WasapiAudioHarness.LoopbackPulseDetector targetDet, long routeStartQpc, CancellationToken token)
        {
            // Send up to 4 quick chirps immediately after outputs-set returns until the new sink reproduces audio.
            for (int k = 0; k < 4 && !token.IsCancellationRequested; k++)
            {
                int dir = k % 2 == 0 ? 1 : -1;
                targetDet.Arm(routeStartQpc, dir);
                await source.EmitPulseDetailedAsync(dir, token).ConfigureAwait(false);
                var det = await targetDet.WaitForDetectionAsync(350, token).ConfigureAwait(false);
                targetDet.Disarm();
                if (det != null && det.OnsetQpc >= routeStartQpc)
                    return TicksToMs(det.OnsetQpc - routeStartQpc);
                await Task.Delay(30, token).ConfigureAwait(false);
            }
            return null;
        }

        async Task MeasureGroupAsync(string phase, WasapiAudioHarness.LoopbackPulseDetector[] targetDetectors)
        {
            var token = context.CancellationToken;
            bool multi = phase == "Multi";
            var probes = new ILoopbackPulseProbe[1 + targetDetectors.Length];
            probes[0] = sourceDetector;
            Array.Copy(targetDetectors, 0, probes, 1, targetDetectors.Length);

            // Strengthened 1,000 ms negative control verifying packets actually flow during quiet carrier (no vacuous pass!).
            long negStart = Stopwatch.GetTimestamp();
            long[] pktBefore = new long[probes.Length];
            for (int idx = 0; idx < probes.Length; idx++)
                pktBefore[idx] = await probes[idx].ArmAsync(negStart, expectedDirection: 0, token).ConfigureAwait(false);
            var ambient = await Task.WhenAll(probes.Select(p => p.WaitForDetectionAsync(NegativeControlMs, token))).ConfigureAwait(false);
            foreach (var probe in probes) probe.Disarm();
            long[] pktDelta = probes.Select((p, idx) => p.CapturedPackets - pktBefore[idx]).ToArray();

            var rates = probes.Select(p => p.SampleRate).ToArray();
            formats.Add(phase + ":" + string.Join("/", rates) + " Hz");
            controls.Add(new
            {
                Phase = phase,
                DurationMs = NegativeControlMs,
                AmbientMarkerQpc = ambient.Select(a => a?.OnsetQpc).ToArray(),
                AmbientCorrelation = ambient.Select(a => a?.CorrelationScore).ToArray(),
                CapturedPacketsDuringControl = pktDelta,
                SampleRatesHz = rates
            });
            if (ambient.Any(a => a != null))
            {
                quiet = false;
                unmeasured.Add(phase + ": chirp-like marker detected in 1000 ms negative control. Attribution is uncertain.");
            }
            if (pktDelta.Any(c => c <= 0))
            {
                unmeasured.Add(phase + ": one or more loopback detectors captured 0 packets during 1000 ms negative control.");
            }

            long groupOriginQpc = Stopwatch.GetTimestamp();
            double? prevSingleE2e = null, prevSingleS18 = null;
            double?[] prevMultiE2e = new double?[targetDetectors.Length];
            double? prevSignedSkew = null, prevAbsSkew = null;

            for (int i = 0; i < pulses; i++)
            {
                token.ThrowIfCancellationRequested();
                if (multi) dualAttempts++; else singleAttempts++;
                int dir = i % 2 == 0 ? 1 : -1;
                long arm = Stopwatch.GetTimestamp();
                foreach (var probe in probes) await probe.ArmAsync(arm, expectedDirection: dir, token).ConfigureAwait(false);
                var emitted = await source.EmitPulseDetailedAsync(dir, token).ConfigureAwait(false);
                var detections = await Task.WhenAll(probes.Select(p => p.WaitForDetectionAsync(PulseObservationMs + 60, token))).ConfigureAwait(false);
                foreach (var probe in probes) probe.Disarm();

                var srcDet = detections[0];
                long? predicted = emitted?.PredictedPlayoutQpc;
                long? submitQpc = emitted?.SubmitQpc;
                long? from = srcDet?.OnsetQpc;
                double? residual = from.HasValue && predicted.HasValue ? TicksToMs(from.Value - predicted.Value) : null;
                double? stage1To2 = from.HasValue && submitQpc.HasValue && from.Value >= submitQpc.Value ? TicksToMs(from.Value - submitQpc.Value) : null;

                // Source attribution: allow +/-120 ms residual to accommodate high-latency virtual/Bluetooth source endpoints while rejecting bogus jumps.
                bool sourceMatched = predicted.HasValue && predicted.Value >= arm && from.HasValue && residual is >= -120 and <= 120;
                if (!from.HasValue) { if (multi) dualSourceMiss++; else singleSourceMiss++; }
                else if (!sourceMatched) { if (multi) dualResidualReject++; else singleResidualReject++; }

                double? delay1 = null, delay2 = null, delay3 = null;
                double? submit1 = null, submit2 = null, submit3 = null;
                string outcome = "Matched";

                for (int s = 0; s < targetDetectors.Length; s++)
                {
                    var tDet = detections[1 + s];
                    double? dFromSource = null;
                    double? dFromSubmit = null;
                    bool censored = false;
                    if (sourceMatched && tDet != null)
                    {
                        if (TryMeasurePulse(from!.Value, tDet.OnsetQpc, Stopwatch.Frequency, out double ds))
                            dFromSource = ds;
                        else if (tDet.OnsetQpc > from!.Value)
                            censored = true;
                    }
                    else if (sourceMatched && tDet == null)
                    {
                        censored = true;
                    }

                    if (submitQpc.HasValue && tDet != null && tDet.OnsetQpc >= submitQpc.Value)
                    {
                        double dSub = TicksToMs(tDet.OnsetQpc - submitQpc.Value);
                        if (dSub <= PulseObservationMs + 100) dFromSubmit = dSub;
                    }

                    if (s == 0) { delay1 = dFromSource; submit1 = dFromSubmit; }
                    else if (s == 1) { delay2 = dFromSource; submit2 = dFromSubmit; }
                    else if (s == 2) { delay3 = dFromSource; submit3 = dFromSubmit; }

                    if (!multi)
                    {
                        if (dFromSource.HasValue)
                        {
                            singleE2eMs.Add(dFromSource.Value);
                            if (prevSingleE2e.HasValue) singleAdjacentDeltas.Add(Math.Abs(dFromSource.Value - prevSingleE2e.Value));
                            prevSingleE2e = dFromSource.Value;
                        }
                        else
                        {
                            prevSingleE2e = null;
                            if (censored) { singleCensored++; outcome = "TimeoutCensored"; }
                            else if (!from.HasValue) outcome = "SourceMiss";
                            else if (!sourceMatched) outcome = "SourceResidualOutOfBounds";
                            else outcome = "TargetMiss";
                        }

                        if (dFromSubmit.HasValue)
                        {
                            singleStage1To8Ms.Add(dFromSubmit.Value);
                            if (prevSingleS18.HasValue) singleStage1To8Adj.Add(Math.Abs(dFromSubmit.Value - prevSingleS18.Value));
                            prevSingleS18 = dFromSubmit.Value;
                        }
                        else prevSingleS18 = null;

                        if (stage1To2.HasValue && sourceMatched) singleStage1To2Ms.Add(stage1To2.Value);
                    }
                    else
                    {
                        if (dFromSource.HasValue)
                        {
                            multiSinkE2eMs[s].Add(dFromSource.Value);
                            if (prevMultiE2e[s].HasValue) multiSinkAdj[s].Add(Math.Abs(dFromSource.Value - prevMultiE2e[s]!.Value));
                            prevMultiE2e[s] = dFromSource.Value;
                        }
                        else
                        {
                            prevMultiE2e[s] = null;
                            if (censored) multiSinkCensored[s]++;
                        }
                        if (dFromSubmit.HasValue)
                            multiSinkStage1To8Ms[s].Add(dFromSubmit.Value);
                    }
                }

                // Signed & Absolute Skew (Sink 2 - Sink 1) decoupled from sourceDetector!
                // Whenever both Sink 1 and Sink 2 detected the same directional chirp within the observation window, compute exact QPC skew.
                double? signedSkew = null, absSkew = null;
                if (multi && targetDetectors.Length >= 2)
                {
                    var d1 = detections[1];
                    var d2 = detections[2];
                    if (d1 != null && d2 != null && emitted != null && d1.OnsetQpc >= arm && d2.OnsetQpc >= arm)
                    {
                        double sk = TicksToMs(d2.OnsetQpc - d1.OnsetQpc);
                        if (Math.Abs(sk) <= PulseObservationMs)
                        {
                            signedSkew = sk;
                            absSkew = Math.Abs(sk);
                            signedSkewMs.Add(sk);
                            signedSkewTimesSec.Add(TicksToMs(arm - groupOriginQpc) / 1000.0);
                            absSkewMs.Add(absSkew.Value);
                            if (prevSignedSkew.HasValue) signedSkewAdj.Add(Math.Abs(sk - prevSignedSkew.Value));
                            if (prevAbsSkew.HasValue) absSkewAdj.Add(Math.Abs(absSkew.Value - prevAbsSkew.Value));
                            prevSignedSkew = sk;
                            prevAbsSkew = absSkew.Value;
                        }
                        else { prevSignedSkew = prevAbsSkew = null; dualPairCensored++; outcome = "SkewOutOfBounds"; }
                    }
                    else
                    {
                        prevSignedSkew = prevAbsSkew = null;
                        if (d1 == null || d2 == null) { dualPairCensored++; outcome = "TimeoutCensored"; }
                    }
                }

                attempts.Add(new PulseRecord(
                    phase, i + 1, dir, arm, submitQpc, predicted, from,
                    detections.Length > 1 ? detections[1]?.OnsetQpc : null,
                    detections.Length > 2 ? detections[2]?.OnsetQpc : null,
                    detections.Length > 3 ? detections[3]?.OnsetQpc : null,
                    residual, stage1To2, delay1, submit1, delay2, submit2, delay3,
                    signedSkew, absSkew,
                    srcDet?.CorrelationScore,
                    detections.Length > 1 ? detections[1]?.CorrelationScore : null,
                    detections.Length > 2 ? detections[2]?.CorrelationScore : null,
                    outcome));

                // 140 ms quiet guard + alternating up/down chirps eliminate cross-pulse aliasing
                if (i + 1 < pulses) await Task.Delay(140, token).ConfigureAwait(false);
            }

            foreach (var probe in probes.Where(p => p.InitError != null))
            {
                quiet = false;
                unmeasured.Add(phase + ": loopback failed: " + probe.InitError);
            }
        }

        var series = new List<LatencySeries>();
        var stages = new List<LatencyStageBreakdown>();

        var singleMirror = singleEnd?.Status;
        var multiMirror = multiEnd?.Status;
        if (singleMirror != null)
            MirrorTelemetry.AppendRouteLandmarks(singleMirror, stages);
        if (multiMirror != null)
        {
            var multiStages = new List<LatencyStageBreakdown>();
            MirrorTelemetry.AppendRouteLandmarks(multiMirror, multiStages);
            foreach (var ms in multiStages)
            {
                ms.StageName = "Multi-sink · " + ms.StageName;
                stages.Add(ms);
            }
        }

        var counterWindows = new List<MirrorCounterWindow>();
        AppendWindow("Single sink", singleStart, singleEnd, [extras[0].Id]);
        if (extras.Count >= 2)
            AppendWindow("Multi sink", multiStart, multiEnd, extras.Select(e => e.Id).ToArray());

        caveats.Add("Counter windows are deltas of product mirror-status readings bracketed by same-host Stopwatch QPC. Capture throughput is canonical PCM16 bytes/sec; render submissions are endpoint frames/sec.");
        unmeasured.Add("Official release binaries do not expose per-pulse correlated internal Process Loopback capture arrival (Stage 3), queue residence (Stage 6), or target render submit (Stage 7) timestamps; see diagnostic build results if collected separately.");

        void AppendWindow(string phase, MirrorObservation? begin, MirrorObservation? end, string[] eps)
        {
            var window = MirrorTelemetry.TryBuildWindow(phase, begin, end, eps, Stopwatch.Frequency);
            if (window == null)
            {
                unmeasured.Add($"{phase} capture/render throughput and loss counters: no pair of valid monotonic snapshots from the same route.");
                return;
            }
            counterWindows.Add(window);
            if (window.MissingSinks.Count != 0)
                unmeasured.Add($"{phase} endpoint counters unavailable or reset for: {string.Join(", ", window.MissingSinks)}.");
        }

        int minRate = Math.Max(8000, new[] { sourceDetector.SampleRate ?? 48000 }.Min());
        double measUncMs = (1000.0 / Stopwatch.Frequency) + (500.0 / minRate);

        const string estimateNotes = "Calibrated directional chirp paired onset delta (Target loopback QPC - Source loopback QPC, Stage 2->8). Same host QPC timeline; excludes physical DAC/speaker/air delay.";
        int singleDropped = pulses - singleE2eMs.Count;
        int pairDropped = extras.Count >= 2 ? pulses - signedSkewMs.Count : 0;
        bool singleSufficient = HasEnoughSamples(singleE2eMs.Count, pulses);
        bool dualSufficient = extras.Count < 2 || HasEnoughSamples(signedSkewMs.Count, pulses);

        var single = LatencySeries.FromSamples(
            PrimaryMetric, "PairedDigitalOnsets", singleE2eMs, Methodology, singleDropped,
            notes: $"{estimateNotes} Sink='{extras[0].Name}'.",
            timeoutCensoredCount: singleCensored,
            observationWindowMs: PulseObservationMs,
            adjacentDeltasMs: singleAdjacentDeltas,
            measurementUncertaintyMs: measUncMs,
            attemptedCount: singleAttempts > 0 ? singleAttempts : pulses);
        single.CaptureFormat = string.Join(", ", formats);
        series.Add(single);

        if (singleStage1To8Ms.Count > 0)
            series.Add(LatencySeries.FromSamples(
                "Source Submit to Forwarded Sink Loopback (Single)", "Stage1To8", singleStage1To8Ms, Methodology,
                pulses - singleStage1To8Ms.Count,
                notes: $"Full digital path from source WASAPI ReleaseBuffer QPC to target loopback chirp onset (Stage 1->8) on '{extras[0].Name}'.",
                timeoutCensoredCount: singleCensored, observationWindowMs: PulseObservationMs,
                adjacentDeltasMs: singleStage1To8Adj, measurementUncertaintyMs: measUncMs, attemptedCount: singleAttempts > 0 ? singleAttempts : pulses));

        if (singleStage1To2Ms.Count > 0)
            series.Add(LatencySeries.FromSamples(
                "Source Submit to Source Mix Loopback", "Stage1To2", singleStage1To2Ms, Methodology,
                pulses - singleStage1To2Ms.Count,
                notes: $"Source endpoint inherent render-submit to source-mix loopback delay (Stage 1->2) on '{origin.Name}'.",
                measurementUncertaintyMs: measUncMs, attemptedCount: singleAttempts > 0 ? singleAttempts : pulses));

        foreach (var refSer in referenceSeries)
            series.Add(refSer);

        if (extras.Count >= 2)
        {
            for (int s = 0; s < extras.Count; s++)
            {
                string stg = $"MultiSink{s + 1}";
                int sDropped = pulses - multiSinkE2eMs[s].Count;
                series.Add(LatencySeries.FromSamples(
                    $"Multi-Output Sink {s + 1} Observed Offset ({extras[s].Name})", stg, multiSinkE2eMs[s], Methodology, sDropped,
                    notes: estimateNotes,
                    timeoutCensoredCount: multiSinkCensored[s], observationWindowMs: PulseObservationMs,
                    adjacentDeltasMs: multiSinkAdj[s], measurementUncertaintyMs: measUncMs, attemptedCount: dualAttempts > 0 ? dualAttempts : pulses));
                if (multiSinkStage1To8Ms[s].Count > 0)
                {
                    series.Add(LatencySeries.FromSamples(
                        $"Multi-Output Sink {s + 1} Submit-to-Loopback ({extras[s].Name})", stg + "Stage1To8", multiSinkStage1To8Ms[s], Methodology,
                        pulses - multiSinkStage1To8Ms[s].Count,
                        notes: $"Stage 1->8 (source ReleaseBuffer to Sink {s + 1} loopback onset).",
                        timeoutCensoredCount: multiSinkCensored[s], observationWindowMs: PulseObservationMs,
                        measurementUncertaintyMs: measUncMs, attemptedCount: dualAttempts > 0 ? dualAttempts : pulses));
                }
            }
        }

        double? medianSkew = null;
        if (extras.Count >= 2)
        {
            var signedSkewSeries = LatencySeries.FromSamples(
                "Multi-Output Signed Sync Skew (Sink 2 - Sink 1)", "SyncSkewSigned", signedSkewMs, Methodology, pairDropped,
                notes: "Signed QPC difference (Sink 2 onset - Sink 1 onset) on matched directional chirps, decoupled from source loopback. Positive means Sink 2 lags Sink 1; separates fixed offset (Mean/P50) from random jitter (StdDev/Jitter) and clock drift (OLS slope).",
                allowNegative: true,
                timeoutCensoredCount: dualPairCensored,
                observationWindowMs: PulseObservationMs,
                adjacentDeltasMs: signedSkewAdj,
                measurementUncertaintyMs: measUncMs,
                attemptedCount: dualAttempts > 0 ? dualAttempts : pulses);
            if (signedSkewMs.Count >= 5 && signedSkewTimesSec.Count == signedSkewMs.Count)
            {
                var (slopePerSec, r2) = MetricStatistics.CalculateLinearRegression(signedSkewTimesSec, signedSkewMs);
                signedSkewSeries.DriftSlopeMsPerMin = slopePerSec * 60.0;
                signedSkewSeries.DriftPpm = slopePerSec * 1000.0; // (ms/s) * 1000 = us/s = ppm!
                signedSkewSeries.DriftR2 = r2;
            }
            series.Add(signedSkewSeries);

            var absSkewSeries = LatencySeries.FromSamples(
                "Multi-Output Loopback Onset Skew", "SyncSkew", absSkewMs, Methodology, pairDropped,
                notes: "Absolute difference |Sink 2 onset - Sink 1 onset| on matched directional chirps (decoupled from source loopback); excludes acoustic skew.",
                timeoutCensoredCount: dualPairCensored,
                observationWindowMs: PulseObservationMs,
                adjacentDeltasMs: absSkewAdj,
                measurementUncertaintyMs: measUncMs,
                attemptedCount: dualAttempts > 0 ? dualAttempts : pulses);
            series.Add(absSkewSeries);
            if (dualSufficient) medianSkew = absSkewSeries.P50;
        }

        if (startupFirstAudioMs.Count > 0)
            series.Add(LatencySeries.FromSamples("Forwarding Startup to First Audio", "StartupToFirstAudio", startupFirstAudioMs, Methodology,
                notes: "From outputs-set IPC dispatch until first directional chirp confirmed on newly added sink loopback."));
        if (setupLatencies.Count > 0)
            series.Add(LatencySeries.FromSamples("Forwarding Setup Control RTT", "ControlSetup", setupLatencies, LatencyMeasurementMethod.DirectEndToEnd));

        if (singleSufficient)
            stages.Add(new LatencyStageBreakdown { StageName = "Paired Digital Onsets (Single Sink)", Method = Methodology, MedianMs = single.P50, P95Ms = single.P95, P99Ms = single.P99, MeanMs = single.Mean, Notes = $"Valid={singleE2eMs.Count}/{pulses}, Censored={singleCensored}, Dropped={singleDropped}. {estimateNotes}" });
        else
            unmeasured.Add($"Single-sink loopback estimate lacks sufficient pulse evidence: {singleE2eMs.Count}/{pulses} valid ({singleAttempts} attempted, {singleCensored} censored).");
        if (!dualSufficient)
            unmeasured.Add($"Paired loopback onset skew lacks sufficient pulse evidence: {signedSkewMs.Count}/{pulses} valid pairs ({dualAttempts} attempted, {dualPairCensored} censored).");

        string bottleneck = singleSufficient
            ? $"Paired single-output onset offset P50={single.P50:F2}ms, P95={single.P95:F2}ms, Jitter={single.JitterLabel}" + (medianSkew.HasValue ? $"; dual-sink abs skew P50={medianSkew.Value:F2}ms." : ".")
            : "Paired single-output onset offset has insufficient pulse evidence.";
        if (singleMirror?.P99DispatchMs is double dispatchP99 && double.IsFinite(dispatchP99) && dispatchP99 >= 0)
            bottleneck += $" Single dispatch P99={dispatchP99:F3}ms.";
        if (multiMirror?.P99DispatchMs is double mDispatchP99 && double.IsFinite(mDispatchP99) && mDispatchP99 >= 0)
            bottleneck += $" Multi dispatch P99={mDispatchP99:F3}ms.";

        var report = new LatencyReport
        {
            PrimaryMetricName = PrimaryMetric,
            Series = series,
            Stages = stages,
            MultiOutputSyncSkewMs = medianSkew,
            BottleneckSummary = bottleneck,
            UnmeasuredSegments = unmeasured,
            Caveats = caveats
        };

        bool mirrorActive = singleMirror?.Active == true && singleMirror.Packets > 0;
        bool flowConfirmed = counterWindows.Count == (extras.Count >= 2 ? 2 : 1) &&
            counterWindows.All(w => w.CapturePackets > 0 && w.CapturedPcmFrames > 0 && w.MissingSinks.Count == 0 &&
                w.Sinks.All(s => s.SubmittedEndpointFrames > 0 && s.FramesInNonSilentSubmittedBlocks > 0));
        if (!flowConfirmed) unmeasured.Add("Forwarded PCM progression was not verified on every requested endpoint.");
        bool ok = mirrorActive && singleSufficient && dualSufficient && quiet && flowConfirmed;
        var execState = !mirrorActive ? ScenarioExecutionState.Failed
            : !ok ? ScenarioExecutionState.EvidenceInsufficient
            : ScenarioExecutionState.Completed;
        string? errMsg = !mirrorActive
            ? "Single-output capture forwarding was not confirmed active."
            : !ok ? "Insufficient paired markers, ambiguous negative control, or absent route/counter evidence. See UnmeasuredSegments."
            : null;

        return BuildResult(context, totalSw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SourceMix"] = origin.Name,
            ["SourceRejectedTimestampPackets"] = sourceDetector.RejectedTimestampPackets,
            ["SourceDiscontinuityPackets"] = sourceDetector.DiscontinuityPackets,
            ["SourceSilentPackets"] = sourceDetector.SilentPackets,
            ["EndpointDiagnostics"] = endpointDiags,
            ["ReferenceChain"] = referenceRecords,
            ["PulseAttempts"] = attempts,
            ["NegativeControls"] = controls,
            ["AttributionRule"] = $"Directional 12ms 1800<->4200Hz chirp quadrature NCC >= 0.62; source residual within +/-120ms; target observation window 0..{PulseObservationMs}ms; timeouts retained as TimeoutCensored; signed skew decoupled from source loopback.",
            ["PrimarySink"] = extras[0].Name,
            ["SecondarySink"] = extras.Count >= 2 ? extras[1].Name : "None",
            ["AllSinks"] = extras.Select(e => e.Name).ToArray(),
            ["SingleMirrorStatus"] = singleMirror ?? (object)"unavailable",
            ["MultiMirrorStatus"] = multiMirror ?? (object)"not_tested",
            ["PairedDigitalOnsetCount"] = singleE2eMs.Count,
            ["QpcFrequencyHz"] = Stopwatch.Frequency,
            ["MultiSyncSkewSamples"] = signedSkewMs.Count,
            ["MirrorCounterWindows"] = counterWindows,
            ["SingleLoopbackPlanned"] = pulses,
            ["SingleLoopbackAttempts"] = singleAttempts,
            ["SingleLoopbackMisses"] = singleDropped,
            ["SingleLoopbackCensored"] = singleCensored,
            ["SingleLoopbackSourceMisses"] = singleSourceMiss,
            ["SingleLoopbackResidualRejects"] = singleResidualReject,
            ["SingleLoopbackRejectedTimestampPackets"] = singleRejectedPackets,
            ["SingleLoopbackDiscontinuityPackets"] = singleDiscontinuities,
            ["DualLoopbackPlanned"] = extras.Count >= 2 ? pulses : 0,
            ["DualLoopbackAttempts"] = dualAttempts,
            ["DualLoopbackSink1Misses"] = extras.Count >= 2 ? pulses - multiSinkE2eMs[0].Count : 0,
            ["DualLoopbackSink2Misses"] = extras.Count >= 2 ? pulses - multiSinkE2eMs[1].Count : 0,
            ["DualLoopbackPairMisses"] = pairDropped,
            ["DualLoopbackPairCensored"] = dualPairCensored,
            ["DualLoopbackSink1RejectedTimestampPackets"] = extras.Count >= 2 ? multiRejectedPackets[0] : 0,
            ["DualLoopbackSink2RejectedTimestampPackets"] = extras.Count >= 2 ? multiRejectedPackets[1] : 0,
            ["DualLoopbackSink1DiscontinuityPackets"] = extras.Count >= 2 ? multiDiscontinuities[0] : 0,
            ["DualLoopbackSink2DiscontinuityPackets"] = extras.Count >= 2 ? multiDiscontinuities[1] : 0
        }, success: ok, errorMessage: errMsg, latency: report, state: execState);
    }

    private sealed record PulseRecord(
        string Phase, int Index, int Direction, long ArmQpc, long? SubmitQpc, long? PredictedSourceQpc, long? SourceQpc,
        long? Target1Qpc, long? Target2Qpc, long? Target3Qpc,
        double? ObservedMinusPredictedMs, double? Stage1To2Ms,
        double? Delay1Ms, double? SubmitToTarget1Ms,
        double? Delay2Ms, double? SubmitToTarget2Ms,
        double? Delay3Ms,
        double? SignedSkewMs, double? AbsSkewMs,
        double? SourceCorrelation, double? Target1Correlation, double? Target2Correlation,
        string Outcome);

    internal static bool TryMeasurePulse(long estimatedEmitQpc, long? onsetQpc, long frequency, out double delayMs)
    {
        delayMs = 0;
        if (frequency <= 0 || estimatedEmitQpc <= 0 || !onsetQpc.HasValue || onsetQpc.Value < estimatedEmitQpc)
            return false;

        double candidate = (onsetQpc.Value - estimatedEmitQpc) * 1000.0 / frequency;
        if (candidate > PulseObservationMs) return false;
        delayMs = candidate;
        return true;
    }

    internal static bool HasEnoughSamples(int valid, int planned) =>
        planned >= 4 && valid >= 4 && valid <= planned && (long)valid * 5 >= (long)planned * 4;

}

public sealed class AndroidTransportLatencyScenario : BaseLatencyScenario
{
    public override string Id => "android_transport_latency";
    public override string Name => "Android ADB Transport RTT & Wall-Clock Offset Estimate";
    public override string Description => "Measures ADB shell round-trip delay and probe timeouts; separately estimates wall-clock offset from a single device date reading bracketed by host timestamps. This is not Android Link media latency.";
    public override BenchmarkModule Module => BenchmarkModule.Android;
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.DirectEndToEnd;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "adb_device" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "android", "adb", "usb", "wifi", "clock-sync" };
    public override bool RequiresTargetExecutable => false;
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "ADB 往返延迟探测次数" },
        new ScenarioParameterSpec { Name = "device", Type = "string", DefaultValue = "", Description = "指定已授权 ADB 设备序列号" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var adb = context.Capabilities?.Android ?? await AndroidProbe.ProbeAdbAsync(context.CancellationToken).ConfigureAwait(false);
        var device = !string.IsNullOrWhiteSpace(context.TargetDeviceSerial)
            ? adb.Devices.FirstOrDefault(d => d.Serial.Equals(context.TargetDeviceSerial, StringComparison.OrdinalIgnoreCase) && d.IsAuthorized)
            : adb.Devices.FirstOrDefault(d => d.IsAuthorized);

        if (device == null)
            return UnsupportedResult(context, "No authorized Android device connected on 127.0.0.1:5037. Attach a USB or wireless ADB device and re-run.", "adb_device");

        int probes = Math.Max(5, ResolveIterations(context));
        var clockSync = await AndroidProbe.EstimateClockSyncAsync(device.Serial, 5, context.CancellationToken).ConfigureAwait(false);
        var adbRtts = new List<double>();
        int dropped = 0, attempts = 0;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < probes && !context.CancellationToken.IsCancellationRequested; i++)
        {
            attempts++;
            var (ok, rtt, output) = await AndroidProbe.ExecuteAdbShellAsync(device.Serial, "echo BENCH_OK", 2000, context.CancellationToken).ConfigureAwait(false);
            if (ok && double.IsFinite(rtt) && rtt >= 0 && output.Trim().Equals("BENCH_OK", StringComparison.Ordinal)) adbRtts.Add(rtt); else dropped++;
            await Task.Delay(50, context.CancellationToken).ConfigureAwait(false);
        }

        bool sufficient = AudioForwardingLatencyScenario.HasEnoughSamples(adbRtts.Count, probes);

        // If Wi-Fi serial (ip:port), also measure ICMP ping RTT & packet loss
        var series = new List<LatencySeries>
        {
            LatencySeries.FromSamples($"ADB Shell RTT ({device.Transport})", "AdbTransport", adbRtts, LatencyMeasurementMethod.DirectEndToEnd, dropped,
                clockDomain: "LocalQpc",
                notes: $"Host QPC round-trip over 127.0.0.1:5037 -> {device.Serial} ({device.Model}); includes ADB shell lifecycle, not a paired app media sample.")
        };

        if (device.Transport == "WiFi" && device.Serial.Contains(':'))
        {
            string ip = device.Serial.Split(':')[0];
            var (pingRtts, pingLost) = await AndroidProbe.MeasureIcmpPingAsync(ip, Math.Min(probes, 20), 1000, context.CancellationToken).ConfigureAwait(false);
            series.Add(LatencySeries.FromSamples("Wi-Fi ICMP Network RTT", "NetworkRTT", pingRtts, LatencyMeasurementMethod.DirectEndToEnd, pingLost,
                clockDomain: "LocalQpc",
                notes: $"Direct LAN ICMP echo to {ip}."));
        }

        var unmeasured = new List<string>
        {
            "Phone screen capture -> PC D3D11 glass-to-glass display latency (requires high-speed camera or visual timestamp overlay; not fabricated).",
            "Android microphone/playback -> PC acoustic end-to-end latency (requires physical acoustic loopback rig; not fabricated).",
            "Input control touch/key event -> Android rendered UI frame response (requires visual frame capture on device)."
        };
        unmeasured.Add("Android Link authenticated media-session ping, encode/decode and endpoint presentation were not measured by the ADB shell or ICMP probes.");
        unmeasured.Add("No one-way media delay; the separate device wall-clock offset estimate is not an audio or presentation-clock mapping.");
        if (!clockSync.Valid) unmeasured.Add("Android wall-clock offset unavailable: " + clockSync.Error);

        var report = new LatencyReport
        {
            PrimaryMetricName = series[0].Name,
            Series = series,
            Stages = series.Where(s => s.ValidSampleCount > 0).Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            UnmeasuredSegments = unmeasured,
            BottleneckSummary = sufficient
                ? $"ADB shell RTT ({device.Transport}) P50={series[0].P50:F2}ms, P95={series[0].P95:F2}ms, Jitter={series[0].JitterLabel}, unsuccessful probes={dropped}/{attempts}."
                : $"ADB shell RTT has insufficient evidence: {adbRtts.Count}/{probes} valid probes ({attempts} attempted).",
            Caveats = ["Round-trip timing uses host Stopwatch QPC. ClockSync is a separate bracketing estimate from one device wall timestamp per probe; its uncertainty includes at least half RTT and additional whole-second clock quantization when applicable."]
        };

        // Keep lightweight valid metric summary for self-process (no SonicRoute launch required for pure transport probe)
        var metricSummary = new ProcessMetricSummary
        {
            DurationSeconds = sw.Elapsed.TotalSeconds,
            MeasurementValid = sufficient
        };

        return BuildResult(context, sw.Elapsed.TotalSeconds, 0, metricSummary, Array.Empty<ProcessSample>(), new Dictionary<string, object>
        {
            ["AndroidSerial"] = device.Serial,
            ["AndroidTransport"] = device.Transport,
            ["AndroidModel"] = device.Model,
            ["AdbRttPlannedProbes"] = probes,
            ["AdbRttAttemptedProbes"] = attempts,
            ["ClockSync"] = clockSync
        }, success: sufficient, errorMessage: sufficient ? null : report.BottleneckSummary, latency: report,
            state: sufficient ? ScenarioExecutionState.Completed : ScenarioExecutionState.EvidenceInsufficient);
    }
}

public sealed class NetworkTransportLatencyScenario : BaseLatencyScenario
{
    public override string Id => "network_transport_latency";
    public override string Name => "Network Transport RTT, Probe Failure & Local Echo Goodput";
    public override string Description => "Measures Windows TCP reconnect and byte-verified localhost echo; optional LAN ICMP/TCP probes to --host. This does not measure an authenticated Windows Link session.";
    public override BenchmarkModule Module => BenchmarkModule.Network;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "network_probe" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "network", "rtt", "jitter", "reconnect" };
    public override bool RequiresTargetExecutable => false;
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "网络探测/包往返次数" },
        new ScenarioParameterSpec { Name = "host", Type = "string", DefaultValue = "", Description = "目标主机 (IPv4[:port] / [IPv6]:port / IPv6 / 主机名)" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int probes = Math.Max(8, ResolveIterations(context));
        var sw = Stopwatch.StartNew();
        var series = new List<LatencySeries>();
        string targetDesc;
        int echoAttempts = 0;
        LocalEchoGoodput? goodput = null;
        bool local = string.IsNullOrWhiteSpace(context.TargetHost);

        if (!string.IsNullOrWhiteSpace(context.TargetHost))
        {
            var (host, port) = ParseHostAndPort(context.TargetHost);
            targetDesc = context.TargetHost;

            var (pingRtts, pingLost) = await AndroidProbe.MeasureIcmpPingAsync(host, probes, 1000, context.CancellationToken).ConfigureAwait(false);
            series.Add(LatencySeries.FromSamples($"Host ICMP RTT ({host})", "NetworkICMP", pingRtts, LatencyMeasurementMethod.DirectEndToEnd, pingLost));

            if (port.HasValue)
            {
                var (tcpRtts, tcpLost) = await AndroidProbe.MeasureTcpConnectRttAsync(host, port.Value, probes, 1500, context.CancellationToken).ConfigureAwait(false);
                series.Add(LatencySeries.FromSamples($"TCP Reconnect Handshake ({host}:{port})", "TcpReconnect", tcpRtts, LatencyMeasurementMethod.DirectEndToEnd, tcpLost));
            }
        }
        else
        {
            // Self-contained ephemeral loopback TCP echo + reconnect baseline (zero firewall popup, zero external dependency)
            targetDesc = "127.0.0.1 (ephemeral loopback transport baseline)";
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

            var serverTask = Task.Run(async () =>
            {
                byte[] buf = new byte[16 * 1024];
                while (!serverCts.IsCancellationRequested)
                {
                    try
                    {
                        using var client = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                        client.NoDelay = true;
                        using var stream = client.GetStream();
                        int n;
                        while ((n = await stream.ReadAsync(buf, serverCts.Token).ConfigureAwait(false)) > 0)
                            await stream.WriteAsync(buf.AsMemory(0, n), serverCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (serverCts.IsCancellationRequested) { break; }
                    catch (IOException) { /* This client disconnected; keep accepting. */ }
                    catch (SocketException) when (!serverCts.IsCancellationRequested) { /* Keep accepting. */ }
                }
            }, serverCts.Token);

            try
            {
                var (reconnectRtts, lostConn) = await AndroidProbe.MeasureTcpConnectRttAsync("127.0.0.1", port, probes, 1000, context.CancellationToken).ConfigureAwait(false);
                series.Add(LatencySeries.FromSamples("TCP Reconnect Handshake (Loopback)", "TcpReconnect", reconnectRtts, LatencyMeasurementMethod.DirectEndToEnd, lostConn));

                // Test byte identity on each persistent-stream round trip. Once a byte-stream exchange fails,
                // framing cannot be trusted: never consume old data as a later probe's reply.
                var pcmRtts = new List<double>();
                using var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, context.CancellationToken).ConfigureAwait(false);
                using var stream = tcp.GetStream();
                byte[] tx = new byte[960], rx = new byte[960];
                for (int i = 0; i < probes; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    echoAttempts++;
                    FillProbePayload(tx, i);
                    var psw = Stopwatch.StartNew();
                    if (!await TryEchoAsync(stream, tx, rx, context.CancellationToken).ConfigureAwait(false))
                        break;
                    pcmRtts.Add(psw.Elapsed.TotalMilliseconds);
                    await Task.Delay(10, context.CancellationToken).ConfigureAwait(false);
                }
                series.Add(LatencySeries.FromSamples("960B Byte-Verified Payload RTT (Loopback)", "StreamPayloadRTT", pcmRtts,
                    LatencyMeasurementMethod.DirectEndToEnd, echoAttempts - pcmRtts.Count,
                    notes: $"960-byte exact echo over TCP NoDelay; {echoAttempts}/{probes} scheduled probes attempted. Unattempted probes are not network packet loss."));

                if (echoAttempts == probes && pcmRtts.Count == probes)
                {
                    // Separate transfer from small-message latency samples, with no probe pacing in the rate window.
                    const int blocks = 512; // 32 MiB confirmed payload; amortize very short timing windows.
                    var blockTx = new byte[64 * 1024];
                    var blockRx = new byte[blockTx.Length];
                    for (int i = 0; i < blockTx.Length; i++) blockTx[i] = (byte)i;
                    var transfer = Stopwatch.StartNew();
                    int verified = 0, attempted = 0;
                    while (attempted < blocks)
                    {
                        context.CancellationToken.ThrowIfCancellationRequested();
                        FillProbePayload(blockTx, attempted++);
                        if (!await TryEchoAsync(stream, blockTx, blockRx, context.CancellationToken).ConfigureAwait(false))
                            break;
                        verified++;
                    }
                    transfer.Stop();
                    goodput = BuildLocalGoodput(blocks, attempted, verified, blockTx.Length, transfer.Elapsed.TotalSeconds);
                }

            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask.ConfigureAwait(false); } catch { }
            }
        }


        // The requested method determines the primary series; do not silently fall back to an easier probe.
        var primary = series[^1];
        bool sufficient = AudioForwardingLatencyScenario.HasEnoughSamples(primary.ValidSampleCount, probes)
            && (!local || (series.All(s => AudioForwardingLatencyScenario.HasEnoughSamples(s.ValidSampleCount, probes))
                && goodput?.ConfirmedEchoPayloadBytesPerSecond != null));
        var missing = new List<string>
        {
            "Windows Link authenticated control/data lanes, LAN vs relay handoff, audio capture-to-remote-render, and remote presentation are unmeasured; ICMP and TCP transport tests are not Windows Link application measurements.",
            "No one-way latency is inferred from round trips."
        };
        if (!local) missing.Add("Payload echo and throughput are unmeasured on the external host; the probe has no cooperating echo protocol there.");
        if (local && goodput?.ConfirmedEchoPayloadBytesPerSecond == null)
            missing.Add("Loopback goodput unavailable: every block in the dedicated transfer must echo exactly.");

        var report = new LatencyReport
        {
            PrimaryMetricName = primary.Name,
            Series = series,
            Stages = series.Where(s => s.ValidSampleCount > 0).Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            BottleneckSummary = sufficient
                ? $"{primary.Name}: P50={primary.P50:F3}ms, P95={primary.P95:F3}ms, Jitter={primary.JitterLabel}."
                    + (goodput?.ConfirmedEchoPayloadBytesPerSecond is double bytesPerSecond
                        ? $" Local verified echo goodput: {bytesPerSecond / 1_048_576:F1} MiB/s ({goodput.VerifiedPayloadBytes / 1_048_576.0:F0} MiB confirmed)."
                        : "")
                : $"{primary.Name}: insufficient evidence ({primary.ValidSampleCount}/{probes} valid primary probes or incomplete required loopback evidence).",
            UnmeasuredSegments = missing,
            Caveats = string.IsNullOrWhiteSpace(context.TargetHost)
                ? new List<string> { "Loopback measures local app scheduling and Windows TCP stack overhead. Echo goodput is verified application payload bytes counted once per round trip, not bidirectional link speed." }
                : new List<string> { "Probe failures/timeouts are not raw network packet loss; TCP retransmission is not observed. Round-trip samples use the local host clock." }
        };

        var metricSummary = new ProcessMetricSummary
        {
            DurationSeconds = sw.Elapsed.TotalSeconds,
            MeasurementValid = sufficient
        };

        return BuildResult(context, sw.Elapsed.TotalSeconds, 0, metricSummary, Array.Empty<ProcessSample>(), new Dictionary<string, object>
        {
            ["TargetHost"] = targetDesc,
            ["Probes"] = probes,
            ["LoopbackEchoAttempts"] = echoAttempts,
            ["LoopbackEchoGoodput"] = goodput ?? (object)"unmeasured"
        }, success: sufficient, errorMessage: sufficient ? null : report.BottleneckSummary, latency: report,
            state: sufficient ? ScenarioExecutionState.Completed : ScenarioExecutionState.EvidenceInsufficient);
    }

    internal sealed record LocalEchoGoodput(
        int PlannedBlocks, int AttemptedBlocks, int VerifiedBlocks, long VerifiedPayloadBytes,
        double DurationSeconds, double? ConfirmedEchoPayloadBytesPerSecond);

    internal static LocalEchoGoodput BuildLocalGoodput(int planned, int attempted, int verified, int blockBytes, double seconds)
    {
        if (planned <= 0 || attempted < 0 || attempted > planned || verified < 0 || verified > attempted
            || blockBytes <= 0 || !double.IsFinite(seconds) || seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(verified), "Invalid echo transfer counters or interval.");
        long payload = (long)verified * blockBytes;
        double rate = payload / seconds;
        return new(planned, attempted, verified, payload, seconds,
            verified == planned && double.IsFinite(rate) ? rate : null);
    }

    internal static void FillProbePayload(byte[] bytes, int sequence) =>
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, sequence);

    internal static async Task<bool> TryEchoAsync(
        Stream stream, byte[] payload, byte[] response, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(1500);
        try
        {
            await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            return payload.AsSpan().SequenceEqual(response);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
    }

    private static (string Host, int? Port) ParseHostAndPort(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            int close = trimmed.IndexOf(']');
            if (close > 1)
            {
                string h = trimmed[1..close];
                if (close + 1 < trimmed.Length && trimmed[close + 1] == ':'
                    && int.TryParse(trimmed[(close + 2)..], out int p) && p is >= 1 and <= 65535)
                    return (h, p);
                return (h, null);
            }
        }

        // Bare IPv6 address (e.g. ::1) must NOT have its trailing segment stripped as a port
        if (IPAddress.TryParse(trimmed, out _))
            return (trimmed, null);

        int firstColon = trimmed.IndexOf(':');
        int lastColon = trimmed.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon
            && int.TryParse(trimmed[(lastColon + 1)..], out int parsedPort) && parsedPort is >= 1 and <= 65535)
        {
            return (trimmed[..lastColon], parsedPort);
        }

        return (trimmed, null);
    }
}
