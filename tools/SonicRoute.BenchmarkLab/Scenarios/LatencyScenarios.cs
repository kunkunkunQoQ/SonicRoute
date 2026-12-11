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
        TestProfile.Standard => 15,
        TestProfile.Full => 40,
        _ => 15
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int samples = Math.Max(3, ResolveIterations(context));
        var dispatch = new List<double>();
        int dispatchMisses = 0;
        double warmup = ResolveWarmup(context);
        var ruleReadyMs = new List<double>();
        var controlReadyMs = new List<double>();
        var inputIdleMs = new List<double>();
        var ipcPingMs = new List<double>();
        var windowOpenMs = new List<double>();
        var panelToggleMs = new List<double>();
        var osdTriggerMs = new List<double>();
        int ipcDropped = 0, windowDropped = 0, panelDropped = 0, osdDropped = 0;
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
                    // Only the isolated host's already existing message window. No activation or focus change.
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
                        if (vis) windowOpenMs.Add(wsw.Elapsed.TotalMilliseconds); else windowDropped++;
                        IntPtr hwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
                        if (hwnd != IntPtr.Zero) WindowProbe.TryCloseWindow(hwnd, monitor.ProcessId);
                        if (!await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken, 2000).ConfigureAwait(false))
                            throw new InvalidOperationException("Activation probe did not return to tray.");

                        var (pReply, pMs) = await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
                        if (pReply == "ok") panelToggleMs.Add(pMs); else panelDropped++;
                        await control.RequireOkAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);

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
        if (ipcPingMs.Count > 0 || ipcDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("NativeControl Status IPC RTT", "ControlIPC", ipcPingMs, LatencyMeasurementMethod.DirectEndToEnd, ipcDropped, notes: "Named pipe request -> STA owner dispatch -> JSON status reply."));
        if (dispatch.Count + dispatchMisses > 0)
            seriesList.Add(LatencySeries.FromSamples("Host window WM_NULL RTT", "UIThread", dispatch, LatencyMeasurementMethod.OsProxy, dispatchMisses,
                notes: "SendMessageTimeout WM_NULL to verified host HWND and return. Separate from IPC serialization, excludes input queue, rendering and presentation."));
        if (windowOpenMs.Count > 0 || windowDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("MainWindow Activate to Visible HWND", "UIWindow", windowOpenMs, LatencyMeasurementMethod.OsProxy, windowDropped, notes: "NativeControl activate -> EnumWindows visible >=500x300 HWND proxy."));
        if (panelToggleMs.Count > 0 || panelDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("QuickPanel Control IPC Dispatch RTT", "UIControl", panelToggleMs, LatencyMeasurementMethod.OsProxy, panelDropped, notes: "Control IPC Dispatch RTT for QuickPanel toggle (does not measure D2D present frame)."));
        if (osdTriggerMs.Count > 0 || osdDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("OSD Control IPC Dispatch RTT", "UIControl", osdTriggerMs, LatencyMeasurementMethod.OsProxy, osdDropped, notes: "Control IPC Dispatch RTT for OSD preview trigger (does not measure D2D present frame)."));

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
            finalTimeseries, new Dictionary<string, object> { ["LaunchIterations"] = 1, ["IpcSamples"] = ipcPingMs.Count, ["Requested"] = samples },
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

        double warmup = ResolveWarmup(context);

        int workerDurationMs = Math.Clamp((int)((warmup + iterations * 2.5 + 30.0) * 1000.0), 30000, 600000);
        using var worker = await IsolatedAudioSourceHandle.StartAsync(sandbox.CreateProbeExecutable(), workerDurationMs, 0.0005f, token: context.CancellationToken).ConfigureAwait(false);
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
        var volumeFlushMs = new List<double>();
        var routeSwitchMs = new List<double>();
        var volumeReadMs = new List<double>();
        int devDropped = 0, appDropped = 0, volDropped = 0, flushDropped = 0, routeDropped = 0;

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

            // 3. True End-to-End Volume Control Effectiveness Latency:
            // Send SonicRoute volume change -> poll ISimpleAudioVolume inside our owned audio worker until effective!
            // Note: SonicRoute NativeControl `volume` returns serialized JSON VolumeState {"Percent":..,"Muted":..,"Count":..} (not "ok").
            int targetVol = i % 2 == 0 ? 43 : 67;
            long readStart = Stopwatch.GetTimestamp();
            var initial = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
            if (initial != null) volumeReadMs.Add(Stopwatch.GetElapsedTime(readStart).TotalMilliseconds);
            if (initial != null && Math.Abs(initial.Value.Percent - targetVol) <= 1) targetVol = 37;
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

            // 4. Coalesced volume-queue + flush latency
            // Note: SonicRoute NativeControl `volume-queue` returns non-negative integer queue version (e.g. "1"), while `volume-flush` returns "ok".
            int queuedVol = i % 2 == 0 ? 55 : 71;
            var fqSw = Stopwatch.StartNew();
            var (vqReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume-queue", new[] { pidStr, queuedVol.ToString() }, context.CancellationToken).ConfigureAwait(false);
            var (vfReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume-flush", null, context.CancellationToken).ConfigureAwait(false);
            fqSw.Stop();
            bool queueAccepted = vqReply == "ok"
                || (int.TryParse(vqReply.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int qVer) && qVer >= 0);
            var flushed = await worker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false);
            if (queueAccepted && vfReply == "ok" && flushed.HasValue && Math.Abs(flushed.Value.Percent - queuedVol) <= 1)
                volumeFlushMs.Add(fqSw.Elapsed.TotalMilliseconds);
            else flushDropped++;

            // 5. Per-app audio routing switch latency (only modifies our own disposable worker PID, guaranteed restore)
            var ep = endpoints[i % endpoints.Count];
            double? routeMs = await control.MeasureRouteChangeAsync(monitor.Process, pidStr, ep.Id, context.CancellationToken).ConfigureAwait(false);
            if (routeMs.HasValue) routeSwitchMs.Add(routeMs.Value); else routeDropped++;
        }

        await monitor.CompleteObservationAsync(context.CancellationToken).ConfigureAwait(false);
        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var series = new List<LatencySeries>
        {
            LatencySeries.FromSamples("Volume request to first confirmed session readback", "VolumeE2E", volumeE2eMs, LatencyMeasurementMethod.DirectEndToEnd, volDropped,
                notes: "Before NativeControl write to first confirmed ISimpleAudioVolume readback in owned worker. Includes polling and IPC. Upper bound on session effect, excludes playout."),
            LatencySeries.FromSamples("Coalesced Volume Queue + Flush", "VolumeCoalesced", volumeFlushMs, LatencyMeasurementMethod.DirectEndToEnd, flushDropped,
                notes: "NativeControl volume-queue + volume-flush round-trip."),
            LatencySeries.FromSamples("Per-App Audio Route Switch + Verify", "Routing", routeSwitchMs, LatencyMeasurementMethod.DirectEndToEnd, routeDropped,
                notes: "AudioPolicyConfig route write + persisted endpoint readback verification on isolated worker PID."),
            LatencySeries.FromSamples("Worker volume readback RTT", "Probe", volumeReadMs, LatencyMeasurementMethod.DirectEndToEnd, iterations - volumeReadMs.Count,
                notes: "Independent read-only IPC cost. Included in the volume confirmation upper bound, never subtracted."),
            LatencySeries.FromSamples("Audio Device Enumeration (render)", "Enumeration", deviceEnumMs, LatencyMeasurementMethod.DirectEndToEnd, devDropped,
                notes: "NativeControl devices render round-trip."),
            LatencySeries.FromSamples("Audio Session Enumeration (apps)", "Enumeration", appEnumMs, LatencyMeasurementMethod.DirectEndToEnd, appDropped,
                notes: "NativeControl apps enumeration round-trip.")
        };

        var report = new LatencyReport
        {
            PrimaryMetricName = "Volume request to first confirmed session readback",
            Series = series,
            Stages = series.Where(s => s.ValidSampleCount > 0).Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            BottleneckSummary = string.Join(" · ", series.Where(s => s.ValidSampleCount > 0).Select(s => $"{s.Name} P50={s.P50:F2}ms (n={s.ValidSampleCount})"))
        };

        bool allCoreMeasured = !worker.HasExited && series.All(s => s.ValidSampleCount == iterations);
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
            ["VolumeFlushSamples"] = volumeFlushMs.Count,
            ["RouteConfirmedSamples"] = routeSwitchMs.Count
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
    private const int PulseObservationMs = 350;
    private const string PrimaryMetric = "Source to forwarded sink WASAPI onset";
    public override string Name => "Digital Forwarding · Paired WASAPI Onsets";
    public override string Description => "Pairs observed source and target mix onsets, checks source queue prediction separately and records inter-sink skew. Excludes physical playout.";
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.OsProxy;
    public override BenchmarkModule Module => BenchmarkModule.Forwarding;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "process_loopback", "multi_audio_endpoints" };
    public override IReadOnlyList<string> Tags => new[] { "latency", "audio", "forwarding", "loopback", "e2e", "sync-skew" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "端到端音频脉冲测量次数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 6,
        TestProfile.Standard => 15,
        TestProfile.Full => 35,
        _ => 15
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints();
        var extras = PickSecondaryRenderEndpoints(endpoints, 2);
        if (extras.Count < 1)
            return UnsupportedResult(context, "Requires at least 2 active render audio endpoints (default + >=1 secondary) for forwarding latency.", "multi_audio_endpoints");

        var origin = endpoints.SingleOrDefault(e => e.Flow == "Render" && e.IsDefaultMultimedia);
        if (origin == null) return UnsupportedResult(context, "No uniquely identified default multimedia source.", "audio_render_endpoint");
        int pulses = Math.Max(4, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);

        int workerDurationMs = Math.Clamp((int)((warmup + pulses * 1.5 + 40.0) * 1000.0), 40000, 600000);
        using var source = await IsolatedAudioSourceHandle.StartAsync(sandbox.CreateProbeExecutable(), workerDurationMs, 0.0004f, endpointId: origin.Id, token: context.CancellationToken).ConfigureAwait(false);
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
        string pidStr = source.ProcessId.ToString();
        var setupLatencies = new List<double>();
        var singleE2eMs = new List<double>();
        var multiSink1E2eMs = new List<double>();
        var multiSink2E2eMs = new List<double>();
        var interDeviceSkewMs = new List<double>();
        int singleAttempts = 0, dualAttempts = 0;
        var attempts = new List<PulseRecord>();
        var controls = new List<object>();
        var formats = new List<string>();
        bool quiet = true;
        using var sourceDetector = new WasapiAudioHarness.LoopbackPulseDetector(origin.Id, 0.012f);
        if (!await sourceDetector.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
            return UnsupportedResult(context, "Source WASAPI loopback unavailable: " + sourceDetector.InitError, "audio_render_endpoint");
        int singleRejectedPackets = 0, sink1RejectedPackets = 0, sink2RejectedPackets = 0;
        var unmeasured = new List<string>();
        var caveats = new List<string>
        {
            "Paired WASAPI digital mix onsets on the same QPC timeline. Both timestamps use packet QPC in 100 ns units plus the detected frame offset. Render padding is an independent prediction only. This offset excludes the source application queue and physical output.",
            "Packets with missing, implausible or flagged timestamps/discontinuities are excluded. Two consecutive 2 ms 1 kHz checks are required, across packet boundaries only when device frames and QPC are contiguous. A different sustained 1 kHz tone can still interfere. External DAC, speaker, air and microphone delay are not measured.",
            "A loopback group needs at least four valid pulses and at least 80% of its planned pulses. Counts below this threshold are descriptive, not a passing comparison."
        };

        monitor.Start();
        var totalSw = Stopwatch.StartNew();

        MirrorObservation? singleStart = null, singleEnd = null, multiStart = null, multiEnd = null;
        try
        {
            // Phase 1: Single forwarded sink
            var setSw = Stopwatch.StartNew();
            var (set1, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel, extras[0].Id }, context.CancellationToken).ConfigureAwait(false);
            setSw.Stop();
            if (set1 == "ok") setupLatencies.Add(setSw.Elapsed.TotalMilliseconds);
            else
            {
                await monitor.StopAsync().ConfigureAwait(false);
                await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
                return BuildResult(context, totalSw.Elapsed.TotalSeconds, warmup, new ProcessMetricSummary { MeasurementValid = false, MeasurementError = set1 },
                    monitor.Samples, new Dictionary<string, object> { ["OutputsSetReply"] = set1 }, success: false, errorMessage: $"Failed to configure forwarding: {set1}");
            }

            await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
            singleStart = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);

            using var detector1 = new WasapiAudioHarness.LoopbackPulseDetector(extras[0].Id, 0.012f);
            if (await detector1.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
                await MeasureGroupAsync("Single", detector1, null).ConfigureAwait(false);
            else unmeasured.Add("First sink loopback unavailable: " + detector1.InitError);
            singleRejectedPackets = detector1.RejectedTimestampPackets;

            singleEnd = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);

            // Phase 2: Multi-output (2 secondary endpoints) to measure multi-output delta & inter-device sync skew
            if (extras.Count >= 2)
            {
                var set2Sw = Stopwatch.StartNew();
                var (set2, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel, extras[0].Id, extras[1].Id }, context.CancellationToken).ConfigureAwait(false);
                set2Sw.Stop();
                if (set2 == "ok")
                {
                    setupLatencies.Add(set2Sw.Elapsed.TotalMilliseconds);
                    await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
                    multiStart = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);

                    using var d2 = new WasapiAudioHarness.LoopbackPulseDetector(extras[1].Id, 0.012f);
                    if (detector1.InitError == null && await d2.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false))
                        await MeasureGroupAsync("Dual", detector1, d2).ConfigureAwait(false);
                    else unmeasured.Add("Dual loopback unavailable: " + (detector1.InitError ?? d2.InitError));
                    sink1RejectedPackets = detector1.RejectedTimestampPackets - singleRejectedPackets;
                    sink2RejectedPackets = d2.RejectedTimestampPackets;
                    multiEnd = await MirrorTelemetry.ObserveAsync(control, monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    unmeasured.Add($"Dual-sink forwarding setup failed: {set2}");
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
                try { await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel }, CancellationToken.None, 3000).ConfigureAwait(false); } catch { }
            }
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var series = new List<LatencySeries>();
        var stages = new List<LatencyStageBreakdown>();

        var singleMirror = singleEnd?.Status;
        var multiMirror = multiEnd?.Status;
        var activeMirror = multiMirror ?? singleMirror;
        if (activeMirror != null)
            MirrorTelemetry.AppendRouteLandmarks(activeMirror, stages);

        var counterWindows = new List<MirrorCounterWindow>();
        AppendWindow("Single sink", singleStart, singleEnd, [extras[0].Id]);
        if (extras.Count >= 2)
            AppendWindow("Dual sink", multiStart, multiEnd, [extras[0].Id, extras[1].Id]);

        caveats.Add("Counter windows are deltas of product mirror-status readings bracketed by same-host Stopwatch QPC. Capture throughput is canonical PCM16 bytes/sec; render submissions are endpoint frames/sec. Overflow frames and empty-after-start events are distinct product counters; no loss percentage is inferred from mixed frame domains.");
        unmeasured.Add("Steady-state source endpoint marker-to-capture delivery, queue residence, and render-commit-to-playout are not exposed by mirror-status as correlated packet timestamps.");
        void AppendWindow(string phase, MirrorObservation? begin, MirrorObservation? end, string[] endpoints)
        {
            var window = MirrorTelemetry.TryBuildWindow(phase, begin, end, endpoints, Stopwatch.Frequency);
            if (window == null)
            {
                unmeasured.Add($"{phase} capture/render throughput and loss counters: no pair of valid monotonic snapshots from the same route.");
                return;
            }
            counterWindows.Add(window);
            if (window.MissingSinks.Count != 0)
                unmeasured.Add($"{phase} endpoint counters unavailable or reset for: {string.Join(", ", window.MissingSinks)}.");
        }

        async Task MeasureGroupAsync(string phase, WasapiAudioHarness.LoopbackPulseDetector first, WasapiAudioHarness.LoopbackPulseDetector? second)
        {
            var token = context.CancellationToken;
            var probes = second == null ? new[] { sourceDetector, first } : new[] { sourceDetector, first, second };
            // Negative control before each route, with the test source running but no marker.
            long start = Stopwatch.GetTimestamp();
            foreach (var probe in probes) probe.Arm(start);
            var ambient = await Task.WhenAll(probes.Select(p => p.WaitForPulseAsync(100, token))).ConfigureAwait(false);
            foreach (var probe in probes) probe.Disarm();
            var rates = probes.Select(p => p.SampleRate).ToArray();
            formats.Add(phase + ":" + string.Join("/", rates) + " Hz");
            controls.Add(new { Phase = phase, AmbientMarkerQpc = ambient, SampleRatesHz = rates });
            if (ambient.Any(t => t.HasValue))
            {
                quiet = false;
                unmeasured.Add(phase + ": marker-like audio in the pre-trigger control. Attribution is uncertain.");
            }
            for (int i = 0; i < pulses; i++)
            {
                token.ThrowIfCancellationRequested();
                bool dual = second != null;
                if (dual) dualAttempts++; else singleAttempts++;
                long arm = Stopwatch.GetTimestamp();
                foreach (var probe in probes) probe.Arm(arm);
                long? predicted = await source.EmitPulseAsync(token).ConfigureAwait(false);
                var values = await Task.WhenAll(probes.Select(p => p.WaitForPulseAsync(PulseObservationMs + 50, token))).ConfigureAwait(false);
                foreach (var probe in probes) probe.Disarm();
                long? from = values[0], a = values[1], other = dual ? values[2] : null;
                double? residual = from.HasValue && predicted.HasValue ? TicksToMs(from.Value - predicted.Value) : null;
                bool matched = predicted >= arm && residual is >= -50 and <= 50;
                double? Delay(long? to) => matched && TryMeasurePulse(from!.Value, to, Stopwatch.Frequency, out double d) ? d : null;
                double? firstDelay = Delay(a), secondDelay = Delay(other);
                attempts.Add(new(phase, i + 1, arm, predicted, from, a, other, residual, firstDelay, secondDelay));
                if (firstDelay is double one) (dual ? multiSink1E2eMs : singleE2eMs).Add(one);
                if (secondDelay is double two) multiSink2E2eMs.Add(two);
                if (firstDelay.HasValue && secondDelay.HasValue) interDeviceSkewMs.Add(Math.Abs(secondDelay.Value - firstDelay.Value));
                if (i + 1 < pulses) await Task.Delay(140, token).ConfigureAwait(false);
            }
            foreach (var probe in probes.Where(p => p.InitError != null))
            {
                quiet = false;
                unmeasured.Add(phase + ": loopback failed: " + probe.InitError);
            }
        }

        const string estimateNotes = "Observed default-source mix marker to matched forwarded mix marker. Same QPC. A digital offset, not acoustic latency. Signed source-prediction residuals and all misses are in PulseAttempts.";
        int singleDropped = pulses - singleE2eMs.Count;
        int sink1Dropped = pulses - multiSink1E2eMs.Count;
        int sink2Dropped = pulses - multiSink2E2eMs.Count;
        int pairDropped = pulses - interDeviceSkewMs.Count;
        bool singleSufficient = HasEnoughSamples(singleE2eMs.Count, pulses);
        bool dualSufficient = extras.Count < 2 || HasEnoughSamples(interDeviceSkewMs.Count, pulses);

        var single = LatencySeries.FromSamples(PrimaryMetric, "PairedDigitalOnsets", singleE2eMs, Methodology, singleDropped,
            notes: $"{estimateNotes} Sink='{extras[0].Name}'.");
        single.CaptureFormat = string.Join(", ", formats);
        series.Add(single);
        if (extras.Count >= 2)
        {
            series.Add(LatencySeries.FromSamples($"Multi-Output Sink 1 Observed Offset ({extras[0].Name})", "MultiSink1", multiSink1E2eMs, Methodology, sink1Dropped, notes: estimateNotes));
            series.Add(LatencySeries.FromSamples($"Multi-Output Sink 2 Observed Offset ({extras[1].Name})", "MultiSink2", multiSink2E2eMs, Methodology, sink2Dropped, notes: estimateNotes));
        }

        double? medianSkew = null;
        if (extras.Count >= 2)
        {
            var skew = LatencySeries.FromSamples("Multi-Output Loopback Onset Skew", "SyncSkew", interDeviceSkewMs, Methodology, pairDropped,
                notes: "Absolute difference between tone-confirmed onsets with valid target WASAPI QPC for the same pulse attempt; excludes acoustic skew.");
            series.Add(skew);
            if (dualSufficient) medianSkew = skew.P50;
        }
        if (setupLatencies.Count > 0)
            series.Add(LatencySeries.FromSamples("Forwarding Setup Control RTT", "ControlSetup", setupLatencies, LatencyMeasurementMethod.DirectEndToEnd));

        if (singleSufficient)
            stages.Add(new LatencyStageBreakdown { StageName = "Paired Digital Onsets (Single Sink)", Method = Methodology, MedianMs = single.P50, P95Ms = single.P95, P99Ms = single.P99, MeanMs = single.Mean, Notes = $"Valid={singleE2eMs.Count}, Dropped={singleDropped}. {estimateNotes}" });
        else
            unmeasured.Add($"Single-sink loopback estimate lacks sufficient pulse evidence: {singleE2eMs.Count}/{pulses} valid ({singleAttempts} attempted).");
        if (!dualSufficient)
            unmeasured.Add($"Paired loopback onset skew lacks sufficient pulse evidence: {interDeviceSkewMs.Count}/{pulses} valid pairs ({dualAttempts} attempted).");

        string bottleneck = singleSufficient
            ? $"Paired single-output onset offset P50={single.P50:F2}ms, P95={single.P95:F2}ms, Jitter={single.JitterLabel}" + (medianSkew.HasValue ? $"; dual-sink onset skew P50={medianSkew.Value:F2}ms." : ".")
            : "Paired single-output onset offset has insufficient pulse evidence.";
        if (activeMirror?.P99DispatchMs is double dispatchP99 && double.IsFinite(dispatchP99) && dispatchP99 >= 0)
            bottleneck += $" Rolling dispatch callback P99={dispatchP99:F3}ms.";
        foreach (var window in counterWindows)
            bottleneck += $" {window.Phase}: captured {window.CapturedPcmFramesPerSecond:F0} frames/s, {window.CaptureDiscontinuities} capture discontinuities; see MirrorCounterWindows for endpoint deltas.";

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
            ["PulseAttempts"] = attempts,
            ["NegativeControls"] = controls,
            ["AttributionRule"] = "Render prediction must follow arm, source onset within ±50 ms of prediction, target delay 0..350 ms. Outside values retained as raw QPC, no subtraction of prediction error.",
            ["PrimarySink"] = extras[0].Name,
            ["SecondarySink"] = extras.Count >= 2 ? extras[1].Name : "None",
            ["SingleMirrorStatus"] = singleMirror ?? (object)"unavailable",
            ["MultiMirrorStatus"] = multiMirror ?? (object)"not_tested",
            ["PairedDigitalOnsetCount"] = singleE2eMs.Count,
            ["QpcFrequencyHz"] = Stopwatch.Frequency,
            ["MultiSyncSkewSamples"] = interDeviceSkewMs.Count,
            ["MirrorCounterWindows"] = counterWindows,
            ["SingleLoopbackPlanned"] = pulses,
            ["SingleLoopbackAttempts"] = singleAttempts,
            ["SingleLoopbackMisses"] = singleDropped,
            ["SingleLoopbackRejectedTimestampPackets"] = singleRejectedPackets,
            ["DualLoopbackPlanned"] = extras.Count >= 2 ? pulses : 0,
            ["DualLoopbackAttempts"] = dualAttempts,
            ["DualLoopbackSink1Misses"] = sink1Dropped,
            ["DualLoopbackSink2Misses"] = sink2Dropped,
            ["DualLoopbackPairMisses"] = pairDropped,
            ["DualLoopbackSink1RejectedTimestampPackets"] = sink1RejectedPackets,
            ["DualLoopbackSink2RejectedTimestampPackets"] = sink2RejectedPackets
        }, success: ok, errorMessage: errMsg, latency: report, state: execState);
    }

    private sealed record PulseRecord(string Phase, int Index, long ArmQpc, long? PredictedSourceQpc, long? SourceQpc,
        long? Target1Qpc, long? Target2Qpc, double? ObservedMinusPredictedMs, double? Delay1Ms, double? Delay2Ms);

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
