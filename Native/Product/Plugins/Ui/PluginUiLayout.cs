using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal static class PluginUiLayout
{
    internal static (int Columns, float ColumnWidth) GridMetrics(UiElement grid, float areaWidth, float gap)
    {
        int columns = Math.Clamp(grid.Data.Int("columns", 12), 1, 32);
        columns = Math.Clamp((int)((areaWidth + gap) / Math.Max(1, grid.Size("minWidth", 120) + gap)), 1, columns);
        return (columns, Math.Max(0, (areaWidth + gap) / columns - gap));
    }

    internal static void Arrange(UiElement parent, UiRect bounds, Action<UiElement, UiRect> place)
    {
        var items = parent.Children;
        if (items.Count == 0) return;
        UiRect area = bounds.Deflate(parent.Size("padding", parent.Type == "collapsible" ? 8 : 0));
        float gap = parent.Size("gap", 6);
        string align = parent.Data.Str("align", "stretch");
        float Offset(float spare, string a) => a is "end" or "right" or "bottom" ? spare : a == "center" ? spare / 2 : 0;
        if (parent.Type == "stack")
        {
            foreach (var n in items)
            {
                float w = n.Size("width", area.Width), h = n.Size("height", area.Height);
                var anchor = n.Data.Str("anchor").Split('-');
                float x = area.X + Offset(area.Width - w, anchor[^1]) + n.Data.Num("x", 0, -4096);
                float y = area.Y + Offset(area.Height - h, anchor[0]) + n.Data.Num("y", 0, -4096);
                place(n, new(x, y, w, h));
            }
            return;
        }
        if (parent.Type == "grid")
        {
            var (columns, w) = GridMetrics(parent, area.Width, gap);
            float y = area.Y;
            for (int i = 0; i < items.Count; i += columns)
            {
                float height = 0;
                for (int j = i; j < Math.Min(items.Count, i + columns); j++) height = Math.Max(height, items[j].Height);
                for (int j = i; j < Math.Min(items.Count, i + columns); j++) place(items[j], new(area.X + (j - i) * (w + gap), y, w, height));
                y += height + gap;
            }
            return;
        }
        bool row = parent.Type == "row" || parent.Type == "split" && !parent.Data.Flag("vertical");
        float extent = row ? area.Width : area.Height;
        float cross = row ? area.Height : area.Width;
        bool wrap = parent.Data.Flag("wrap") && parent.Type != "scroll";
        float Fixed(UiElement n) => row ? n.Size("width", 100) + 2 * n.Margin : n.Height;
        float Weight(UiElement n) => parent.Type == "split" ? Math.Max(.01f, n.Size("weight", 1)) : n.Weight;
        float secondary = 0;
        for (int i = 0; i < items.Count;)
        {
            int end = i;
            float used = 0, weights = 0, breadth = wrap ? 0 : cross;
            while (end < items.Count)
            {
                var n = items[end];
                float weight = Weight(n);
                float add = (end == i ? 0 : gap) + (weight > 0 ? 0 : Fixed(n));
                if (wrap && end > i && used + add > extent) break;
                if (wrap) breadth = Math.Max(breadth, row ? n.Height : n.Size("width", 100) + 2 * n.Margin);
                used += add;
                weights += weight;
                end++;
            }
            float extra = Math.Max(0, extent - used);
            float along = weights > 0 ? 0 : Offset(extra, parent.Data.Str("justify"));
            if (parent.Type == "scroll")
            {
                parent.Overflow = Math.Max(0, used - extent);
                parent.Scroll = Math.Clamp(parent.Scroll, 0, parent.Overflow);
                along = -parent.Scroll;
            }
            for (; i < end; i++)
            {
                var n = items[i];
                float length = Weight(n) > 0 ? extra * Weight(n) / weights : Fixed(n);
                float explicitCross = n.Size(row ? "height" : "width", -1);
                float width = explicitCross >= 0 ? explicitCross + 2 * n.Margin : align == "stretch" ? breadth : row ? n.Height : 100 + 2 * n.Margin;
                float at = secondary + Offset(breadth - width, align);
                place(n, row ? new(area.X + along, area.Y + at, length, width) : new(area.X + at, area.Y + along, width, length));
                along += length + gap;
            }
            secondary += breadth + gap;
        }
    }
}
