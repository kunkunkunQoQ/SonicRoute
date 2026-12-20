using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter(PluginView view, PluginInput input, D2dTarget g, UiThemePalette t, string context)
{
    private bool _painted;
    private UiColor Color(string name, UiColor fallback) => PluginSkin.Resolve(t, name, fallback);

    internal static bool Shared(LayeredWindow owner, D2dTarget g, UiThemePalette theme, UiRect area, string slot,
        string context = "", UiRect? viewport = null, bool overlay = false)
    {
        if (!PluginUi.Active) return false;
        var views = PluginUi.Shared(slot);
        var pages = views.ToArray();
        if (pages.Length == 0 || area.IsEmpty) return false;
        int count = pages.Length;
        float required = pages.Sum(v => v.MinWidth);
        if (!overlay && required > area.Width)
        {
            var more = area with { Width = Math.Min(28,area.Width), X = Math.Max(area.X,area.Right - 28) };
            area = area with { Width = area.Width - more.Width };
            while (count > 0 && required > area.Width) required -= pages[--count].MinWidth;
            var input = owner.PluginInput ??= new(owner);
            var first = pages[count];
            var painter = new PluginPainter(first, input, g, theme, context);
            if (painter.Hit(first.Tree.Root, more, viewport ?? Screen(more, Matrix(g.Transform)), "@more") is { } hit)
                input.Add(hit with { Overflow = pages[count..] });
            g.DrawText("…", more, theme.TextPrimary, 15, 600, UiTextAlign.Center);
        }
        bool painted = count < pages.Length;
        float x = area.X;
        for (int i = 0; i < count; i++)
        {
            var page = pages[i];
            float width = page.MinWidth + Math.Max(0, area.Width - required) / count;
            var cell = overlay ? area : new UiRect(x, area.Y, width, area.Height);
            x += width;
            painted |= Paint(owner, g, theme, cell, page, context, viewport);
        }
        return painted;
    }

    internal static bool Paint(LayeredWindow owner, D2dTarget g, UiThemePalette t, UiRect bounds, PluginView? view,
        string context = "", UiRect? viewport = null)
    {
        if (view == null || view.Disposed || !view.Client.Online || bounds.IsEmpty || owner.IsMinimized || owner.IsPanelClosing) return false;
        var clip = UiData.Intersect(Screen(bounds, Matrix(g.Transform)), viewport ?? new(0, 0, owner.WidthDip, owner.HeightDip));
        if (clip.IsEmpty) return false;
        var input = owner.PluginInput ??= new(owner);
        input.Include(view);
        if (input.Budget <= 0) return false;
        var painter = new PluginPainter(view, input, g, t, context);
        g.PushClip(bounds);
        try
        {
            painter.PaintNode(view.Tree.Root, bounds, clip, true);
            return painter._painted;
        }
        catch (Exception e)
        {
            Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Render", e);
            view.Client.FailRender(e);
            return false;
        }
        finally { g.PopClip(); }
    }

    private PluginHit? Hit(UiElement n, UiRect r, UiRect clip, string region = "")
    {
        var matrix = Matrix(g.Transform);
        clip = UiData.Intersect(clip, Screen(r, matrix));
        return clip.IsEmpty || !Matrix3x2.Invert(matrix, out var inverse) ? null :
            new(view, n, context, clip, inverse, r, t, region);
    }

    private void PaintNode(UiElement n, UiRect area, UiRect clip, bool enabled)
    {
        if (--input.Budget < 0) return;
        var r = area.Deflate(n.Margin);
        var data = n.Data;
        var style = n.Style;
        if (n == view.Tree.Root)
            r = r with { Width = Math.Min(r.Width, n.Size("width", r.Width)), Height = Math.Min(r.Height, n.Size("height", r.Height)) };
        if (r.IsEmpty) return;
        var visible = UiData.Intersect(clip, Screen(r, Matrix(g.Transform)));
        if (visible.IsEmpty) return;
        string value = n.Value(view.Tree, context);
        bool Flag(string name) => data.Flag(name) || view.Tree.State.GetValueOrDefault(data.Str(name)) is "true" or "1" or "True";
        enabled &= !Flag("disabled");
        bool interactive = n.Type is "button" or "toggle" or "slider" or "knob" or "segmented" or "select" or
            "text_input" or "hotkey_recorder" or "color_picker" or "device_picker" or "app_picker" or "file_picker" or
            "accent_button" or "secondary_button" or "icon_button" or "checkbox" or "radio" or "settings_switch" or
            "volume_slider" or "value_slider" or "numeric" or "search" or "folder_picker" or "group_picker" or "menu_button" or "tabs";
        bool gestures = data.Flag("keyboard") || data.Str("tooltip") != "" || data.Str("openPage") != "" || data.Str("onClick") != "" || data.Str("onDoubleClick") != "" || data.Str("onRightClick") != "" ||
            data.Str("onDrop") != "" || data.Str("onDrag") != "" || data.Str("onWheel") != "" ||
            data.Get("menu").ValueKind == JsonValueKind.Array || style.Get("hover").ValueKind == JsonValueKind.Object ||
            style.Get("active").ValueKind == JsonValueKind.Object;
        var hit = enabled && (gestures || interactive || n.Type is "curve" or "scroll" or "canvas") ? Hit(n, r, clip) : null;
        bool selected = Flag("selected") || n.Type is "toggle" or "settings_switch" or "checkbox" && value is "true" or "True" or "1"
            || n.Type == "radio" && value == data.Str("option", "true");
        string state = !enabled ? "disabled" : hit?.Same(input.Press) == true ? "active" : hit?.Same(input.Hover) == true ? "hover" : selected ? "selected" : "";
        var variant = style.Get(state);
        float Metric(string key, float fallback, float max = 128) => variant.Num(key, style.Num(key, fallback, 0, max), 0, max);
        UiColor Ink(string key, UiColor fallback) => Color(variant.Str(key, style.Str(key)), fallback);
        bool native = NativeControl(n);
        var bg = Ink("background", interactive && !native ? state switch { "hover" => t.NavHover, "active" or "selected" => t.NavSelected, _ => t.SurfaceAlt } : UiColor.Transparent);
        var fg = Ink("color", t.TextPrimary);
        var border = Ink("border", UiColor.Transparent);
        float radius = Metric("radius", interactive ? UiMetrics.ControlRadius(6) : 0), opacity = Metric("opacity", enabled ? 1 : .45f, 1);
        var paint = new PluginStyle(bg, fg, border, radius, opacity);
        if (interactive || gestures || state != "" || n.Motion != null)
        {
            var motion = n.MotionFor(context);
            paint = motion.Advance(paint, Stopwatch.GetTimestamp(), input.Duration(n));
            input.Animating |= motion.Running;
        }
        bool crop = native || n.Type is "scroll" or "canvas" or "dock_rail" or "reorder_list" || style.Flag("clip");
        if (crop) { g.PushClip(r); clip = visible; }
        nint layer = 0;
        if (crop && paint.Radius > 0 && (!native || style.Flag("clip"))) layer = g.PushRoundedLayer(r, paint.Radius, paint.Opacity, allocateLayer: true);
        bool fade = layer == 0 && paint.Opacity < 1;
        if (fade) g.PushOpacityLayer(r, paint.Opacity);
        try
        {
            float shadow = Metric("shadow", 0, 24);
            if (shadow > 0) for (int i = 1; i <= 4; i++)
                g.FillRoundedRect(r.Offset(0, shadow * i / 5), paint.Radius, UiColor.Black.WithAlpha(12));
            string end = variant.Str("gradient", style.Str("gradient"));
            if (end != "") g.FillLinearGradientRect(r, paint.Radius, paint.Bg, Color(end, paint.Bg), style.Flag("horizontal"));
            else if (paint.Bg.A > 0) g.FillRoundedRect(r, paint.Radius, paint.Bg);
            if (paint.Border.A > 0) g.DrawRoundedRect(r, paint.Radius, paint.Border, Metric("stroke", 1, 20));
            if (end != "" || paint.Bg.A > 0 || paint.Border.A > 0) _painted = true;
            if (n.Type == "canvas")
            {
                if (!Canvas(n, r, clip, enabled) && hit != null && (gestures || view.Slot == "main.sidebar")) input.Add(hit);
            }
            else if (n.Type is "dock_rail" or "reorder_list")
                DrawListControl(n, r, value, clip, enabled);
            else
            {
                if (hit != null) input.Add(hit);
                if (n.Type is "text_input" or "search" && hit != null && input.EditorFor(hit, g.Editor) is { } editor)
                {
                    var matrix = Matrix(g.Transform);
                    var text = native ? UiPrimitives.DrawTextBoxFrame(g, t, r, true, n.Type == "search") : r.Deflate(6, 3);
                    float font = style.Num("fontSize", native ? 12.5f : 13f, 6, 128);
                    editor.SetLayout(Screen(r, matrix), Screen(text, matrix), visible,
                        Math.Clamp(font * matrix.M22, 6, 128), !native && data.Flag("tabular-nums"), data.Str("placeholder"));
                    _painted = true;
                }
                else
                {
                    string display = n.Type is "device_picker" or "app_picker" or "group_picker"
                        ? PluginDisplay.ResolvePicker(n.Type, value, view.Client.Slot.Host.Config, view.Client.Slot.Host.Audio, view.Client.Slot.Host.Shell)
                        : value;
                    if (native) DrawControl(n, r, display, paint, selected, state);
                    else Atom(n, r, display, paint.Fg, selected, hit?.Same(input.Focus) == true);
                }
            }
            foreach (var child in n.Children)
                if (child.Type == "text" && (child.Data.Flag("autoHeight") || child.Style.Str("height") == "auto"))
                {
                    float width = child.Size("width", r.Width - 2 * n.Size("padding"));
                    if (n.Type == "grid") width /= Math.Clamp(n.Data.Int("columns", 12), 1, 32);
                    child.Measured = MathF.Ceiling(g.Shared.MeasureText(child.Value(view.Tree, context),
                        child.Data.Flag("tabular-nums") ? UiMetrics.MonoFontFamily : UiMetrics.FontFamily,
                        child.Style.Num("fontSize",13,6,128), (int)child.Style.Num("fontWeight",400,100,900),
                        Math.Max(1, width - 2 * child.Margin), 16384, child.Data.Flag("wrap")).Height);
                }
            PluginUiLayout.Arrange(n, r, (child, rect) => PaintNode(child, rect, clip, enabled));
            if (n.Type == "scroll" && n.Overflow > 0 && hit != null)
            {
                var track = new UiRect(r.Right - 10, r.Y, 10, r.Height);
                float thumb = PluginInput.Thumb(n, r.Height);
                g.FillRoundedRect(new(r.Right - 6, r.Y + (r.Height - thumb) * n.Scroll / n.Overflow, 4, thumb), 2, t.TextSecondary);
                if (Hit(n, track, clip, "@scroll") is { } bar) input.Add(bar);
            }
        }
        finally
        {
            if (fade) g.PopOpacityLayer();
            if (layer != 0) g.PopRoundedLayer(layer);
            if (crop) g.PopClip();
        }
    }
}

internal readonly record struct PluginStyle(UiColor Bg, UiColor Fg, UiColor Border, float Radius, float Opacity);
internal sealed class PluginMotion
{
    internal UiDockRail? Rail;
    internal PluginReorder? List;
    private UiTransition _position;
    private float? _last;
    internal float Position(float target, int duration, PluginInput owner)
    {
        long now = Stopwatch.GetTimestamp();
        if (_last == null || duration == 0) _position.Set(target);
        else if (_last != target) _position.RetargetSoft(target, now, duration);
        _last = target;
        _position.Advance(now);
        owner.Animating |= _position.Running;
        return _position.Value;
    }
    private PluginStyle? _target;
    private PluginStyle _start, _current;
    private UiTransition _mix;
    internal bool Running => _mix.Running;
    internal PluginStyle Advance(PluginStyle next, long now, int duration)
    {
        if (_target == null) { _start = _current = next; _mix.Set(1); }
        else if (next != _target)
        {
            _start = _current;
            _mix.Set(0);
            _mix.RetargetSoft(1, now, duration);
        }
        _target = next;
        _mix.Advance(now);
        float f = _mix.Value;
        return _current = new(UiColor.Blend(_start.Bg, next.Bg, f), UiColor.Blend(_start.Fg, next.Fg, f),
            UiColor.Blend(_start.Border, next.Border, f), float.Lerp(_start.Radius, next.Radius, f), float.Lerp(_start.Opacity, next.Opacity, f));
    }
}
