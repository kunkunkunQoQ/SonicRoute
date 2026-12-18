using System.Text.Json;
using System.Runtime.InteropServices;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginView(PluginUi client, string id, string slot, PluginUiTree tree) : IDisposable
{
    internal readonly PluginUi Client = client;
    internal readonly string Id = id, Slot = slot;
    internal readonly PluginUiTree Tree = tree;
    internal string PageLabel => Tree.PageTitle is { Length: > 0 } title ? $"{title} · {Client.Title}" :
        Client.HasMultipleUntitledPages ? $"{Client.Title} · {Id}" : Client.Title;
    internal readonly Dictionary<string, JsonElement[]> Lists = [];
    internal PluginSurface? Surface;
    private int _images;
    internal bool TryLoadImage() => _images++ < 16;
    internal string SurfaceId = "";
    internal bool Disposed { get; private set; }
    internal bool Visible => _windows.Count != 0 && !Disposed;
    private readonly HashSet<LayeredWindow> _windows = [];
    private long _next;
    private IDisposable? _deferred;
    private nint _owned;
    private uint _pid;
    private string? _position;
    private long _frameWindow, _lastAllocation;
    private int _frames;
    private static void RequireLimit(bool ok) { if (!ok) throw new InvalidDataException(); }

    internal void SetCommands(string key, JsonElement data)
    {
        var items = PluginDrawList.Validate(data);
        RequireLimit(key.Length <= 128 && (Lists.Count < 8 || Lists.ContainsKey(key)) &&
            Lists.Where(p => p.Key != key).Sum(p => p.Value.Length) + items.Length <= PluginCapabilities.CommandLimit);
        CountFrame();
        Lists[key] = items;
    }
    private void CountFrame()
    {
        long now = Environment.TickCount64;
        if (now - _frameWindow >= 1000) { _frameWindow = now; _frames = 0; }
        RequireLimit(++_frames <= PluginCapabilities.FrameLimit);
    }
    internal void UpdateSurface(string key, JsonElement data)
    {
        if (data.Get("plane").ValueKind == JsonValueKind.Undefined)
        {
            RequireLimit(key.Length <= 128 && (Surface != null || Client.CanMap));
            long now = Environment.TickCount64;
            RequireLimit(_lastAllocation == 0 || now - _lastAllocation >= 250);
            _lastAllocation = now;
            var surface = new PluginSurface(data.Int("width"), data.Int("height"));
            Surface?.Dispose();
            Surface = surface;
            SurfaceId = key;
            Client.Send(new("canvas.surface", Id: Id, Node: key, Map: surface.Name));
            return;
        }
        PluginManifest.Check(Surface != null && SurfaceId == key);
        CountFrame();
        int plane = data.Int("plane");
        Surface.Present(plane, data.Int("x", 0), data.Int("y", 0), data.Int("width", Surface.Width), data.Int("height", Surface.Height));
        Client.Send(new("surface.ack", Id: Id, Node: key, Value: plane.ToString()));
    }
    internal void Show(LayeredWindow window)
    {
        if (_windows.Add(window) && _windows.Count == 1) Client.Send(new("ui.resume", Id: Id));
    }
    internal void Hide(LayeredWindow window)
    {
        if (!_windows.Remove(window) || _windows.Count != 0) return;
        Surface?.ReleaseBitmaps();
        _deferred?.Dispose();
        _deferred = null;
        Client.Send(new("ui.suspend", Id: Id));
        SyncOwner(window, false);
    }
    internal void IconReady() => Client.Host.TryPost(Invalidate);
    internal void Invalidate()
    {
        if (!Visible || _deferred != null) return;
        long wait = _next - Environment.TickCount64;
        if (wait > 0) _deferred = Client.Host.ScheduleOnce(TimeSpan.FromMilliseconds(wait), Redraw);
        else Redraw();
        void Redraw()
        {
            _deferred = null;
            _next = Environment.TickCount64 + 17;
            foreach (var window in _windows) window.Invalidate();
        }
    }

    // The producer sets GWLP_HWNDPARENT on its own thread. Never synchronously
    // send messages to an untrusted HWND from the SonicRoute message pump.
    internal void Own(JsonElement data, uint pid)
    {
        RequireLimit(data.Get("hwnd") is { ValueKind: JsonValueKind.Number });
        nint hwnd = (nint)data.Get("hwnd").GetInt64();
        if (hwnd != 0)
        {
            GetWindowThreadProcessId(hwnd, out uint actual);
            RequireLimit(pid == actual && GetAncestor(hwnd, 2) == hwnd);
        }
        if (_owned != 0 && _owned != hwnd)
        {
            GetWindowThreadProcessId(_owned, out uint oldPid);
            if (oldPid == _pid) ShowWindowAsync(_owned, 0);
        }
        _owned = hwnd;
        _pid = pid;
        _position = null;
        foreach (var window in _windows) SyncOwner(window, true);
    }
    internal void SyncOwner(LayeredWindow w, bool show)
    {
        if (_owned == 0) return;
        GetWindowThreadProcessId(_owned, out uint actual);
        if (actual != _pid) { _owned = 0; return; }
        string position = $"{w.Handle},{w.LeftPx},{w.TopPx},{w.WidthPx},{w.HeightPx},{w.Dpi},{(show && w.IsVisible ? 1 : 0)},{(w.IsMinimized ? 1 : 0)}";
        if (_position == position) return;
        _position = position;
        Client.Send(new("window.owned", Id: Id, Value: position));
        if (!show) ShowWindowAsync(_owned, 0);
    }
    public void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        foreach (var window in _windows.ToArray()) { Hide(window); window.PluginInput?.Remove(this); }
        Surface?.Dispose();
        Surface = null;
        Lists.Clear();
        PluginUi.RefreshAnalysis();
    }
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32")] private static extern int ShowWindowAsync(nint hwnd, int command);
}
