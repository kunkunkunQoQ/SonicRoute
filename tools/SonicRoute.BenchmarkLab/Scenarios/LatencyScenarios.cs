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
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation" };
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
        int launches = Math.Clamp(context.Profile == TestProfile.Light ? 2 : context.Profile == TestProfile.Full ? 5 : 3, 1, 8);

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

        for (int i = 0; i < launches; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            using var sandbox = new SonicRouteSandbox();
            var control = sandbox.CreateControlClient(context.TargetExecutable);

            var sw = Stopwatch.StartNew();
            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, measureStartupLatency: true);
            monitor.Start();

            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            double ruleMs = sw.Elapsed.TotalMilliseconds;
            ruleReadyMs.Add(ruleMs);
            if (monitor.StartupLatencyMs.HasValue) inputIdleMs.Add(monitor.StartupLatencyMs.Value);

            var (ctrlOk, _, _) = await control.WaitForControlReadyAsync(monitor.Process, context.CancellationToken, 3000).ConfigureAwait(false);
            if (ctrlOk)
            {
                controlReadyMs.Add(sw.Elapsed.TotalMilliseconds);
                sandbox.MarkNativeControlAvailable();

                // On final launch, run repeated IPC & UI latency samples
                if (i == launches - 1)
                {
                    for (int k = 0; k < samples && !context.CancellationToken.IsCancellationRequested; k++)
                    {
                        var (st, rtt) = await control.TryGetStatusAsync(monitor.ProcessId, context.CancellationToken).ConfigureAwait(false);
                        if (st != null) ipcPingMs.Add(rtt); else ipcDropped++;
                        await Task.Delay(20, context.CancellationToken).ConfigureAwait(false);
                    }

                    if (context.AllowDesktopInteraction)
                    {
                        int uiCount = Math.Clamp(samples / 3, 2, 10);
                        for (int k = 0; k < uiCount && !context.CancellationToken.IsCancellationRequested; k++)
                        {
                            var wsw = Stopwatch.StartNew();
                            var (actReply, _) = await control.SendControlAsync(monitor.ProcessId, "activate", null, context.CancellationToken).ConfigureAwait(false);
                            bool vis = actReply == "ok" && await WindowProbe.WaitForMainWindowAsync(monitor.Process, context.CancellationToken, 3000).ConfigureAwait(false);
                            wsw.Stop();
                            if (vis) windowOpenMs.Add(wsw.Elapsed.TotalMilliseconds); else windowDropped++;
                            IntPtr hwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
                            if (hwnd != IntPtr.Zero) WindowProbe.TryCloseWindow(hwnd);
                            await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken, 2000).ConfigureAwait(false);

                            var (pReply, pMs) = await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
                            if (pReply == "ok") panelToggleMs.Add(pMs); else panelDropped++;
                            await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);

                            var (oReply, oMs) = await control.SendControlAsync(monitor.ProcessId, "osd", null, context.CancellationToken).ConfigureAwait(false);
                            if (oReply == "ok") osdTriggerMs.Add(oMs); else osdDropped++;
                        }
                    }
                    else
                    {
                        unmeasured.Add("MainWindow open / QuickPanel / OSD visual latency skipped (pass --allow-desktop-interaction to measure).");
                    }
                }
            }
            else if (i == launches - 1)
            {
                unmeasured.Add("NativeControl IPC ping unavailable (target lacks SonicRoute 2.00+ NativeControl pipe).");
            }

            if (monitor.Samples.Count < 4) await Task.Delay(650, context.CancellationToken).ConfigureAwait(false);
            finalMetrics = await monitor.StopAsync().ConfigureAwait(false);
            await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            finalTimeseries = monitor.Samples;
        }

        unmeasured.Add("GPU present / D2D first-rendered-frame photon latency (requires in-process DWM Present hook or high-speed camera).");

        var seriesList = new List<LatencySeries>
        {
            LatencySeries.FromSamples("Launch to RulePipe Ready", "Startup", ruleReadyMs, LatencyMeasurementMethod.DirectEndToEnd, notes: "Process.Start to verified RuleCommand named-pipe response."),
            LatencySeries.FromSamples("Launch to WaitForInputIdle", "StartupProxy", inputIdleMs, LatencyMeasurementMethod.OsProxy, notes: "Win32 WaitForInputIdle proxy; does not prove D2D first frame.")
        };
        if (controlReadyMs.Count > 0)
            seriesList.Add(LatencySeries.FromSamples("Launch to NativeControl Ready", "Startup", controlReadyMs, LatencyMeasurementMethod.DirectEndToEnd, notes: "Process.Start to verified NativeControl status reply."));
        if (ipcPingMs.Count > 0 || ipcDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("NativeControl Status IPC RTT", "ControlIPC", ipcPingMs, LatencyMeasurementMethod.DirectEndToEnd, ipcDropped, notes: "Named pipe request -> STA owner dispatch -> JSON status reply."));
        if (windowOpenMs.Count > 0 || windowDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("MainWindow Activate to Visible HWND", "UIWindow", windowOpenMs, LatencyMeasurementMethod.OsProxy, windowDropped, notes: "NativeControl activate -> EnumWindows visible >=500x300 HWND proxy."));
        if (panelToggleMs.Count > 0 || panelDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("QuickPanel Control IPC Dispatch RTT", "UIControl", panelToggleMs, LatencyMeasurementMethod.OsProxy, panelDropped, notes: "Control IPC Dispatch RTT for QuickPanel toggle (does not measure D2D present frame)."));
        if (osdTriggerMs.Count > 0 || osdDropped > 0)
            seriesList.Add(LatencySeries.FromSamples("OSD Control IPC Dispatch RTT", "UIControl", osdTriggerMs, LatencyMeasurementMethod.OsProxy, osdDropped, notes: "Control IPC Dispatch RTT for OSD preview trigger (does not measure D2D present frame)."));

        var primary = ipcPingMs.Count > 0 ? "NativeControl Status IPC RTT" : "Launch to RulePipe Ready";
        var report = new LatencyReport
        {
            PrimaryMetricName = primary,
            Series = seriesList,
            Stages = seriesList.Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            UnmeasuredSegments = unmeasured,
            BottleneckSummary = BuildBottleneckNote(seriesList)
        };

        return BuildResult(context, finalMetrics?.DurationSeconds ?? 1, 0, finalMetrics ?? new ProcessMetricSummary { MeasurementValid = false },
            finalTimeseries, new Dictionary<string, object> { ["LaunchIterations"] = launches, ["IpcSamples"] = ipcPingMs.Count },
            latency: report);
    }

    private static string BuildBottleneckNote(List<LatencySeries> series)
    {
        var slowest = series.Where(s => s.ValidSampleCount > 0).OrderByDescending(s => s.P95).FirstOrDefault();
        return slowest == null ? "No valid latency samples." : $"Highest P95 stage: {slowest.Name} (P50={slowest.P50:F2}ms, P95={slowest.P95:F2}ms, method={slowest.Method}).";
    }
}

public sealed class VolumeRoutingLatencyScenario : BaseLatencyScenario
{
    public override string Id => "volume_routing_latency";
    public override string Name => "Volume Control, Audio Routing & Rule Execution Latency";
    public override string Description => "Measures true end-to-end volume effectiveness (verified via WASAPI ISimpleAudioVolume inside owned worker), coalesced volume flush, per-app route switch, device/session enumeration, and automation rule execution latency.";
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
        sandbox.PopulateRules(3);
        double warmup = ResolveWarmup(context);

        int workerDurationMs = Math.Clamp((int)((warmup + iterations * 2.5 + 30.0) * 1000.0), 30000, 600000);
        using var worker = await IsolatedAudioSourceHandle.StartAsync(SelfExecutablePath(), workerDurationMs, 0.0005f, token: context.CancellationToken).ConfigureAwait(false);
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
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
        var ruleExecMs = new List<double>();
        int devDropped = 0, appDropped = 0, volDropped = 0, flushDropped = 0, routeDropped = 0, ruleDropped = 0;

        monitor.Start();
        var totalSw = Stopwatch.StartNew();

        for (int i = 0; i < iterations && !context.CancellationToken.IsCancellationRequested; i++)
        {
            // 1. Device enumeration latency
            var (dReply, dMs) = await control.SendControlAsync(monitor.ProcessId, "devices", new[] { "render" }, context.CancellationToken).ConfigureAwait(false);
            if (dReply.StartsWith('[')) deviceEnumMs.Add(dMs); else devDropped++;

            // 2. App session enumeration latency
            var (aReply, aMs) = await control.SendControlAsync(monitor.ProcessId, "apps", null, context.CancellationToken).ConfigureAwait(false);
            if (aReply.StartsWith('[')) appEnumMs.Add(aMs); else appDropped++;

            // 3. True End-to-End Volume Control Effectiveness Latency:
            // Send SonicRoute volume change -> poll ISimpleAudioVolume inside our owned audio worker until effective!
            // Note: SonicRoute NativeControl `volume` returns serialized JSON VolumeState {"Percent":..,"Muted":..,"Count":..} (not "ok").
            int targetVol = i % 2 == 0 ? 43 : 67;
            var vsw = Stopwatch.StartNew();
            var (vReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume", new[] { "render", pidStr, "level", targetVol.ToString() }, context.CancellationToken).ConfigureAwait(false);
            bool volConfirmed = false;
            if (IsVolumeWriteAccepted(vReply))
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
            if (queueAccepted && vfReply == "ok") volumeFlushMs.Add(fqSw.Elapsed.TotalMilliseconds); else flushDropped++;

            // 5. Per-app audio routing switch latency (only modifies our own disposable worker PID, guaranteed restore)
            var ep = endpoints[i % endpoints.Count];
            var rsw = Stopwatch.StartNew();
            bool routeSet = false;
            try
            {
                var (setR, _) = await control.SendControlAsync(monitor.ProcessId, "route", new[] { pidStr, "render", ep.Id }, context.CancellationToken).ConfigureAwait(false);
                routeSet = setR == "ok";
                var (readR, _) = await control.SendControlAsync(monitor.ProcessId, "route", new[] { pidStr, "render" }, context.CancellationToken).ConfigureAwait(false);
                rsw.Stop();
                if (setR == "ok" && readR.Equals(ep.Id, StringComparison.OrdinalIgnoreCase)) routeSwitchMs.Add(rsw.Elapsed.TotalMilliseconds);
                else routeDropped++;
            }
            finally
            {
                if (routeSet && !monitor.Process.HasExited)
                {
                    try { await control.SendControlAsync(monitor.ProcessId, "route", new[] { pidStr, "render", "default" }, CancellationToken.None, 3000).ConfigureAwait(false); } catch { }
                }
            }

            // 6. Automation rule execution latency (via RuleCommand pipe)
            var ruleSw = Stopwatch.StartNew();
            var ruleCode = await sandbox.RequestRuleAsync(monitor, sandbox.LastRuleName, context.CancellationToken).ConfigureAwait(false);
            ruleSw.Stop();
            if (ruleCode is "ok" or "step_failed") ruleExecMs.Add(ruleSw.Elapsed.TotalMilliseconds); else ruleDropped++;
        }

        if (totalSw.Elapsed.TotalSeconds < 0.7) await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var series = new List<LatencySeries>
        {
            LatencySeries.FromSamples("Volume Control End-to-End Effective", "VolumeE2E", volumeE2eMs, LatencyMeasurementMethod.DirectEndToEnd, volDropped,
                notes: "NativeControl volume write -> ISimpleAudioVolume::GetMasterVolume confirmed inside owned audio worker."),
            LatencySeries.FromSamples("Coalesced Volume Queue + Flush", "VolumeCoalesced", volumeFlushMs, LatencyMeasurementMethod.DirectEndToEnd, flushDropped,
                notes: "NativeControl volume-queue + volume-flush round-trip."),
            LatencySeries.FromSamples("Per-App Audio Route Switch + Verify", "Routing", routeSwitchMs, LatencyMeasurementMethod.DirectEndToEnd, routeDropped,
                notes: "AudioPolicyConfig route write + persisted endpoint readback verification on isolated worker PID."),
            LatencySeries.FromSamples("Automation Rule Command Execution", "Automation", ruleExecMs, LatencyMeasurementMethod.DirectEndToEnd, ruleDropped,
                notes: "RuleCommand named-pipe dispatch -> rule execution -> JSONL history flush -> reply."),
            LatencySeries.FromSamples("Audio Device Enumeration (render)", "Enumeration", deviceEnumMs, LatencyMeasurementMethod.DirectEndToEnd, devDropped,
                notes: "NativeControl devices render round-trip."),
            LatencySeries.FromSamples("Audio Session Enumeration (apps)", "Enumeration", appEnumMs, LatencyMeasurementMethod.DirectEndToEnd, appDropped,
                notes: "NativeControl apps enumeration round-trip.")
        };

        var report = new LatencyReport
        {
            PrimaryMetricName = "Volume Control End-to-End Effective",
            Series = series,
            Stages = series.Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            BottleneckSummary = $"Primary E2E Volume P50={series[0].P50:F2}ms / P95={series[0].P95:F2}ms; Route Switch P50={series[2].P50:F2}ms / P95={series[2].P95:F2}ms."
        };

        bool allCoreMeasured = volumeE2eMs.Count > 0 && volumeFlushMs.Count > 0 && routeSwitchMs.Count > 0;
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

    private static bool IsVolumeWriteAccepted(string reply)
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
    public override string Name => "Audio Capture Forwarding End-to-End & Staged Latency";
    public override string Description => "Measures true end-to-end audio capture-forwarding latency via QPC-aligned WASAPI pulse emission + target loopback recapture, single vs multi-output sync skew, plus SonicRoute internal MirrorMeasurement stages.";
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

        int pulses = Math.Max(4, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);

        int workerDurationMs = Math.Clamp((int)((warmup + pulses * 1.5 + 40.0) * 1000.0), 40000, 600000);
        using var source = await IsolatedAudioSourceHandle.StartAsync(SelfExecutablePath(), workerDurationMs, 0.0004f, token: context.CancellationToken).ConfigureAwait(false);
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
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
        int singleDropped = 0, multiDropped = 0;
        var unmeasured = new List<string>();
        var caveats = new List<string>
        {
            "DirectEndToEnd loopback recapture measures digital emission -> WASAPI mixer -> VAD\\Process_Loopback capture -> SonicRoute dispatch -> target WASAPI render -> target loopback recapture in the same QPC clock domain (excludes external DAC/speaker/air/microphone acoustic path)."
        };

        monitor.Start();
        var totalSw = Stopwatch.StartNew();

        MirrorStatusSnapshot? singleMirror = null;
        MirrorStatusSnapshot? multiMirror = null;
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

            using (var detector1 = new WasapiAudioHarness.LoopbackPulseDetector(extras[0].Id, threshold: 0.012f))
            {
                bool ready1 = await detector1.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false);
                if (ready1)
                {
                    for (int i = 0; i < pulses && !context.CancellationToken.IsCancellationRequested; i++)
                    {
                        long? emitQpc = await source.EmitPulseAsync(context.CancellationToken).ConfigureAwait(false);
                        if (emitQpc.HasValue)
                        {
                            detector1.Arm(emitQpc.Value);
                            long? arrivalQpc = detector1.WaitForPulse(350, context.CancellationToken);
                            if (arrivalQpc.HasValue && arrivalQpc.Value >= emitQpc.Value)
                                singleE2eMs.Add(TicksToMs(arrivalQpc.Value - emitQpc.Value));
                            else singleDropped++;
                        }
                        else singleDropped++;
                        await Task.Delay(140, context.CancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    unmeasured.Add($"Single-sink WASAPI loopback recapture unavailable on '{extras[0].Name}': {detector1.InitError ?? "timed out"}");
                }
            }

            (singleMirror, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);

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

                    using var d1 = new WasapiAudioHarness.LoopbackPulseDetector(extras[0].Id, threshold: 0.012f);
                    using var d2 = new WasapiAudioHarness.LoopbackPulseDetector(extras[1].Id, threshold: 0.012f);
                    bool r1 = await d1.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false);
                    bool r2 = await d2.WaitReadyAsync(4000, context.CancellationToken).ConfigureAwait(false);
                    if (r1 && r2)
                    {
                        for (int i = 0; i < pulses && !context.CancellationToken.IsCancellationRequested; i++)
                        {
                            long? emitQpc = await source.EmitPulseAsync(context.CancellationToken).ConfigureAwait(false);
                            if (emitQpc.HasValue)
                            {
                                d1.Arm(emitQpc.Value);
                                d2.Arm(emitQpc.Value);
                                var t1 = Task.Run(() => d1.WaitForPulse(350, context.CancellationToken), context.CancellationToken);
                                var t2 = Task.Run(() => d2.WaitForPulse(350, context.CancellationToken), context.CancellationToken);
                                await Task.WhenAll(t1, t2).ConfigureAwait(false);
                                long? a1 = t1.Result, a2 = t2.Result;
                                bool valid1 = a1.HasValue && a1.Value >= emitQpc.Value;
                                bool valid2 = a2.HasValue && a2.Value >= emitQpc.Value;
                                if (valid1) multiSink1E2eMs.Add(TicksToMs(a1!.Value - emitQpc.Value));
                                if (valid2) multiSink2E2eMs.Add(TicksToMs(a2!.Value - emitQpc.Value));
                                if (valid1 && valid2) interDeviceSkewMs.Add(Math.Abs(TicksToMs(a2!.Value - a1!.Value)));
                                else multiDropped++;
                            }
                            else multiDropped++;
                            await Task.Delay(140, context.CancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        unmeasured.Add($"Dual-sink loopback recapture unavailable: sink1={d1.InitError ?? (r1 ? "ok" : "timeout")}, sink2={d2.InitError ?? (r2 ? "ok" : "timeout")}");
                    }
                    (multiMirror, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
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

        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var series = new List<LatencySeries>();
        var stages = new List<LatencyStageBreakdown>();

        var activeMirror = multiMirror ?? singleMirror;
        if (activeMirror != null)
        {
            if (activeMirror.StartToFirstPacketMs.HasValue)
                stages.Add(new LatencyStageBreakdown { StageName = "Capture Activation -> First PCM Packet", Method = LatencyMeasurementMethod.InProcessTimestamp, MedianMs = activeMirror.StartToFirstPacketMs, MeanMs = activeMirror.StartToFirstPacketMs, Notes = "SonicRoute MirrorMeasurement.StartToFirstPacketMs (internal QPC)" });
            if (activeMirror.P99DispatchMs.HasValue)
                stages.Add(new LatencyStageBreakdown { StageName = "PCM Capture -> Sink Queue Dispatch (P99)", Method = LatencyMeasurementMethod.InProcessTimestamp, P99Ms = activeMirror.P99DispatchMs, Notes = "SonicRoute MirrorMeasurement.P99DispatchMs (internal QPC)" });
            foreach (var sink in activeMirror.Sinks)
            {
                if (sink.FirstSignalMs.HasValue)
                    stages.Add(new LatencyStageBreakdown { StageName = $"Render Commit First Signal ({ShortEp(sink.Endpoint)})", Method = LatencyMeasurementMethod.InProcessTimestamp, MedianMs = sink.FirstSignalMs, MeanMs = sink.FirstSignalMs, Notes = $"DesktopMirrorPlayer FirstSignalMs; SubmittedFrames={sink.SubmittedFrames}, Overflows={sink.OverflowFrames}" });
            }
        }

        series.Add(LatencySeries.FromSamples("Single-Output Loopback End-to-End", "EndToEndLoopback", singleE2eMs, LatencyMeasurementMethod.DirectEndToEnd, singleDropped,
            notes: $"Source emit QPC -> SonicRoute capture/forward -> WASAPI loopback recapture on '{extras[0].Name}'."));
        if (multiSink1E2eMs.Count > 0)
            series.Add(LatencySeries.FromSamples($"Multi-Output Sink 1 E2E ({extras[0].Name})", "MultiSink1", multiSink1E2eMs, LatencyMeasurementMethod.DirectEndToEnd, multiDropped));
        if (multiSink2E2eMs.Count > 0)
            series.Add(LatencySeries.FromSamples($"Multi-Output Sink 2 E2E ({extras[1].Name})", "MultiSink2", multiSink2E2eMs, LatencyMeasurementMethod.DirectEndToEnd, multiDropped));
        if (interDeviceSkewMs.Count > 0)
            series.Add(LatencySeries.FromSamples("Multi-Output Inter-Device Sync Skew", "SyncSkew", interDeviceSkewMs, LatencyMeasurementMethod.DirectEndToEnd,
                notes: "Absolute arrival time difference |T_sink2 - T_sink1| between two simultaneously forwarded endpoints."));
        if (setupLatencies.Count > 0)
            series.Add(LatencySeries.FromSamples("Forwarding Setup Control RTT", "ControlSetup", setupLatencies, LatencyMeasurementMethod.DirectEndToEnd));

        if (singleE2eMs.Count > 0)
            stages.Add(new LatencyStageBreakdown { StageName = "True Digital Loopback End-to-End (Single Sink)", Method = LatencyMeasurementMethod.DirectEndToEnd, MedianMs = series[0].P50, P95Ms = series[0].P95, P99Ms = series[0].P99, MeanMs = series[0].Mean, Notes = $"Valid={singleE2eMs.Count}, Dropped={singleDropped}" });
        else
            unmeasured.Add("Digital loopback pulse was not detected above threshold on target endpoint (endpoint may be hardware-muted or isolated). In-process MirrorMeasurement telemetry is retained without fabricating E2E numbers.");

        double? medianSkew = interDeviceSkewMs.Count > 0 ? LatencySeries.FromSamples("skew", "skew", interDeviceSkewMs, LatencyMeasurementMethod.DirectEndToEnd).P50 : null;
        string bottleneck = singleE2eMs.Count > 0
            ? $"Single-output E2E P50={series[0].P50:F2}ms, P95={series[0].P95:F2}ms, Jitter={series[0].JitterMs:F2}ms; internal P99 dispatch={activeMirror?.P99DispatchMs ?? 0:F3}ms" + (medianSkew.HasValue ? $"; dual-sink sync skew P50={medianSkew.Value:F2}ms." : ".")
            : $"Internal MirrorMeasurement active (packets={activeMirror?.Packets ?? 0}, P99 dispatch={activeMirror?.P99DispatchMs ?? 0:F3}ms); digital loopback E2E unmeasured.";

        var report = new LatencyReport
        {
            PrimaryMetricName = "Single-Output Loopback End-to-End",
            Series = series,
            Stages = stages,
            MultiOutputSyncSkewMs = medianSkew,
            BottleneckSummary = bottleneck,
            UnmeasuredSegments = unmeasured,
            Caveats = caveats
        };

        bool mirrorActive = activeMirror?.Active == true && activeMirror.Packets > 0;
        bool ok = mirrorActive && singleE2eMs.Count > 0;
        var execState = !mirrorActive ? ScenarioExecutionState.Failed
            : singleE2eMs.Count == 0 ? ScenarioExecutionState.EvidenceInsufficient
            : ScenarioExecutionState.Completed;
        string? errMsg = !mirrorActive
            ? "Capture forwarding was not confirmed active."
            : singleE2eMs.Count == 0
                ? "Capture forwarding was active, but zero digital loopback E2E pulses were detected above threshold."
                : null;

        return BuildResult(context, totalSw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["PrimarySink"] = extras[0].Name,
            ["SecondarySink"] = extras.Count >= 2 ? extras[1].Name : "None",
            ["SingleMirrorStatus"] = singleMirror ?? (object)"unavailable",
            ["MultiMirrorStatus"] = multiMirror ?? (object)"not_tested",
            ["LoopbackE2eSamples"] = singleE2eMs.Count,
            ["MultiSyncSkewSamples"] = interDeviceSkewMs.Count
        }, success: ok, errorMessage: errMsg, latency: report, state: execState);
    }

    private static string ShortEp(string id) => id.Length > 20 ? "..." + id[^16..] : id;
}

public sealed class AndroidTransportLatencyScenario : BaseLatencyScenario
{
    public override string Id => "android_transport_latency";
    public override string Name => "Android ADB / USB / Wi-Fi Transport & Clock-Sync Latency";
    public override string Description => "Measures ADB transport RTT, jitter, packet loss, and NTP-style 4-timestamp clock offset with explicit ±RTT/2 uncertainty bounds on a connected Android device.";
    public override BenchmarkModule Module => BenchmarkModule.Android;
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.CrossDeviceEstimated;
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
        int dropped = 0;

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < probes && !context.CancellationToken.IsCancellationRequested; i++)
        {
            var (ok, rtt, output) = await AndroidProbe.ExecuteAdbShellAsync(device.Serial, "echo BENCH_OK", 2000, context.CancellationToken).ConfigureAwait(false);
            if (ok && output.Contains("BENCH_OK", StringComparison.Ordinal)) adbRtts.Add(rtt); else dropped++;
            await Task.Delay(50, context.CancellationToken).ConfigureAwait(false);
        }

        double? clockOffsetMs = clockSync.Valid ? clockSync.OffsetMs : null;
        double? clockUncertaintyMs = clockSync.Valid ? clockSync.UncertaintyMs : null;

        // If Wi-Fi serial (ip:port), also measure ICMP ping RTT & packet loss
        var series = new List<LatencySeries>
        {
            LatencySeries.FromSamples($"ADB Shell RTT ({device.Transport})", "AdbTransport", adbRtts, LatencyMeasurementMethod.DirectEndToEnd, dropped,
                clockDomain: "LocalQpc", clockOffsetMs: clockOffsetMs, clockUncertaintyMs: clockUncertaintyMs,
                notes: $"Host QPC round-trip over 127.0.0.1:5037 -> {device.Serial} ({device.Model}).")
        };

        if (device.Transport == "WiFi" && device.Serial.Contains(':'))
        {
            string ip = device.Serial.Split(':')[0];
            var (pingRtts, pingLost) = await AndroidProbe.MeasureIcmpPingAsync(ip, Math.Min(probes, 20), 1000, context.CancellationToken).ConfigureAwait(false);
            series.Add(LatencySeries.FromSamples("Wi-Fi ICMP Network RTT", "NetworkRTT", pingRtts, LatencyMeasurementMethod.DirectEndToEnd, pingLost,
                clockDomain: "LocalQpc", clockOffsetMs: clockOffsetMs, clockUncertaintyMs: clockUncertaintyMs,
                notes: $"Direct LAN ICMP echo to {ip}."));
        }

        var unmeasured = new List<string>
        {
            "Phone screen capture -> PC D3D11 glass-to-glass display latency (requires high-speed camera or visual timestamp overlay; not fabricated).",
            "Android microphone/playback -> PC acoustic end-to-end latency (requires physical acoustic loopback rig; not fabricated).",
            "Input control touch/key event -> Android rendered UI frame response (requires visual frame capture on device)."
        };
        if (clockSync.Valid)
            unmeasured.Add($"Cross-device wall-clock offset estimated at {clockSync.OffsetMs:F1}ms with irreducible uncertainty ±{clockSync.UncertaintyMs:F1}ms (RTT/2).");

        var report = new LatencyReport
        {
            PrimaryMetricName = series[0].Name,
            Series = series,
            Stages = series.Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            UnmeasuredSegments = unmeasured,
            BottleneckSummary = $"ADB ({device.Transport}) P50={series[0].P50:F2}ms, P95={series[0].P95:F2}ms, Jitter={series[0].JitterMs:F2}ms, Loss={series[0].PacketLossPercent:F1}%."
        };

        // Keep lightweight valid metric summary for self-process (no SonicRoute launch required for pure transport probe)
        var metricSummary = new ProcessMetricSummary
        {
            DurationSeconds = Math.Max(0.5, sw.Elapsed.TotalSeconds),
            SampleCount = Math.Max(3, adbRtts.Count),
            MeasurementValid = adbRtts.Count > 0,
            SamplingQuality = new SamplingQuality { RequestedIntervalMs = context.SampleIntervalMs, SuitableForComparison = adbRtts.Count >= 3 }
        };

        return BuildResult(context, sw.Elapsed.TotalSeconds, 0, metricSummary, Array.Empty<ProcessSample>(), new Dictionary<string, object>
        {
            ["AndroidSerial"] = device.Serial,
            ["AndroidTransport"] = device.Transport,
            ["AndroidModel"] = device.Model,
            ["ClockSync"] = clockSync
        }, success: adbRtts.Count > 0, latency: report);
    }
}

public sealed class NetworkTransportLatencyScenario : BaseLatencyScenario
{
    public override string Id => "network_transport_latency";
    public override string Name => "Network RTT, Jitter, Packet Loss & Reconnect Latency";
    public override string Description => "Measures TCP handshake/reconnect RTT, payload echo RTT, jitter, and packet loss against loopback baseline or a specified LAN --host <ip[:port]>.";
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

        if (!string.IsNullOrWhiteSpace(context.TargetHost))
        {
            var (host, port) = ParseHostAndPort(context.TargetHost);
            targetDesc = context.TargetHost;

            var (pingRtts, pingLost) = await AndroidProbe.MeasureIcmpPingAsync(host, probes, 1000, context.CancellationToken).ConfigureAwait(false);
            series.Add(LatencySeries.FromSamples($"LAN ICMP RTT ({host})", "NetworkICMP", pingRtts, LatencyMeasurementMethod.DirectEndToEnd, pingLost));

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
                byte[] buf = new byte[1024];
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
                    catch { break; }
                }
            }, serverCts.Token);

            try
            {
                var (reconnectRtts, lostConn) = await AndroidProbe.MeasureTcpConnectRttAsync("127.0.0.1", port, probes, 1000, context.CancellationToken).ConfigureAwait(false);
                series.Add(LatencySeries.FromSamples("TCP Reconnect Handshake (Loopback)", "TcpReconnect", reconnectRtts, LatencyMeasurementMethod.DirectEndToEnd, lostConn));

                // Measure persistent-stream 960-byte (~5ms stereo 48kHz PCM packet) echo RTT & jitter
                var pcmRtts = new List<double>();
                int lostPkt = 0;
                using var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync(IPAddress.Loopback, port, context.CancellationToken).ConfigureAwait(false);
                using var stream = tcp.GetStream();
                byte[] tx = new byte[960], rx = new byte[960];
                for (int i = 0; i < probes && !context.CancellationToken.IsCancellationRequested; i++)
                {
                    var psw = Stopwatch.StartNew();
                    using var pktCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                    pktCts.CancelAfter(1500);
                    try
                    {
                        await stream.WriteAsync(tx, pktCts.Token).ConfigureAwait(false);
                        await stream.ReadExactlyAsync(rx, pktCts.Token).ConfigureAwait(false);
                        psw.Stop();
                        pcmRtts.Add(psw.Elapsed.TotalMilliseconds);
                    }
                    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
                    catch { lostPkt++; }
                    await Task.Delay(10, context.CancellationToken).ConfigureAwait(false);
                }
                series.Add(LatencySeries.FromSamples("960B Audio-Packet Stream RTT (Loopback)", "StreamPayloadRTT", pcmRtts, LatencyMeasurementMethod.DirectEndToEnd, lostPkt,
                    notes: "960-byte (5ms 48kHz stereo PCM16) round-trip baseline over TCP NoDelay."));
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask.ConfigureAwait(false); } catch { }
            }
        }

        if (sw.Elapsed.TotalSeconds < 0.5) await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
        var primary = series.LastOrDefault(s => s.ValidSampleCount > 0) ?? series.First();
        var report = new LatencyReport
        {
            PrimaryMetricName = primary.Name,
            Series = series,
            Stages = series.Select(s => new LatencyStageBreakdown { StageName = s.Name, Method = s.Method, MedianMs = s.P50, P95Ms = s.P95, P99Ms = s.P99, MeanMs = s.Mean, Notes = s.Notes }).ToList(),
            BottleneckSummary = $"{primary.Name}: P50={primary.P50:F3}ms, P95={primary.P95:F3}ms, Jitter={primary.JitterMs:F3}ms, Loss={primary.PacketLossPercent:F1}%.",
            Caveats = string.IsNullOrWhiteSpace(context.TargetHost)
                ? new List<string> { "Loopback baseline measures local Windows TCP stack overhead only. Pass --host <ip:port> to measure real LAN/Wi-Fi peer transport." }
                : new List<string>()
        };

        var metricSummary = new ProcessMetricSummary
        {
            DurationSeconds = Math.Max(0.5, sw.Elapsed.TotalSeconds),
            SampleCount = Math.Max(3, primary.ValidSampleCount),
            MeasurementValid = primary.ValidSampleCount > 0,
            SamplingQuality = new SamplingQuality { RequestedIntervalMs = context.SampleIntervalMs, SuitableForComparison = primary.ValidSampleCount >= 3 }
        };

        return BuildResult(context, sw.Elapsed.TotalSeconds, 0, metricSummary, Array.Empty<ProcessSample>(), new Dictionary<string, object>
        {
            ["TargetHost"] = targetDesc,
            ["Probes"] = probes
        }, success: primary.ValidSampleCount > 0, latency: report);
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
