using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class PluginView(PluginUi client, string id, string slot, PluginUiTree tree) : IDisposable
{
    internal readonly PluginUi Client = client;
    internal readonly string Id = id, Slot = slot;
    internal readonly PluginUiTree Tree = tree;
    internal readonly string NavigationId = slot == "main.sidebar" ? $"nav.plugin/{client.Slot.Manifest.Id}/{id}" : "";
    internal string PageAddress => $"plugin:{Client.Slot.Manifest.Id}/@page/{Id}";
    internal string[] Persist = [];
    internal JsonElement? MenuSpec;
    internal bool Frames;
    internal float MinWidth;
    private float _frameW = -1, _frameH = -1, _frameDpi = -1;
    private float _sentW = -1, _sentH = -1, _sentDpi = -1;
    private long _lastTick;
    internal void ObserveBounds(float width, float height, float dpiScale)
    {
        if (Client.Slot.Manifest.Ui != null || width <= 0 || height <= 0 || dpiScale <= 0) return;
        if (_frameW < 0 || width * height > _frameW * _frameH)
        {
            _frameW = width;
            _frameH = height;
            _frameDpi = dpiScale;
        }
    }
    internal void FlushResize()
    {
        if (_frameW < 0) return;
        float w = _frameW, h = _frameH, dpi = _frameDpi;
        _frameW = _frameH = _frameDpi = -1;
        if (!Visible || !Client.Online) return;
        if (_sentW >= 0 && MathF.Abs(w - _sentW) < 0.5f && MathF.Abs(h - _sentH) < 0.5f && MathF.Abs(dpi - _sentDpi) < 0.005f)
            return;
        _sentW = w; _sentH = h; _sentDpi = dpi;
        var vp = new PluginViewport(w, h, dpi, Math.Max(1, (int)MathF.Round(w * dpi)), Math.Max(1, (int)MathF.Round(h * dpi)));
        Client.Send(new("ui.resize", Id: Id, Payload: JsonSerializer.SerializeToElement(vp, PluginJson.Default.PluginViewport)));
    }
    internal void Tick()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - _lastTick < System.Diagnostics.Stopwatch.Frequency / 1000) return;
        _lastTick = now;
        if (Client.Slot.Session?.Congested == false) Client.Send(new("ui.frame", Id: Id, Value: System.Diagnostics.Stopwatch.GetElapsedTime(0, now).TotalMilliseconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
    }
    internal bool TrayShortcut;
    internal PluginNavigation Nav { get; private set; } = new();
    internal PluginNavPreference? Preference => Client.Slot.State.Navigation?.GetValueOrDefault(Id) is { Valid: true } p ? p : null;
    internal int Order => Preference?.Order ?? Nav.Order;
    internal bool Hidden => Preference?.Hidden ?? Nav.Hidden;
    internal string Group => Preference?.Group ?? Nav.Group;
    private long _navWindow;
    private int _navUpdates;

    internal void PatchNavigation(JsonElement data, bool initial = false)
    {
        PluginManifest.Check(Slot == "main.sidebar");
        long now = Environment.TickCount64;
        if (now - _navWindow >= 1000) { _navWindow = now; _navUpdates = 0; }
        PluginManifest.Check(initial || ++_navUpdates <= 10);
        var next = Nav.Patch(data);
        if (next == Nav) return;
        bool layout = next.Order != Nav.Order || next.Group != Nav.Group || next.Hidden != Nav.Hidden;
        Nav = next;
        if (!initial && (layout || !Hidden)) Client.Host?.PluginNavigationChanged(layout);
    }
    internal string PageLabel => Tree.PageTitle is { Length: > 0 } title ? $"{title} · {Client.Title}" :
        Client.HasMultipleUntitledPages ? $"{Client.Title} · {Id}" : Client.Title;
    internal readonly Dictionary<string, UiElement> Textures = [];
    internal readonly Dictionary<string, JsonElement[]> Lists = [];
    internal readonly Dictionary<string, CompiledDrawCommand[]> CompiledLists = [];
    private readonly Dictionary<AnalysisTarget, long> _audioVersions = [];
    internal bool ConsumeAudioVersion(AnalysisTarget key, long version)
    {
        if (_audioVersions.TryGetValue(key, out long prev) && prev == version) return false;
        _audioVersions[key] = version;
        return true;
    }
    internal PluginSurface? Surface;
    private int _images;
    internal void ClearImages()
    {
        Textures.Clear();
        _images = 0;
    }
    internal void SetStateValue(string key, string value)
    {
        var prior = Tree.Root;
        Tree.Set(key, value);
        if (prior != Tree.Root)
        {
            ClearImages();
            Client.UpdateVisibilityFlags();
        }
        Client.Slot.Persist(this, key);
    }
    internal bool TryLoadImage()
    {
        if (_images >= 128) return false;
        _images++;
        return true;
    }
    internal void ReleaseImage() { if (_images > 0) _images--; }
    internal string SurfaceId = "";
    internal bool Disposed { get; private set; }
    internal bool Visible => _windows.Count != 0 && !Disposed;
    private readonly HashSet<LayeredWindow> _windows = [];
    private long _lastAllocation;
    private static void RequireLimit(bool ok) { if (!ok) throw new InvalidDataException(); }

    internal bool SetCommands(string key, JsonElement data)
    {
        var items = PluginDrawList.Validate(data);
        RequireLimit(key.Length <= 128 && (Lists.Count < 64 || Lists.ContainsKey(key)) &&
            Lists.Where(p => p.Key != key).Sum(p => p.Value.Length) + items.Length <= PluginCapabilities.CommandLimit);
        if (Lists.TryGetValue(key, out var previous) && items.Length == previous.Length &&
            items.Zip(previous).All(pair => JsonElement.DeepEquals(pair.First, pair.Second))) return false;
        Lists[key] = items;
        CompiledLists[key] = PluginDrawList.Compile(items);
        return true;
    }
    internal bool UpdateSurface(string key, JsonElement data)
    {
        if (data.Get("plane").ValueKind == JsonValueKind.Undefined)
        {
            int width = data.Int("width"), height = data.Int("height");
            RequireLimit(key.Length <= 128 && Client.CanMap(this, width, height));
            long now = Environment.TickCount64;
            RequireLimit(_lastAllocation == 0 || now - _lastAllocation >= 250);
            _lastAllocation = now;
            var surface = new PluginSurface(width, height);
            Surface?.Dispose();
            Surface = surface;
            SurfaceId = key;
            Client.Send(new("canvas.surface", Id: Id, Node: key, Map: surface.Name));
            return true;
        }
        PluginManifest.Check(Surface != null && SurfaceId == key);
        int plane = data.Int("plane");
        bool changed = Surface.Present(plane, data.Int("x", 0), data.Int("y", 0), data.Int("width", Surface.Width), data.Int("height", Surface.Height));
        Client.Send(new("surface.ack", Id: Id, Node: key, Value: plane.ToString()));
        return changed;
    }
    internal void Show(LayeredWindow window)
    {
        if (!_windows.Add(window) || _windows.Count != 1) return;
        _audioVersions.Clear();
        Client.UpdateVisibilityFlags();
        PluginUi.AnalysisDirty = true;
        Client.InitialReading = true;
        Client.ResetTelemetryCache();
        Client.Send(new("ui.resume", Id: Id));
    }
    internal void Hide(LayeredWindow window)
    {
        if (!_windows.Remove(window) || _windows.Count != 0) return;
        _frameW = _frameH = _frameDpi = _sentW = _sentH = _sentDpi = -1;
        _audioVersions.Clear();
        Client.UpdateVisibilityFlags();
        PluginUi.AnalysisDirty = true;
        Surface?.ReleaseBitmaps();
        Client.Send(new("ui.suspend", Id: Id));
    }
    internal void IconReady() => Client.Host?.TryPost(Invalidate);
    internal void Invalidate()
    {
        foreach (var window in _windows) window.PluginFrame();
    }

    public void Dispose()
    {
        if (Disposed) return;
        Disposed = true;
        foreach (var window in _windows.ToArray()) { Hide(window); window.PluginInput?.Remove(this); }
        Surface?.Dispose();
        Surface = null;
        Lists.Clear();
        CompiledLists.Clear();
        _audioVersions.Clear();
        Client.UpdateVisibilityFlags();
        PluginUi.RefreshAnalysis();
    }
}
