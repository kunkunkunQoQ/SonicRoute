using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SonicRoute.Native.Product.Views;
using SonicRoute.Native.Ui;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record PluginHit(PluginView View, UiElement Element, string Context, UiRect Clip,
    Matrix3x2 Inverse, UiRect Bounds, UiThemePalette Theme, string Region = "", UiCursorKind Cursor = UiCursorKind.Arrow,
    JsonElement RegionData = default)
{
    internal PluginView[]? Overflow { get; init; }
    internal string Id => Region.Length > 0 ? Region : Element.Id;
    internal static string ControlKey(PluginView view, string context, string id) =>
        $"{view.Client.Slot.Manifest.Id}/{view.Id}/{context}/{id}";
    internal string ControlId => ControlKey(View, Context, Id);
    internal Vector2 Local(float x, float y) => Vector2.Transform(new(x, y), Inverse) - new Vector2(Bounds.X, Bounds.Y);
    internal bool Contains(float x, float y)
    {
        if (!Clip.Contains(x, y)) return false;
        var point = Local(x, y);
        return point.X >= 0 && point.Y >= 0 && point.X < Bounds.Width && point.Y < Bounds.Height;
    }
    internal bool Same(PluginHit? hit) => hit != null && hit.View == View && hit.Element.Id == Element.Id &&
        hit.Region == Region && hit.Context == Context;
    internal void HoverEvent(bool entering, Vector2 point)
    {
        string field = entering ? "onEnter" : "onLeave";
        string action = RegionData.Str(field, Element.Data.Str(field));
        if (Element.Type == "canvas" || action.Length != 0)
            Event(entering ? "enter" : "leave", x: point.X, y: point.Y, key: action.Length == 0 ? null : action);
    }
    internal void Event(string name, string? value = null, float x = 0, float y = 0, string? key = null)
    {
        if (View.Disposed) return;
        if (View.Client.Slot.Manifest.Ui != null)
        {
            if (name == "menu")
                View.Client.Invoke(Element.Data.Str("onMenu", value ?? ""), View, value, Context);
            else if (name is "onClick" or "onDoubleClick" or "onRightClick" or "change")
                View.Client.Invoke(Element.Data.Str(name == "change" ? "onChange" : name), View, value, Context, name == "change");
            return;
        }
        var local = Local(x, y);
        View.Client.Send(new("ui.event", Id: View.Id, Node: Id, Verb: name, Value: value, Text: Context,
            Args: [UiData.F(local.X), UiData.F(local.Y), UiData.F(Bounds.Width), UiData.F(Bounds.Height), key ?? Element.Data.Str(name)]));
    }
    internal void Change(string value)
    {
        if (View.Disposed || !View.Visible || value.Length > 32768) return;
        if (Element.Bind != "")
        {
            try { View.SetStateValue(Element.Bind, value); }
            catch (InvalidDataException) { return; }
        }
        Event("change", value, key: Element.Bind);
        View.Invalidate();
    }
}

internal sealed partial class PluginInput(LayeredWindow window)
{
    private readonly HashSet<PluginView> _shown = [], _frame = [];
    private readonly List<PluginHit> _hits = [];
    internal PluginHit? Hover, Press, Focus;
    private UiMouseButton _pressButton;
    private LayeredWindow? _popup;
    private int _modalDepth;
    internal bool HasOpenPopup => _modalDepth > 0 || (_popup is { IsDisposed: false, IsVisible: true });
    private void ShowPopup(Func<LayeredWindow?> open)
    {
        ClosePopup();
        _modalDepth++;
        try { _popup = open(); }
        finally { _modalDepth--; }
    }
    internal void ClosePopup()
    {
        if (_popup is { } popup)
        {
            _popup = null;
            if (!popup.IsDisposed) popup.CloseWindow();
        }
    }
    private T RunModal<T>(Func<T> call)
    {
        _modalDepth++;
        try { return call(); }
        finally { _modalDepth--; }
    }
    private Vector2 _pointer;
    internal UiCursorKind? ActiveCursor => (Press ?? Hover)?.Cursor;
    internal bool Animating;
    internal static UiCursorKind ParseCursor(string? name, UiElement n, string region = "") => name switch
    {
        "arrow" or "default" => UiCursorKind.Arrow,
        "hand" or "pointer" => UiCursorKind.Hand,
        "text" or "ibeam" => UiCursorKind.IBeam,
        "crosshair" => UiCursorKind.Crosshair,
        "move" or "grab" or "grabbing" => UiCursorKind.SizeAll,
        "ew" or "ew-resize" or "col-resize" => UiCursorKind.SizeWE,
        "ns" or "ns-resize" or "row-resize" => UiCursorKind.SizeNS,
        "nwse" or "nwse-resize" => UiCursorKind.SizeNWSE,
        "nesw" or "nesw-resize" => UiCursorKind.SizeNESW,
        _ => region == "@grip" ? UiCursorKind.SizeNS :
             n.Type is "text_input" or "search" ? UiCursorKind.IBeam :
             region is "@collapse" or "@more" || n.IsInteractive || n.Type == "dock_rail"
                 || n.Data.Str("openPage") != "" || n.Data.Str("onClick") != ""
                 ? UiCursorKind.Hand : UiCursorKind.Arrow
    };
    private int _point = -1;
    private float _knobLastY, _knobRatio;
    private InlineEditHost? _edit;
    internal readonly UiHitMap Controls = new();
    private bool _motion;
    internal int Duration(UiElement node) => _motion ? (int)node.Style.Num("transition", 120, 0, 600) : 0;
    internal void Begin()
    {
        _edit?.BeginLayout();
        _frame.Clear();
        _hits.Clear();
        Animating = false;
        _motion = LayeredWindow.ClientAreaAnimationsEnabled();
        Controls.Clear();
        Controls.Preview(Hover?.ControlId, Press?.ControlId);
        Controls.PrepareInteraction(_motion && (Hover == null || Duration(Hover.Element) > 0));
        Animating = Controls.AdvanceInteraction(System.Diagnostics.Stopwatch.GetTimestamp());
        Budget = FrameBudget;
    }
    private const int FrameBudget = 4 * (PluginCapabilities.CommandLimit + PluginUiTree.MaxNodes);
    internal int Budget = FrameBudget;
    internal void Include(PluginView view)
    {
        if (!_frame.Add(view)) return;
        view.Show(window);
        if (view.Frames && view.Client.Online && window.IsVisible && !window.IsMinimized)
        {
            Animating = true;
            view.Tick();
        }
    }
    internal void Remove(PluginView v)
    {
        _shown.Remove(v);
        _frame.Remove(v);
        _hits.RemoveAll(h => h.View == v);
        if (Hover?.View == v) Hover = null;
        if (Press?.View == v)
        {
            if (Press.Region == "@list_scroll") Press.Element.MotionFor(Press.Context).List?.Scroll.EndDrag();
            Press = null;
        }
        if (Focus?.View == v) Blur();
    }
    internal void End()
    {
        foreach (var view in _shown) if (!_frame.Contains(view)) view.Hide(window);
        _shown.Clear();
        _shown.UnionWith(_frame);
        foreach (var view in _frame) view.FlushResize();
        if (Focus is { } priorFocus)
        {
            var nextFocus = _hits.FindLast(priorFocus.Same);
            if (nextFocus == null) Blur();
            else Focus = nextFocus;
        }
        if (Press is { } priorPress)
        {
            var nextPress = _hits.FindLast(priorPress.Same);
            if (nextPress == null)
            {
                if (priorPress.Region == "@list_scroll") priorPress.Element.MotionFor(priorPress.Context).List?.Scroll.EndDrag();
                Press = null;
            }
            else Press = nextPress;
        }
        if (Hover is { } prior)
        {
            Hover = _hits.FindLast(prior.Same);
            if (Hover == null && _frame.Contains(prior.View)) prior.HoverEvent(false, _pointer);
        }
        if (_edit?.IsOpen == true) _edit.FinishLayout(window);
        if (Animating) window.PluginFrame();
        if (PluginUi.AnalysisDirty) PluginUi.RefreshAnalysis();
    }
    internal void Clear()
    {
        ClosePopup();
        Begin();
        End();
        Blur();
    }
    private void Blur()
    {
        if (Focus?.Element.Type == "hotkey_recorder") Focus.View.Client.Host.HoldHotkeys(false);
        _surrogate = default;
        Focus = null;
        _edit?.Close(commit: true, viaEnter: false);
        _edit?.Dispose();
        _edit = null;
    }
    internal InlineEditHost? EditorFor(PluginHit hit, InlineEditHost? editor)
    {
        if (_edit?.IsOpen == true) editor = _edit;
        return editor?.ActiveTag == "plugin." + hit.ControlId && hit.Same(Focus) ? editor : null;
    }
    internal void Add(PluginHit h) { if (!h.Clip.IsEmpty && _hits.Count < 8192) _hits.Add(h); }
    private PluginHit? Pick(float x, float y, string? gesture = null, bool hover = false)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            var h = _hits[i];
            if (!h.View.Client.Online || !h.Contains(x, y)) continue;
            var n = h.Element;
            if (gesture != null)
            {
                if (n.Data.Str(gesture) != "" || gesture == "onWheel" && n.Type is "scroll" or "canvas" or "dock_rail" or "reorder_list") return h;
                continue;
            }
            if (h.Region == "@list") continue;
            if (n.Type != "scroll" || h.Region == "@scroll" || h.Overflow != null || n.Data.Str("onClick") != "" ||
                hover && (n.Data.Str("onEnter") != "" || n.Data.Str("onLeave") != "")) return h;
        }
        return null;
    }

    internal void LostFocus()
    {
        if (Focus?.Element.Type == "hotkey_recorder") Blur();
    }
    private void SetHover(PluginHit? next)
    {
        var prev = Hover;
        Hover = next;
        if (prev == null ? next == null : prev.Same(next)) return;
        prev?.HoverEvent(false, _pointer);
        next?.HoverEvent(true, _pointer);
        window.Invalidate();
    }
    // WM_MOUSELEAVE has no coordinates. Keep the last pointer position in window DIPs.
    internal void Leave()
    {
        SetHover(null);
        if (Press != null && _pressButton != UiMouseButton.Left)
        {
            Press = null;
            window.Invalidate();
        }
    }
    internal bool Move(float x, float y)
    {
        _pointer = new(x, y);
        var next = Pick(x, y, hover: true);
        SetHover(next);
        if (Press is { } active)
        {
            if (_pressButton == UiMouseButton.Left)
            {
                Drag(active, x, y);
                return true;
            }
            int vk = _pressButton == UiMouseButton.Right ? 0x02 : 0x04;
            if ((GetKeyState(vk) & 0x8000) == 0)
            {
                Press = null;
                window.Invalidate();
            }
            return false;
        }
        if (next is { Element.Type: "canvas" }) next.Event("move", x: x, y: y);
        return false;
    }
    internal bool Down(UiPointerEventArgs e)
    {
        Blur();
        var hit = Pick(e.X, e.Y);
        Press = hit;
        _pressButton = e.Button;
        Focus = e.Button == UiMouseButton.Left ? hit : null;
        _point = -1;
        if (hit == null) return false;
        if (hit.Overflow != null) { Focus = null; return true; }
        if (e.Button == UiMouseButton.Left && hit.Region == "@list_scroll")
        {
            hit.Element.MotionFor(hit.Context).List?.Scroll.BeginDrag(hit.Local(e.X, e.Y).Y + hit.Bounds.Y);
            window.Invalidate();
            return true;
        }
        if (e.Button == UiMouseButton.Left && hit.Element.Type == "reorder_list" &&
            (hit.Element.Children.Count == 0 || hit.Region == "@grip"))
            hit.Element.MotionFor(hit.Context).List?.Begin(hit.Local(e.X, e.Y).Y);
        if (e.Button == UiMouseButton.Left && hit.Element.Type == "knob")
        {
            _knobLastY = e.Y;
            var (min, max, _, log) = SliderRange(hit.Element.Data);
            _knobRatio = ValueToRatio(UiData.Number(hit.Element.Value(hit.View.Tree, hit.Context), min), min, max, log);
        }
        if (hit.Element.Type == "canvas") hit.Event("down", e.Button.ToString(), e.X, e.Y);
        if (e.Button == UiMouseButton.Left && hit.Element.Type != "knob") Drag(hit, e.X, e.Y);
        window.Invalidate();
        return true;
    }
    internal bool Up(UiPointerEventArgs e)
    {
        if (Press is not { } h) return false;
        if (e.Button != _pressButton) return true;
        Press = null;
        window.Invalidate();
        if (h.Region == "@list_scroll")
        {
            h.Element.MotionFor(h.Context).List?.Scroll.EndDrag();
            return true;
        }
        if (h.Overflow is { } pages)
        {
            if (h.Contains(e.X, e.Y)) ShowPopup(() => PopupMenuWindow.ShowAtRect(h.Theme, pages.Where(v => v.Client.Online && !v.Disposed)
                .Select(v => new UiMenuItem { Text = v.Client.Title, PluginView = v, PluginContext = h.Context }).ToList(), window, h.Clip));
            return true;
        }
        if (h.Element.Type == "canvas") h.Event("up", e.Button.ToString(), e.X, e.Y);
        if (e.Button == UiMouseButton.Left && h.Element.Type == "reorder_list" && (h.Element.Children.Count == 0 || h.Region == "@grip"))
        {
            var pt = h.Local(e.X, e.Y);
            bool inside = pt.X >= 0 && pt.Y >= 0 && pt.X < h.Bounds.Width && pt.Y < h.Bounds.Height;
            if (h.Element.MotionFor(h.Context).List?.End(inside) is { } order) h.Change(order);
            return true;
        }
        if (!h.Contains(e.X, e.Y)) return true;
        string name = e.Button == UiMouseButton.Right ? "onRightClick" : e.ClickCount == 2 ? "onDoubleClick" : "onClick";
        if (h.Element.Data.Str(name) != "" || h.Element.Type == "canvas") h.Event(name, e.Button.ToString(), e.X, e.Y);
        if (e.Button == UiMouseButton.Right) Menu(h, h.Element.Data.Get("menu"), true);
        else if (e.Button == UiMouseButton.Left) Activate(h, e.X, e.Y);
        return true;
    }
    internal bool Wheel(float x, float y, float delta, bool horizontal)
    {
        if (Pick(x, y, "onWheel") is not { } h) return false;
        if (!horizontal)
        {
            if (h.Element.Type == "scroll")
            {
                float prev = h.Element.Scroll;
                h.Element.Scroll = Math.Clamp(h.Element.Scroll - 36 * delta, 0, h.Element.Overflow);
                if (MathF.Abs(h.Element.Scroll - prev) > 0.01f && h.Element.Data.Str("onScroll") != "")
                    h.Event("onScroll", UiData.F(h.Element.Scroll), x, y);
                window.Invalidate();
            }
            if (h.Element.Type is "dock_rail" or "reorder_list")
            {
                var motion = h.Element.MotionFor(h.Context);
                motion.Rail?.Scroll(delta);
                motion.List?.Scroll.OnWheel(delta);
                window.Invalidate();
            }
        }
        h.Event("onWheel", UiData.F(delta), x, y, horizontal ? "horizontal" : h.Element.Data.Str("onWheel"));
        return true;
    }
    internal bool Drop(float x, float y, string kind, string value)
    {
        if (Pick(x, y, "onDrop") is not { } h) return false;
        h.Event("onDrop", kind + ":" + value, x, y);
        return true;
    }
    internal UiHitItem? Tooltip => Hover is { } hit && hit.Element.Data.Str("tooltip") is { Length: > 0 } tip ?
        new UiHitItem(hit.ControlId, hit.Clip, Tooltip: tip) : null;
    private char _surrogate;
    internal bool Character(char c)
    {
        if (Focus is not { } h || h.Element.Type != "canvas" && !h.Element.Data.Flag("keyboard")) return false;
        if (char.IsHighSurrogate(c)) { _surrogate = c; return true; }
        if (!char.IsSurrogate(c) || _surrogate != 0) h.Event("char", char.IsLowSurrogate(c) ? new string([_surrogate,c]) : c.ToString());
        _surrogate = default;
        return true;
    }
    internal bool Key(int code, bool ctrl, bool shift, bool alt, bool down)
    {
        if (Focus is not { } h) return false;
        if (code == 27 && !h.Element.Data.Flag("consumeEscape")) { Blur(); window.Invalidate(); return true; }
        if (h.Element.Type == "hotkey_recorder")
        {
            if (down && HotkeyBinding.Keyboard(code, ctrl, alt, shift) is { } combo) { h.Change(combo); Blur(); }
            return true;
        }
        if (h.Element.Type != "canvas" && !h.Element.Data.Flag("keyboard"))
        {
            if (!down || code is not (13 or 32) || h.Overflow != null || h.Region is "@scroll" or "@list_scroll") return false;
            if (h.Element.Data.Str("onClick") != "") h.Event("onClick", "keyboard", h.Clip.CenterX, h.Clip.CenterY);
            Activate(h, h.Clip.CenterX, h.Clip.CenterY);
            return true;
        }
        h.Event(down ? "keyDown" : "keyUp", code.ToString(), key: $"{(ctrl ? 1 : 0)}{(shift ? 1 : 0)}{(alt ? 1 : 0)}");
        return true;
    }
    private void Drag(PluginHit h, float x, float y)
    {
        var n = h.Element;
        if (h.Overflow != null) return;
        if (n.Type == "canvas" || n.Data.Str("onDrag") != "") h.Event("onDrag", x: x, y: y);
        var p = h.Local(x, y);
        if (h.Region == "@list_scroll")
        {
            if (n.MotionFor(h.Context).List?.Scroll.DragMove(p.Y + h.Bounds.Y) == true) window.Invalidate();
            return;
        }
        if (h.Region == "@scroll")
        {
            float prev = n.Scroll;
            float thumb = Thumb(n, h.Bounds.Height);
            n.Scroll = n.Overflow * Math.Clamp((p.Y - thumb / 2) / Math.Max(1, h.Bounds.Height - thumb), 0, 1);
            if (MathF.Abs(n.Scroll - prev) > 0.01f && n.Data.Str("onScroll") != "")
                h.Event("onScroll", UiData.F(n.Scroll), x, y);
            window.Invalidate();
        }
        if (n.Type == "reorder_list" && (n.Children.Count == 0 || h.Region == "@grip") &&
            n.MotionFor(h.Context).List?.Move(p.Y) == true) window.Invalidate();
        float u = Math.Clamp(p.X / h.Bounds.Width, 0, 1), v = Math.Clamp(1 - p.Y / h.Bounds.Height, 0, 1);
        if (n.Type is "knob" or "timeline" or "slider" or "volume_slider" or "value_slider")
        {
            var (min, max, step, log) = SliderRange(n.Data);
            float ratio;
            if (n.Type == "knob")
            {
                bool fine = (GetKeyState(0x10 /*VK_SHIFT*/) & 0x8000) != 0;
                float sensitivity = fine ? 560f : 140f;
                float dy = _knobLastY - y;
                _knobLastY = y;
                _knobRatio = Math.Clamp(_knobRatio + dy / sensitivity, 0f, 1f);
                ratio = _knobRatio;
            }
            else
            {
                if (n.Type is "volume_slider" or "value_slider" || n.Type == "slider" && n.Style.ValueKind == JsonValueKind.Undefined)
                    u = Math.Clamp((p.X - 14) / Math.Max(1, h.Bounds.Width - 28), 0, 1);
                ratio = n.Type == "timeline" ? Math.Clamp((p.X - 6) / Math.Max(1, h.Bounds.Width - 12), 0, 1) :
                    n.Data.Flag("vertical") ? v : u;
            }
            h.Change(UiData.F(RatioToValue(ratio, min, max, step, log)));
        }
        if (n.Type == "range_slider")
        {
            var (min, max, step, log) = SliderRange(n.Data);
            if (max > min)
            {
                var (lo, hi) = ParseRange(n.Value(h.View.Tree, h.Context), min, max);
                float trackU = Math.Clamp((p.X - 10) / Math.Max(1, h.Bounds.Width - 20), 0, 1);
                float val = RatioToValue(trackU, min, max, step, log);
                if (_point < 0)
                {
                    float rLo = ValueToRatio(lo, min, max, log);
                    float rHi = ValueToRatio(hi, min, max, log);
                    _point = MathF.Abs(trackU - rLo) <= MathF.Abs(trackU - rHi) ? 0 : 1;
                }
                if (_point == 0) lo = Math.Clamp(val, min, hi);
                else hi = Math.Clamp(val, lo, max);
                h.Change($"{UiData.F(lo)},{UiData.F(hi)}");
            }
        }
        if (n.Type is "curve" or "equalizer")
        {
            var points = Curve(n.Value(h.View.Tree, h.Context));
            if (n.Type == "equalizer")
            {
                if (_point < 0) _point = (int)(Math.Clamp((p.X - 6) / Math.Max(1, h.Bounds.Width - 12), 0, 1) * points.Length);
                v = Math.Clamp(1 - (p.Y - 3) / Math.Max(1, h.Bounds.Height - 6), 0, 1);
            }
            else if (_point < 0) _point = (int)Math.Round(u * (points.Length - 1));
            points[Math.Min(points.Length - 1, _point)] = v;
            h.Change(string.Join(",", points.Select(UiData.F)));
        }
    }
    internal static (float Min, float Max, float Step, bool Log) SliderRange(JsonElement d)
    {
        const float bound = 1_000_000_000f;
        float min = d.Num("min", 0, -bound, bound);
        float max = d.Num("max", 100, -bound, bound);
        if (max < min) (min, max) = (max, min);
        float step = d.Num("step", 0, 0, bound);
        bool log = d.Str("scale") == "log" && min > 0 && max > min;
        return (min, max, step, log);
    }
    internal static float ValueToRatio(float val, float min, float max, bool log)
    {
        if (max <= min) return 0f;
        float clamped = Math.Clamp(val, min, max);
        if (log && min > 0)
            return Math.Clamp(MathF.Log(clamped / min) / MathF.Log(max / min), 0f, 1f);
        return Math.Clamp((clamped - min) / (max - min), 0f, 1f);
    }
    internal static float RatioToValue(float ratio, float min, float max, float step, bool log)
    {
        if (max <= min) return min;
        ratio = Math.Clamp(ratio, 0f, 1f);
        float val = log && min > 0 && max > min
            ? min * MathF.Pow(max / min, ratio)
            : float.Lerp(min, max, ratio);
        if (step > 0f && float.IsFinite(step))
            val = min + MathF.Round((val - min) / step) * step;
        return Math.Clamp(val, min, max);
    }
    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int nVirtKey);
    internal static float Thumb(UiElement n, float height) => Math.Min(height, Math.Max(16, height * height / (height + n.Overflow)));
    internal static (float Low, float High) ParseRange(string value, float min, float max)
    {
        if (max < min) (min, max) = (max, min);
        var parts = value.Split(',');
        float a = parts.Length >= 1 ? UiData.Number(parts[0], min) : min;
        float b = parts.Length >= 2 ? UiData.Number(parts[1], max) : max;
        a = Math.Clamp(a, min, max);
        b = Math.Clamp(b, min, max);
        return a <= b ? (a, b) : (b, a);
    }
    internal static float[] Curve(string value)
    {
        var points = value.Split(',');
        return points.Length is >= 2 and <= 2048 ? points.Select(p => Math.Clamp(UiData.Number(p), 0, 1)).ToArray() : [.3f, .5f, .7f];
    }
}
