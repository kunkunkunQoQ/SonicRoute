using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ProductAudio
{
    internal static readonly Guid SessionPeakMeter = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    internal Dictionary<int, float> ReadPeaks(int[] processes)
    {
        using var apt = new MtaScope();
        using var devices = new Endpoints();
        var result = new Dictionary<int, float>(processes.Length);
        VisitAll(devices, Flow.Render, (processId, state, control) =>
        {
            int pid = (int)processId;
            if (state != 1 || !processes.Contains(pid)) return;
            try
            {
                using var meter = control.Query(SessionPeakMeter);
                result[pid] = Math.Max(result.GetValueOrDefault(pid), Math.Clamp(meter.Scalar(3), 0f, 1f));
            }
            catch (COMException ex) { ExceptionDiagnostics.RecordRateLimited("ProductAudio.ReadPeaks", ex); }
        });
        return result;
    }

    internal static (float Peak, bool ActiveUnmuted) ReadSingleProcessActivePeak(int rootPid)
    {
        if (rootPid <= 0) return (0f, false);
        using var apt = new MtaScope();
        using var devices = new Endpoints();
        float maxPeak = 0f;
        bool activeUnmuted = false;
        VisitAll(devices, Flow.Render, (processId, state, control) =>
        {
            if (state != 1 || processId == 0) return;
            int pid = (int)processId;
            if (!AudioProcessTree.ContainsProcess(rootPid, pid)) return;
            try
            {
                using var vol = control.Query(Endpoints.SimpleVolume);
                var level = Endpoints.ReadVolume(vol, false);
                if (level.Muted || level.Level <= 0f) return;
                activeUnmuted = true;
                using var meter = control.Query(SessionPeakMeter);
                float peak = Math.Clamp(meter.Scalar(3), 0f, 1f);
                if (peak > maxPeak) maxPeak = peak;
            }
            catch (COMException ex) { ExceptionDiagnostics.RecordRateLimited("ProductAudio.DrmPeakProbe", ex); }
        });
        return (maxPeak, activeUnmuted);
    }
}
