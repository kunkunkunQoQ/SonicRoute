using System.Text;
using SonicRoute.Native.Ui;
using static SonicRoute.Native.Product.Views.ReleaseNotesMarkdown;

namespace SonicRoute.Native.Product.Views;

internal sealed class ReleaseNotesView : IDisposable
{
    private const string Id = "st.about.notes";
    private const string ScrollId = Id + ".scroll";
    private const float HorizontalPadding = 11f;
    private const float VerticalPadding = 5f;
    private readonly UiScrollState _scroll = new();
    private readonly List<Block> _blocks = [];
    private string _markdown = "";
    private string _language = "";
    private List<Line> _lines = [];
    private float _availableWidth, _measuredWidth, _unscrolledHeight;
    private UiRect _visible, _textViewport;
    private int _anchor, _caret, _textLength;
    private bool _selecting, _textFocused;

    private sealed record Block(Line Line, UiTextLayout? Layout, float Top, float Height, float Indent,
        int TextStart, UiTextRange[] LinkRanges, UiRect[][] LinkBounds);

    internal float Measure(string markdown, float width, float pageHeight)
    {
        _visible = _textViewport = default;
        if (!string.Equals(_markdown, markdown, StringComparison.Ordinal))
        {
            _markdown = markdown;
            _lines = Parse(markdown);
            _availableWidth = 0;
            _scroll.Offset = 0;
            ClearSelection();
        }
        if (_lines.Count == 0)
        {
            ClearLayout();
            _scroll.ContentHeight = _scroll.ViewportHeight = 0;
            _scroll.TrackRect = default;
            return 0;
        }

        float availableWidth = MathF.Max(1f, width - 2 * HorizontalPadding);
        float availableHeight = Math.Clamp(pageHeight * .42f, 44f, 180f) - 2 * VerticalPadding;
        if (_availableWidth != availableWidth || _language != L10n.CurrentLanguage)
        {
            _availableWidth = availableWidth;
            _language = L10n.CurrentLanguage;
            Layout(availableWidth);
            _unscrolledHeight = _scroll.ContentHeight;
        }
        float layoutWidth = _unscrolledHeight > availableHeight + .5f
            ? MathF.Max(1f, availableWidth - UiMetrics.ScrollBarWidth) : availableWidth;
        if (_measuredWidth != layoutWidth) Layout(layoutWidth);

        _scroll.ViewportHeight = MathF.Min(_scroll.ContentHeight, availableHeight);
        _scroll.Clamp();
        return _scroll.ViewportHeight + 2 * VerticalPadding;
    }

    private void Layout(float width)
    {
        ClearLayout();
        float top = 0;
        int textStart = 0;
        foreach (var line in _lines)
        {
            float size = line.Kind == LineKind.Heading ? line.Level switch { 1 => 18f, 2 => 16f, _ => 14f } : 12f;
            float markerWidth = line.Marker.Length == 0 ? 0f : MathF.Ceiling(D2dSharedContext.Instance
                .MeasureText(line.Marker, UiMetrics.FontFamily, 12f, 400, width, 24f, false).Width);
            float indent = line.Kind switch { LineKind.ListItem => markerWidth + 8f + 12f * line.Level,
                LineKind.Quote => 10f, _ => 0f };
            float height = line.Kind == LineKind.Rule ? 9f : 7f;
            UiTextLayout? layout = null;
            UiTextRange[] ranges = [];
            UiRect[][] bounds = [];
            if (line.Text.Length != 0)
            {
                string font = line.Kind == LineKind.Code ? UiMetrics.MonoFontFamily : UiMetrics.FontFamily;
                layout = new UiTextLayout(line.Text, width - indent, size, line.Kind == LineKind.Heading ? 650 : 400, font);
                foreach (var range in line.Bold) layout.SetWeight(range, 700);
                foreach (var range in line.Code) layout.SetFontFamily(range, UiMetrics.MonoFontFamily);
                ranges = new UiTextRange[line.Links.Length];
                bounds = new UiRect[line.Links.Length][];
                for (int i = 0; i < line.Links.Length; i++)
                {
                    ranges[i] = line.Links[i].Range;
                    layout.Underline(ranges[i]);
                    bounds[i] = layout.RangeBounds(ranges[i]);
                }
                height = MathF.Ceiling(layout.Height);
            }
            _blocks.Add(new(line, layout, top, height, indent, textStart, ranges, bounds));
            top += height + (line.Kind == LineKind.Heading ? 4f : 3f);
            textStart += line.Text.Length + 1;
        }
        _textLength = textStart - 1;
        _scroll.ContentHeight = top - (_blocks[^1].Line.Kind == LineKind.Heading ? 4f : 3f);
        _measuredWidth = width;
    }

    internal void Draw(D2dTarget g, UiThemePalette theme, UiHitMap hit, UiRect box, Action<string> openLink,
        Action<string, Action> registerClick)
    {
        if (hit.ShowFocus && hit.FocusId != Id) ClearSelection();
        g.FillRoundedRect(box, 8f, theme.SurfaceAlt);
        g.DrawRoundedRect(box, 8f, _textFocused || hit.IsHover(Id) ? theme.Accent : theme.Border, 1f);
        _visible = hit.VisiblePart(box);
        if (_visible.IsEmpty) return;
        hit.Add(Id, box, UiCursorKind.IBeam, useInlineEditor: false);
        hit.Describe(Id, L10n.T("Upd.Changelog"), UiAccessibleRole.TextBox);
        registerClick(Id, () => _textFocused = true);

        var viewport = box.Deflate(2f, VerticalPadding);
        _textViewport = new UiRect(box.X + HorizontalPadding, viewport.Y, _measuredWidth, viewport.Height);
        var visibleText = UiHitMap.Intersect(_textViewport, _visible);
        if (!visibleText.IsEmpty)
        {
            g.PushClip(_textViewport);
            hit.PushClip(_textViewport);
            try
            {
                float top = _textViewport.Y - _scroll.Offset;
                int start = Math.Min(_anchor, _caret), end = Math.Max(_anchor, _caret);
                for (int i = BlockAt(visibleText.Y - top); i < _blocks.Count; i++)
                {
                    var block = _blocks[i];
                    float y = top + block.Top;
                    if (y >= visibleText.Bottom) break;
                    DrawBlock(g, theme, hit, i, block, y, start, end, openLink, registerClick);
                }
            }
            finally
            {
                hit.PopClip();
                g.PopClip();
            }
        }
        _scroll.Draw(g, theme, hit, ScrollId, viewport);
    }

    private void DrawBlock(D2dTarget g, UiThemePalette theme, UiHitMap hit, int index, Block block, float y,
        int selectionStart, int selectionEnd, Action<string> openLink, Action<string, Action> registerLink)
    {
        float left = _textViewport.X;
        if (block.Line.Kind == LineKind.Rule)
        {
            g.DrawLine(left, y + block.Height / 2f, _textViewport.Right, y + block.Height / 2f, theme.Border, 1f, roundCaps: false);
            return;
        }
        if (block.Layout is not { } layout) return;
        float x = left + block.Indent;
        if (block.Line.Kind == LineKind.ListItem)
            g.DrawText(block.Line.Marker, new UiRect(left, y, block.Indent - 8f, block.Height),
                theme.TextPrimary, 12f, hAlign: UiTextAlign.Trailing, vAlign: UiVertAlign.Top);
        else if (block.Line.Kind == LineKind.Quote)
            g.FillRect(new UiRect(left, y, 2f, block.Height), theme.Border);

        int start = Math.Max(0, selectionStart - block.TextStart);
        int end = Math.Min(block.Line.Text.Length, selectionEnd - block.TextStart);
        if (end > start)
            foreach (var rect in layout.RangeBounds(new((uint)start, (uint)(end - start))))
                g.FillRect(rect.Offset(x, y), theme.Accent.WithAlphaFraction(.27f));

        g.DrawTextLayout(layout, x, y, theme.TextPrimary, block.LinkRanges, theme.Accent);
        for (int i = 0; i < block.Line.Links.Length; i++)
        {
            string id = Id + ".link." + index + "." + i;
            bool visible = false;
            foreach (var rect in block.LinkBounds[i])
            {
                var box = rect.Offset(x, y);
                if (hit.VisiblePart(box).IsEmpty) continue;
                hit.Add(id, box, UiCursorKind.Hand);
                visible = true;
            }
            if (!visible) continue;
            var link = block.Line.Links[i];
            hit.Describe(id, block.Line.Text.Substring((int)link.Range.Start, (int)link.Range.Length));
            registerLink(id, () => openLink(link.Url));
        }
    }

    private int BlockAt(float y)
    {
        int first = 0, last = _blocks.Count - 1;
        while (first < last)
        {
            int middle = (first + last + 1) / 2;
            if (_blocks[middle].Top <= y) first = middle;
            else last = middle - 1;
        }
        return first;
    }

    internal bool OnWheel(float x, float y, float delta)
    {
        if (!_visible.Contains(x, y)) return false;
        float before = _scroll.Offset;
        _scroll.OnWheel(delta);
        return before != _scroll.Offset;
    }

    internal bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (targetId == ScrollId) return _scroll.BeginDrag(e.Y);
        if (targetId == Id)
        {
            _textFocused = _selecting = true;
            _anchor = _caret = PositionAt(e.X, e.Y);
            return true;
        }
        return ClearSelection();
    }

    internal bool OnPointerMove(float x, float y)
    {
        if (_scroll.DragMove(y)) return true;
        if (!_selecting || _visible.IsEmpty) return false;
        int next = PositionAt(x, Math.Clamp(y, _visible.Y, _visible.Bottom));
        if (next == _caret) return false;
        _caret = next;
        return true;
    }

    internal bool OnPointerUp()
    {
        bool handled = _scroll.Dragging || _selecting;
        EndDrag();
        return handled;
    }

    internal void EndDrag()
    {
        _scroll.EndDrag();
        _selecting = false;
    }

    internal bool ClearSelection()
    {
        bool changed = _textFocused;
        _textFocused = _selecting = false;
        _anchor = _caret = 0;
        return changed;
    }

    internal bool HandleCopyKey(int key, bool ctrl, bool alt, nint owner, Action<string> showNotice)
    {
        if (!_textFocused || _visible.IsEmpty || !ctrl || alt) return false;
        if (key == 'A')
        {
            _anchor = 0;
            _caret = _textLength;
            return true;
        }
        if (key != 'C' || _anchor == _caret) return false;
        int start = Math.Min(_anchor, _caret), end = Math.Max(_anchor, _caret);
        var text = new StringBuilder();
        foreach (var block in _blocks)
        {
            int from = Math.Max(0, start - block.TextStart);
            int to = Math.Min(block.Line.Text.Length, end - block.TextStart);
            if (to > from) text.Append(block.Line.Text.AsSpan(from, to - from));
            int lineEnd = block.TextStart + block.Line.Text.Length;
            if (lineEnd >= start && lineEnd < end) text.AppendLine();
        }
        if (!NativeTextClipboard.TryWrite(owner, text.ToString()))
            showNotice(L10n.T("Auto.CopyFailed"));
        return true;
    }

    private int PositionAt(float x, float y)
    {
        float local = y - _textViewport.Y + _scroll.Offset;
        var block = _blocks[BlockAt(local)];
        return block.TextStart + (block.Layout?.HitPosition(x - _textViewport.X - block.Indent, local - block.Top) ?? 0);
    }

    private void ClearLayout()
    {
        foreach (var block in _blocks) block.Layout?.Dispose();
        _blocks.Clear();
    }

    internal void ReleaseLayout()
    {
        ClearLayout();
        // The same markdown and viewport must still trigger a new layout on reopen.
        _availableWidth = _measuredWidth = _unscrolledHeight = 0;
        _visible = _textViewport = default;
    }

    public void Dispose() => ClearLayout();
}
