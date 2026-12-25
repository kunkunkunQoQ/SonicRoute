using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter(PluginView view, PluginInput input, D2dTarget g, UiThemePalette t, string context)
{
    private bool _painted;
    private UiColor Color(string name, UiColor fallback) => PluginSkin.Resolve(t, name, fallback);

    private static float PreferredWidth(PluginView page)
    {
        float preferred = page.Tree.Root.Size("width", 0);
        return MathF.Max(page.MinWidth, preferred > 0 ? preferred + 2 * page.Tree.Root.Margin : page.MinWidth);
    }

    internal static float MeasureSharedWidth(string slot, float maxWidth)
    {
        if (!PluginUi.Active || maxWidth <= 0) return 0;
        var pages = PluginUi.Shared(slot).Where(v => !v.Disposed && v.Client.Online).ToArray();
        if (pages.Length == 0) return 0;
        float total = 0;
        foreach (var page in pages) total += PreferredWidth(page);
        return MathF.Min(maxWidth, total);
    }

    internal static bool Shared(LayeredWindow owner, D2dTarget g, UiThemePalette theme, UiRect area, string slot,
        string context = "", UiRect? viewport = null, bool overlay = false)
    {
        if (!PluginUi.Active) return false;
        var pages = PluginUi.Shared(slot).Where(v => !v.Disposed && v.Client.Online).ToArray();
        if (pages.Length == 0 || area.IsEmpty) return false;
        int count = pages.Length;
        float required = pages.Sum(v => v.MinWidth);
        if (!overlay && required > area.Width)
        {
            var more = area with { Width = Math.Min(28, area.Width), X = Math.Max(area.X, area.Right - 28) };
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
        float slack = Math.Max(0, area.Width - required);
        float desiredExtra = 0;
        for (int i = 0; i < count; i++) desiredExtra += Math.Max(0, PreferredWidth(pages[i]) - pages[i].MinWidth);
        float leftover = count > 0 ? Math.Max(0, slack - desiredExtra) / count : 0;
        float x = area.X;
        for (int i = 0; i < count; i++)
        {
            var page = pages[i];
            float want = Math.Max(0, PreferredWidth(page) - page.MinWidth);
            float prefBonus = desiredExtra > 0 ? (slack >= desiredExtra ? want : slack * want / desiredExtra) : 0;
            float width = page.MinWidth + prefBonus + leftover;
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
        view.ObserveBounds(bounds.Width, bounds.Height, owner.DpiScale);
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

    private PluginHit? Hit(UiElement n, UiRect r, UiRect clip, string region = "", string? cursorOverride = null,
        JsonElement regionData = default)
    {
        var matrix = Matrix(g.Transform);
        clip = UiData.Intersect(clip, Screen(r, matrix));
        if (clip.IsEmpty || !Matrix3x2.Invert(matrix, out var inverse)) return null;
        string cursor = cursorOverride ?? n.Style.Str("cursor", n.Data.Str("cursor"));
        return new(view, n, context, clip, inverse, r, t, region, PluginInput.ParseCursor(cursor, n, region), regionData);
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
        bool interactive = n.IsInteractive;
        bool gestures = data.Flag("keyboard") || data.Str("tooltip") != "" || data.Str("openPage") != "" || data.Str("onClick") != "" || data.Str("onDoubleClick") != "" || data.Str("onRightClick") != "" ||
            data.Str("onDrop") != "" || data.Str("onDrag") != "" || data.Str("onWheel") != "" ||
            data.Str("onEnter") != "" || data.Str("onLeave") != "" || data.Str("onScroll") != "" ||
            data.Str("cursor") != "" || style.Str("cursor") != "" ||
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
            else if (n.Type == "collapsible")
                DrawCollapsible(n, r, paint, clip, enabled);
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
            if (n.Type is not ("collapsible" or "reorder_list"))
            {
                MeasureChildren(n, r.Width);
                PluginUiLayout.Arrange(n, r, (child, rect) => PaintNode(child, rect, clip, enabled));
            }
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

    private void MeasureChildren(UiElement parent, float parentWidth)
    {
        float pad = parent.Size("padding", parent.Type == "collapsible" ? 8 : 0);
        float innerW = Math.Max(1, parentWidth - 2 * pad);
        float gap = parent.Size("gap", 6);
        bool row = parent.Type == "row" || parent.Type == "split" && !parent.Data.Flag("vertical");
        if (row && parent.Children.Count > 0)
        {
            float WeightOf(UiElement c) => parent.Type == "split" ? Math.Max(.01f, c.Size("weight", 1)) : c.Weight;
            float FixedOf(UiElement c) => c.Size("width", 100) + 2 * c.Margin;
            float used = 0, weights = 0;
            for (int i = 0; i < parent.Children.Count; i++)
            {
                var c = parent.Children[i];
                float wt = WeightOf(c);
                used += (i == 0 ? 0 : gap) + (wt > 0 ? 0 : FixedOf(c));
                weights += wt;
            }
            float extra = Math.Max(0, innerW - used);
            foreach (var child in parent.Children)
            {
                float wt = WeightOf(child);
                float avail = wt > 0 ? Math.Max(1, extra * wt / weights) : FixedOf(child);
                MeasureAuto(child, avail);
            }
            return;
        }
        float gridColW = parent.Type == "grid" ? PluginUiLayout.GridMetrics(parent, innerW, gap).ColumnWidth : innerW;
        foreach (var child in parent.Children)
        {
            float avail = child.Size("width", parent.Type == "grid" ? gridColW : innerW);
            MeasureAuto(child, avail);
        }
    }

    private void MeasureAuto(UiElement child, float availWidth)
    {
        if (child.Type == "text" && (child.Data.Flag("autoHeight") || child.Style.Str("height") == "auto"))
        {
            string text = child.Value(view.Tree, context);
            string family = FontFamily(child.Data, child.Style);
            float size = child.Style.Num("fontSize", 13, 6, 128);
            float width = Math.Max(1, availWidth - 2 * child.Margin);
            if (child.Measured > 0 && child.MeasuredText == text && MathF.Abs(child.MeasuredWidth - width) < 0.25f &&
                child.MeasuredFontSize == size && child.MeasuredFontFamily == family)
                return;
            child.Measured = MathF.Ceiling(g.Shared.MeasureText(text, family,
                size, (int)child.Style.Num("fontWeight", 400, 100, 900),
                width, 16384, child.Data.Flag("wrap"),
                IsItalic(child.Data, child.Style)).Height);
            child.MeasuredText = text;
            child.MeasuredWidth = width;
            child.MeasuredFontSize = size;
            child.MeasuredFontFamily = family;
        }
        else if (child.Type == "collapsible")
        {
            float headerH = child.Size("headerHeight", 34);
            if (!child.IsExpanded(view.Tree, context)) { child.Measured = headerH; return; }
            float pad = child.Size("padding", 8), gap = child.Size("gap", 6);
            MeasureChildren(child, Math.Max(1, availWidth - 2 * child.Margin));
            float sum = 0;
            for (int i = 0; i < child.Children.Count; i++)
                sum += (i > 0 ? gap : 0) + child.Children[i].Height;
            child.Measured = headerH + (child.Children.Count > 0 ? sum + 2 * pad : 0);
        }
    }

    private void DrawCollapsible(UiElement n, UiRect r, PluginStyle paint, UiRect clip, bool enabled)
    {
        float headerH = n.Size("headerHeight", 34);
        bool expanded = n.IsExpanded(view.Tree, context);
        if (paint.Bg.A == 0 && paint.Border.A == 0)
            UiPrimitives.DrawCard(g, t, r, paint.Radius > 0 ? paint.Radius : UiMetrics.CardCornerRadius, n.Data.Flag("alt"), false);
        var header = new UiRect(r.X, r.Y, r.Width, MathF.Min(headerH, r.Height));
        var collapseHit = enabled ? Hit(n, header, clip, "@collapse") : null;
        if (collapseHit != null) input.Add(collapseHit);
        if (collapseHit?.Same(input.Hover) == true)
            g.FillRoundedRect(header.Deflate(2), UiMetrics.ControlRadius(6), t.NavHover);
        g.DrawIcon(expanded ? UiIcon.ChevronDown : UiIcon.ChevronRight, new(header.X + 10, header.CenterY - 6, 12, 12), t.TextSecondary, 1.8f);
        float textX = header.X + 28;
        if (Enum.TryParse<UiIcon>(n.Data.Str("icon"), true, out var icon) && Enum.IsDefined(icon))
        {
            g.DrawIcon(icon, new(textX, header.CenterY - 7, 14, 14), paint.Fg, 1.8f);
            textX += 20;
        }
        string title = n.Text.Length > 0 ? UiData.Substitute(n.Text, context) : UiData.Substitute(n.Data.Str("title"), context);
        g.DrawText(title, new(textX, header.Y, Math.Max(1, header.Right - textX - 10), header.Height), paint.Fg,
            n.Style.Num("fontSize", 13, 6, 128), (int)n.Style.Num("fontWeight", 600, 100, 900),
            fontFamily: FontFamily(n.Data, n.Style), italic: IsItalic(n.Data, n.Style));
        _painted = true;
        if (!expanded || n.Children.Count == 0) return;
        var body = new UiRect(r.X, r.Y + headerH, r.Width, MathF.Max(0, r.Height - headerH));
        if (body.IsEmpty) return;
        g.DrawLine(r.X + 8, r.Y + headerH, r.Right - 8, r.Y + headerH, t.Border, 1f, false);
        MeasureChildren(n, body.Width);
        PluginUiLayout.Arrange(n, body, (child, rect) => PaintNode(child, rect, clip, enabled));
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
