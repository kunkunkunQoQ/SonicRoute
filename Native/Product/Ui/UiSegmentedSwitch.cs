using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Ui;

internal readonly record struct UiSwitchSegment(string Id, string LabelKey, UiIcon Icon, string? ShortLabelKey = null);

internal readonly record struct UiTextSegment(string Id, string Label, bool Enabled = true, string? Tooltip = null, bool Interactive = true);

internal sealed class UiSegmentedSwitchMotion
{
    private struct TrackEntry
    {
        internal string Key;
        internal int LastSelected;
        internal UiTransition Slide;
        internal uint Generation;
    }

    private readonly List<TrackEntry> _tracks = new(4);
    private uint _generation;

    internal bool Running { get; private set; }

    internal void BeginRender()
    {
        for (int i = _tracks.Count - 1; i >= 0; i--)
        {
            if (_tracks[i].Generation != _generation)
                _tracks.RemoveAt(i);
        }
        _generation++;
        Running = false;
    }

    internal float Resolve(string key, int selected, int count, int milliseconds = 180)
    {
        var span = CollectionsMarshal.AsSpan(_tracks);
        for (int i = 0; i < span.Length; i++)
        {
            ref var entry = ref span[i];
            if (!string.Equals(entry.Key, key, StringComparison.Ordinal)) continue;

            if (entry.Generation == _generation)
            {
                if (entry.Slide.Running) Running = true;
                return entry.Slide.Running ? entry.Slide.Value : selected;
            }

            entry.Generation = _generation;
            if (entry.LastSelected != selected)
            {
                if ((uint)entry.LastSelected < (uint)count && (uint)selected < (uint)count)
                    UiSegmentedSwitch.SlideSelection(ref entry.Slide, entry.LastSelected, selected, milliseconds);
                else
                    entry.Slide.Set(selected);
                entry.LastSelected = selected;
            }

            if (entry.Slide.Running) Running = true;
            return entry.Slide.Running ? entry.Slide.Value : selected;
        }

        var created = new TrackEntry
        {
            Key = key,
            LastSelected = selected,
            Generation = _generation,
        };
        created.Slide.Set(selected);
        _tracks.Add(created);
        return selected;
    }

    internal bool Advance(long now)
    {
        bool changed = false;
        bool anyRunning = false;
        var span = CollectionsMarshal.AsSpan(_tracks);
        for (int i = 0; i < span.Length; i++)
        {
            ref var entry = ref span[i];
            if (entry.Generation != _generation)
            {
                entry.Slide.Set(entry.LastSelected);
                continue;
            }
            if (entry.Slide.Advance(now)) changed = true;
            if (entry.Slide.Running) anyRunning = true;
        }
        Running = anyRunning;
        return changed;
    }

    internal void Finish()
    {
        var span = CollectionsMarshal.AsSpan(_tracks);
        for (int i = 0; i < span.Length; i++)
            span[i].Slide.Set(span[i].LastSelected);
        Running = false;
    }

    internal void Reset(string key)
    {
        bool removed = false;
        for (int i = _tracks.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_tracks[i].Key, key, StringComparison.Ordinal))
            {
                _tracks.RemoveAt(i);
                removed = true;
            }
        }
        if (!removed) return;
        bool anyRunning = false;
        var span = CollectionsMarshal.AsSpan(_tracks);
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i].Slide.Running) { anyRunning = true; break; }
        }
        Running = anyRunning;
    }

    internal void Clear()
    {
        _tracks.Clear();
        Running = false;
    }
}

internal static class UiSegmentedSwitch
{
    internal const float Padding = 2f;
    internal const int ModeSlideDuration = 220;

    private static UiRect InterpolateIndicator(ReadOnlySpan<UiRect> cells, float indicatorPosition)
    {
        float clamped = Math.Clamp(indicatorPosition, 0f, cells.Length - 1);
        int left = (int)MathF.Floor(clamped);
        var first = cells[left];
        var next = cells[Math.Min(left + 1, cells.Length - 1)];
        float blend = clamped - left;
        return new UiRect(
            first.X + (next.X - first.X) * blend,
            first.Y + (next.Y - first.Y) * blend,
            first.Width + (next.Width - first.Width) * blend,
            first.Height);
    }

    internal static float MeasureTextSegments(
        ReadOnlySpan<UiTextSegment> segments, Span<float> widths,
        float fontSize = 11.5f, float horizontalPadding = 16f, float minSegmentWidth = 38f)
    {
        float total = 0f;
        for (int i = 0; i < segments.Length; i++)
        {
            float textWidth = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(
                segments[i].Label, UiMetrics.FontFamily, fontSize, 600, 600f, 40f, false).Width);
            widths[i] = MathF.Max(minSegmentWidth, textWidth + horizontalPadding);
            total += widths[i];
        }
        return total + 2f * Padding;
    }

    internal static void DrawTextSegments(
        D2dTarget g, UiThemePalette theme, UiHitMap hit, UiRect track,
        ReadOnlySpan<UiTextSegment> segments, ReadOnlySpan<float> weights,
        int selected, bool enabled = true, float fontSize = 11.5f,
        UiSegmentedSwitchMotion? motion = null, string? motionKey = null, float? position = null)
    {
        if (segments.Length == 0 || track.IsEmpty) return;

        float trackOpacity = enabled ? 1f : 0.5f;
        g.FillRoundedRect(track, UiMetrics.ControlRadius(7f), theme.Inset(g).WithAlphaFraction(trackOpacity));
        g.DrawRoundedRect(track, UiMetrics.ControlRadius(7f), theme.Edge(g).WithAlphaFraction(trackOpacity), 1f);

        var inner = track.Deflate(Padding);
        float weightSum = 0f;
        for (int i = 0; i < segments.Length; i++) weightSum += MathF.Max(1f, weights[i]);

        float indicatorPosition = position ?? motion?.Resolve(motionKey ?? segments[0].Id, selected, segments.Length) ?? selected;
        bool hasIndicator = (uint)selected < (uint)segments.Length
            || (motion != null && indicatorPosition >= 0f && indicatorPosition <= segments.Length - 1);
        float clampedPos = hasIndicator ? Math.Clamp(indicatorPosition, 0f, segments.Length - 1) : -1f;
        bool isSliding = hasIndicator && MathF.Abs(clampedPos - selected) > 0.001f;

        Span<UiRect> cells = stackalloc UiRect[segments.Length];
        float x = inner.X;
        for (int i = 0; i < segments.Length; i++)
        {
            float width = i == segments.Length - 1
                ? MathF.Max(0f, inner.Right - x)
                : inner.Width * (MathF.Max(1f, weights[i]) / weightSum);
            cells[i] = new UiRect(x, inner.Y, width, inner.Height);
            x += width;

            var seg = segments[i];
            bool segEnabled = enabled && seg.Enabled;
            bool segInteractive = segEnabled && seg.Interactive;
            if (segInteractive && (isSliding || i != selected) && (hit.IsHover(seg.Id) || hit.IsActive(seg.Id)))
                g.FillRoundedRect(cells[i], UiMetrics.ControlRadius(5f), theme.NavHover);
        }

        if (hasIndicator)
        {
            var indicator = InterpolateIndicator(cells, clampedPos);
            var activeFill = UiColor.Blend(theme.SurfaceBg, theme.Accent, theme.IsDark ? 0.16 : 0.10).WithAlphaFraction(trackOpacity);
            var activeBorder = theme.Accent.WithAlphaFraction((theme.IsDark ? 0.48f : 0.36f) * trackOpacity);
            g.FillRoundedRect(indicator, UiMetrics.ControlRadius(5f), activeFill);
            g.DrawRoundedRect(indicator, UiMetrics.ControlRadius(5f), activeBorder, 1f);
        }

        for (int i = 0; i < segments.Length; i++)
        {
            var cell = cells[i];
            var seg = segments[i];
            bool isSelected = i == selected;
            bool segEnabled = enabled && seg.Enabled;
            bool segInteractive = segEnabled && seg.Interactive;
            string? tip = seg.Tooltip;
            if (tip == null && UiPrimitives.MeasureTextWidth(seg.Label, fontSize, isSelected ? 600 : 400) > cell.Width - 8f)
                tip = seg.Label;
            if (segInteractive)
                hit.Add(seg.Id, cell, UiCursorKind.Hand, tip);
            else if (!string.IsNullOrEmpty(tip))
                hit.Add(seg.Id, cell, UiCursorKind.Arrow, tip);

            hit.DescribeControl(seg.Id, cell, seg.Label, UiAccessibleRole.PageTab, isSelected ? true : null, segEnabled);

            if (segInteractive && hit.ShowFocus && hit.FocusId == seg.Id)
                g.DrawRoundedRect(cell, UiMetrics.ControlRadius(5f), theme.Accent, 1.25f);

            UiColor ink;
            if (!segEnabled)
            {
                ink = theme.TextSecondary.WithAlphaFraction(0.42f * trackOpacity);
            }
            else
            {
                float selection = hasIndicator ? Math.Clamp(1f - MathF.Abs(clampedPos - i), 0f, 1f) : 0f;
                UiColor baseInk = segInteractive && (hit.IsHover(seg.Id) || hit.IsActive(seg.Id))
                    ? theme.TextPrimary
                    : theme.TextSecondary;
                UiColor selectedInk = theme.IsDark ? theme.TextPrimary : theme.SelectionInk(g);
                ink = UiColor.Blend(baseInk, selectedInk, selection).WithAlphaFraction(trackOpacity);
            }

            g.DrawText(seg.Label, cell.Deflate(4f, 0f), ink, fontSize, isSelected ? 600 : 400,
                UiTextAlign.Center, UiVertAlign.Center);
        }
    }

    internal static void SlideSelection(ref UiTransition transition, int previous, int selected, int milliseconds = 180)
    {
        if (previous == selected) return;
        long now = Stopwatch.GetTimestamp();
        if (!transition.Running) transition.Set(previous);
        transition.RetargetSoft(selected, now, LayeredWindow.ClientAreaAnimationsEnabled() ? milliseconds : 0);
    }

    internal static void Draw(
        D2dTarget g, UiThemePalette theme, UiHitMap hit, UiRect track,
        ReadOnlySpan<UiSwitchSegment> segments, ReadOnlySpan<float> widthFractions,
        int selected, float indicatorPosition, bool vertical = false, bool showLabels = true, bool tooltips = false,
        bool registerTargets = true)
    {
        if (segments.Length == 0 || track.IsEmpty) return;
        g.FillRoundedRect(track, UiMetrics.ControlRadius(7f), theme.Inset(g));
        g.DrawRoundedRect(track, UiMetrics.ControlRadius(7f), theme.Edge(g), 1f);

        var inner = track.Deflate(Padding);
        Span<UiRect> cells = stackalloc UiRect[segments.Length];
        float x = inner.X;
        for (int i = 0; i < cells.Length; i++)
        {
            float width = inner.Width * widthFractions[i];
            cells[i] = vertical
                ? new UiRect(inner.X, inner.Y + i * inner.Height / cells.Length, inner.Width, inner.Height / cells.Length)
                : new UiRect(x, inner.Y, width, inner.Height);
            x += width;
            if (hit.IsHover(segments[i].Id) || hit.IsActive(segments[i].Id))
                g.FillRoundedRect(cells[i], UiMetrics.ControlRadius(5f), theme.NavHover);
        }

        indicatorPosition = Math.Clamp(indicatorPosition, 0f, cells.Length - 1);
        var indicator = InterpolateIndicator(cells, indicatorPosition);
        g.FillRoundedRect(indicator, UiMetrics.ControlRadius(5f), g.Surfaces?.Highlight ?? theme.SurfaceBg);
        g.DrawRoundedRect(indicator, UiMetrics.ControlRadius(5f), theme.Edge(g), 1f);

        for (int i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            var segment = segments[i];
            string label = L10n.T(segment.LabelKey);
            if (registerTargets)
            {
                hit.Add(segment.Id, cell, UiCursorKind.Hand, tooltips ? label : null);
                hit.Describe(segment.Id, label, UiAccessibleRole.PageTab, i == selected);
            }
            float selection = Math.Clamp(1f - MathF.Abs(indicatorPosition - i), 0f, 1f);
            var color = UiColor.Blend(theme.TextPrimary, theme.SelectionInk(g), selection);
            float iconSize = showLabels ? 11.5f : 13f;
            float iconX = showLabels ? cell.X + 3f : cell.CenterX - iconSize * 0.5f;
            g.DrawIcon(segment.Icon, new UiRect(iconX, cell.CenterY - iconSize * 0.5f, iconSize, iconSize), color, 1.6f);
            if (showLabels)
            {
                string shown = segment.ShortLabelKey is { } key ? L10n.T(key) : label;
                var textBox = cell.Deflate(16f, 0f, 2f, 0f);
                float fontSize = UiPrimitives.MeasureTextWidth(shown, 11f, i == selected ? 600 : 400) > textBox.Width ? 10f : 11f;
                g.DrawText(shown, textBox, color, fontSize, i == selected ? 600 : 400, UiTextAlign.Center, UiVertAlign.Center);
            }
        }
    }
}
