using System.Runtime.InteropServices;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginApp(uint Pid, string? Process, string Label, bool Active, string? Target,
    string? Path = null, string? WindowTitle = null, string? Group = null, int? Volume = null, bool? Muted = null);
internal sealed record PluginStatus(string Version, string Edition, string Language, string? Render, string? Capture, string[] Online, string Theme, string Accent);
internal sealed record PluginRule(string Id, string Name, bool Enabled, int? Trigger = null, int? StepCount = null, bool? AutoRestore = null, bool? ActiveRestore = null);
internal sealed record PluginWrite(string Operation, string Result, int? Succeeded = null);
internal sealed record PluginEndpoint(string Id, string Name, string Flow, string? RawName = null, bool Hidden = false,
    int? SampleRate = null, int? Channels = null, int? BitsPerSample = null);
internal sealed record PluginRouteInfo(string Target, string[] Outputs, string? Group);
internal sealed record PluginGroupResult(string Id, string Operation);
internal sealed record PluginViewport(float Width, float Height, float DpiScale, int WidthPx, int HeightPx);

internal readonly record struct PluginEvent(string? Target = null, int? Percent = null, bool? Muted = null,
    long? Pid = null, long? Hwnd = null, long? Code = null, float? Level = null, float[]? Bins = null, string? Change = null,
    PluginEndpoint[]? Devices = null, PluginRouteInfo[]? Routes = null, string? Accent = null,
    string? Process = null, string? WindowTitle = null, string? Key = null,
    float? LevelL = null, float? LevelR = null, float? Rms = null)
{
    internal PluginFrame Frame(string topic) => new("event", Node: topic,
        Payload: JsonSerializer.SerializeToElement(this, PluginJson.Default.PluginEvent));
}

internal sealed partial class PluginHost
{
    internal static unsafe Dictionary<uint, string> SnapshotWindowTitles()
    {
        var titles = new Dictionary<uint, string>();
        var handle = GCHandle.Alloc(titles);
        try
        {
            EnumWindows(&CollectWindowTitle, GCHandle.ToIntPtr(handle));
        }
        finally { handle.Free(); }
        return titles;

        [UnmanagedCallersOnly]
        static int CollectWindowTitle(nint hwnd, nint param)
        {
            if (IsWindowVisible(hwnd) == 0 || GetWindow(hwnd, 4 /*GW_OWNER*/) != 0) return 1;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return 1;
            if (GCHandle.FromIntPtr(param).Target is not Dictionary<uint, string> map || map.ContainsKey(pid)) return 1;
            char* buf = stackalloc char[256];
            int len = InternalGetWindowText(hwnd, buf, 256);
            if (len > 0) map[pid] = new string(buf, 0, Math.Min(len, 255));
            return 1;
        }
    }

    [LibraryImport("user32.dll")]
    private static unsafe partial int EnumWindows(delegate* unmanaged<nint, nint, int> callback, nint param);

    [LibraryImport("user32.dll")]
    private static partial int IsWindowVisible(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hWnd, uint cmd);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [LibraryImport("user32.dll")]
    private static unsafe partial int InternalGetWindowText(nint hWnd, char* lpString, int nMaxCount);

    internal PluginApp DescribeApp(Core.Models.AudioAppInfo a, Core.AppConfig config,
        Dictionary<int, (int Percent, bool Muted)>? volumes = null, Dictionary<uint, string>? titles = null)
    {
        string? path = a.AppIdentityKey?.StartsWith("exe:", StringComparison.OrdinalIgnoreCase) == true ? a.AppIdentityKey[4..] : null;
        string? title = null;
        int? volume = null;
        bool? muted = null;
        if (!a.IsExternal && a.ProcessId > 0)
        {
            if (volumes != null && volumes.TryGetValue((int)a.ProcessId, out var v))
            {
                volume = v.Percent;
                muted = v.Muted;
            }
            if (titles != null && titles.TryGetValue(a.ProcessId, out var winTitle))
                title = winTitle;
            // Use PROCESS_QUERY_LIMITED_INFORMATION via QueryFullProcessImageNameW instead of
            // Process.MainModule (PROCESS_VM_READ) to stay fast and anti-cheat friendly.
            path ??= Ui.NativeAppIconService.TryResolveProcessPath((int)a.ProcessId);
        }
        else if (a.IsExternal && volumes != null)
        {
            try
            {
                var st = _audio.Volume(a);
                if (st.Count > 0) { volume = st.Percent; muted = st.Muted; }
            }
            catch { }
        }
        return new(a.ProcessId, a.ProcessName, Core.AppDisplayName.Get(a, config), a.HasActiveSession, PluginCapture.Target(a), path, title, _audio.Groups?.For(a)?.Id, volume, muted);
    }

    private long _nextOsd;
    private PluginSlot? _toastOwner;
    private IDisposable? _toastTimer;
    private string? _pendingToast;

    // Called on the owner thread. A restarted child cannot reset the host budget.
    internal string Notify(PluginSlot slot, string? text, long now)
    {
        if (!slot.Manifest.Permissions.Contains("osd.show")) return "error: denied";
        if (!PluginManifest.Label(text)) return "error: invalid_text";
        if (now < _nextOsd && _toastOwner != slot) return "error: throttled";
        _toastOwner = slot;
        _nextOsd = now + 500;
        if (now < slot.NextOsd && Shell != null)
        {
            _pendingToast = text;
            _toastTimer ??= Shell.ScheduleOnce(TimeSpan.FromMilliseconds(slot.NextOsd - now), () =>
            {
                _toastTimer = null;
                if (slot.Online && _toastOwner == slot && !_closed && _pendingToast != null)
                    Shell.PublishOsd(slot.Manifest.Title, _pendingToast);
            });
            return "ok";
        }
        _toastTimer?.Dispose();
        _toastTimer = null;
        slot.NextOsd = now + 80;
        Shell?.PublishOsd(slot.Manifest.Title, text!);
        return "ok";
    }

    internal static PluginFrame Reply(PluginFrame request, string result)
    {
        bool ok = !result.StartsWith("error:", StringComparison.Ordinal);
        if (ok && (request.Type.StartsWith("dsp.", StringComparison.Ordinal) || request.Type.StartsWith("peer.", StringComparison.Ordinal)
            || request.Type == "trigger" && request.Format == "json"))
            return new("reply", Id: request.Id, Ok: true, Payload: JsonElement.Parse(result));
        if (!ok || request.Type != "control" || request.Format != "json")
            return new("reply", Id: request.Id, Text: result, Ok: ok && request.Type == "osd.show");
        // Parse only known JSON results. Endpoint IDs are opaque, even if they look like JSON.
        bool structured = request.Verb is "rules" or "status" or "run-rule" or "devices" or "apps" or "current" or "outputs-get"
            or "volume" or "mute" or "mirror-status" or "mirror-gain" or "volume-links" or "mic-mute" or "auto-restore"
            or "diagnostics" or "hotkeys" or "bluetooth" or "airplay" or "windows-link" or "phone" ||
            request.Verb == "group" && request.Args is ["list" or "status" or "create" or "delete" or "rename" or "add" or "remove", ..];
        bool write = request.Verb is "default-set" or "outputs-set" or "cycle-output" ||
            request.Verb == "route" && request.Args?.Length > 2 || request.Verb == "group" && !structured;
        var payload = structured ? JsonElement.Parse(result) : write ?
            JsonSerializer.SerializeToElement(new PluginWrite(request.Verb!, result), PluginJson.Default.PluginWrite) :
            JsonSerializer.SerializeToElement(result, PluginJson.Default.String);
        return new("reply", Id: request.Id, Ok: true, Payload: payload);
    }
}
