using System.Diagnostics;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter
{
    private void DrawListControl(UiElement n, UiRect rect, string value, UiRect clip, bool enabled)
    {
        if (n.Segments is not { } items) return;
        var motion = n.MotionFor(context);
        _painted = true;
        if (n.Type == "reorder_list")
        {
            var list = motion.List ??= new(items);
            var hit = enabled ? Hit(n, rect, clip) : null;
            if (hit != null) input.Add(hit);
            input.Animating |= list.Draw(g, t, input.Controls, rect, value, hit?.Same(input.Press) == true);
            return;
        }

        var rail = motion.Rail ??= new(n.Id + ".", view.Invalidate);
        rail.UpdateHover(input.Hover is { } hover && hover.View == view && hover.Element == n && hover.Context == context ? hover.Region : null);
        rail.TickAnimation(Stopwatch.GetTimestamp());
        var icons = n.Data.Get("icons");
        rail.Render(g, t, input.Controls, rect, items.Length, i =>
        {
            var item = items[i];
            var glyph = icons.ValueKind == JsonValueKind.Array && i < icons.GetArrayLength() &&
                Enum.TryParse<UiIcon>(icons[i].ToString(), true, out var parsed) && Enum.IsDefined(parsed) ? parsed : UiIcon.Plugins;
            return new(item.Id, item.Label, new(null, glyph), false, item.Label == value, false);
        }, decorate: (item, cell) =>
        {
            if (enabled && Hit(n, cell, clip, item.Id) is { } row) input.Add(row);
        });
        rail.RenderOverlay(g, t);
        if (enabled && rail.OverlayFocusId is { } id && Hit(n, rail.OverlayBounds, clip, id) is { } lifted) input.Add(lifted);
        input.Animating |= rail.NeedsAnimationTick;
    }
}

internal sealed class PluginReorder(UiTextSegment[] items)
{
    private const int Height = 34;
    internal readonly UiScrollState Scroll = new();
    private readonly UiVerticalReorder<int> _drag = new();
    private readonly List<int> _order = Enumerable.Range(0, items.Length).ToList();
    private string? _value;
    private long _last;
    private UiRect _area;
    internal void Begin(float y)
    {
        int index = (int)((y + Scroll.Offset) / Height);
        if ((uint)index < _order.Count) _drag.Begin(_order[index], y);
    }
    internal bool Move(float y) => _drag.Move(y, Scroll, _area);
    internal string? End(bool commit)
    {
        if (_drag.End(commit) is not { } drop) return null;
        _order.Remove(drop.Source);
        _order.Insert(_order.IndexOf(drop.Anchor) + (drop.After ? 1 : 0), drop.Source);
        return string.Join(",", _order);
    }

    internal bool Draw(D2dTarget g, UiThemePalette t, UiHitMap map, UiRect r, string value, bool held)
    {
        if (!held && _drag.Pressed) _drag.End(false);
        if (!_drag.Pressed && _value != value)
        {
            _value = value;
            var order = value.Split(',').Select(s => int.TryParse(s, out int i) ? i : -1).ToArray();
            if (order.Length == items.Length && order.All(i => (uint)i < items.Length) && order.Distinct().Count() == items.Length)
            { _order.Clear(); _order.AddRange(order); }
        }
        _area = new(0, 0, r.Width, r.Height);
        Scroll.ContentHeight = items.Length * Height;
        Scroll.ViewportHeight = r.Height;
        long now = Stopwatch.GetTimestamp();
        _drag.TickScroll(Scroll, _area, (float)Math.Min(.04, Stopwatch.GetElapsedTime(_last, now).TotalSeconds));
        _last = now;
        Scroll.Clamp();
        _drag.ClearRows();
        for (int i = 0; i < items.Length; i++)
        {
            int k = _order[i];
            var row = new UiRect(r.X, r.Y + i * Height - Scroll.Offset, r.Width - 12, Height - 2);
            _drag.AddRow(k, row.Offset(0, -r.Y), Scroll.Offset);
            if (row.Y > r.Bottom || row.Bottom < r.Y) continue;
            if (_drag.IsSource(k)) g.FillRoundedRect(row, UiMetrics.ControlRadius(6), t.NavSelected);
            g.DrawIcon(UiIcon.Grip, new(row.X + 6, row.CenterY - 7, 14, 14), t.TextSecondary);
            g.DrawText(items[k].Label, row.Deflate(28, 0, 4, 0), t.TextPrimary, 12.5f);
            _drag.DrawInsertionLine(g, t, k, row, 1);
        }
        Scroll.Draw(g, t, map, "order", r, 10);
        return _drag.NeedsScrollTick(Scroll, _area);
    }
}
