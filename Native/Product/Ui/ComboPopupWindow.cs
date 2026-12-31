using System;
using System.Collections.Generic;

namespace SonicRoute.Native.Ui;

internal readonly record struct ComboChoice(string Key, string Label, UiIcon? Icon = null, ComboAppIcon? AppIcon = null);

/// <summary>
/// Floating scrollable dropdown popup matching WPF App.xaml RoundedComboBox + RoundedComboItem.
/// Supports keyboard navigation, type-ahead, optional sizing to the choices, and close notifications.
/// </summary>
internal sealed class ComboPopupWindow : LayeredWindow
{
    private const float ItemH = 39f;
    private const float Pad = 1f;
    private const float MaxListHeight = 320f;
    private const float RowInset = 4f;
    private const float LabelInset = 10f;
    private const float LabelFont = 13f;
    private const float AppIconSpace = 22f;
    private const float GlyphSpace = 20f;
    private const float ScrollSpace = UiMetrics.ScrollBarWidth + 2f;
    private readonly LayeredWindow _owner;

    private UiThemePalette _theme;
    private readonly IReadOnlyList<ComboChoice> _choices;
    private readonly string _selectedKey;
    private readonly Action<ComboChoice> _onSelected;
    private readonly Action? _onAppIconLoaded;
    private readonly UiScrollState _scroll = new();
    private readonly UiHitMap _hit = new();
    private int _hoverIndex = -1;
    private int _focusedIndex = -1;
    private bool _keyboardFocus;
    private int _pressedIndex = -1;
    private string _typeAhead = "";
    private long _lastTypeTick;
    private bool _closing;

    public UiRect Anchor { get; private init; }
    public static long LastClosedTick { get; private set; }
    public event Action? Closed;

    private ComboPopupWindow(
        UiThemePalette theme,
        IReadOnlyList<ComboChoice> choices,
        string selectedKey,
        Action<ComboChoice> onSelected,
        LayeredWindow owner,
        Func<Action, bool>? tryPost)
        : base(180f, 120f, 1f, 1f)
    {
        _theme = theme;
        _choices = choices;
        _selectedKey = selectedKey;
        _onSelected = onSelected;
        if (tryPost != null) _onAppIconLoaded = () => tryPost(Invalidate);
        TopMost = true;
        ToolWindow = true;
        DestroyOnClose = true;
        _owner = owner;
        OwnerHandle = owner.Handle;
    }

    internal static void Close(ref ComboPopupWindow? current)
    {
        var popup = current;
        current = null;
        if (popup == null || popup.IsDisposed) return;
        popup._closing = true;
        popup.CloseWindow();
        popup.Dispose();
    }

    internal void RequestClose()
    {
        if (_closing || IsDisposed) return;
        _closing = true;
        PostCloseWindow();
    }

    public static ComboPopupWindow ShowFor(
        UiThemePalette theme,
        LayeredWindow owner,
        UiRect comboRectDip,
        IReadOnlyList<ComboChoice> choices,
        string selectedKey,
        Action<ComboChoice> onSelected,
        Func<Action, bool>? tryPost = null,
        bool fitChoices = false)
    {
        var pop = new ComboPopupWindow(theme, choices, selectedKey, onSelected, owner, tryPost) { Anchor = comboRectDip };
        var topLeft = owner.DipToScreenPx(comboRectDip.X, comboRectDip.Y);
        var bottomRight = owner.DipToScreenPx(comboRectDip.Right, comboRectDip.Bottom);
        var center = owner.DipToScreenPx(comboRectDip.CenterX, comboRectDip.CenterY);
        GetMonitorWorkAreaForPoint(center.X, center.Y, out int ml, out int mt, out int mr, out int mb, out uint monDpi);
        float scale = monDpi / 96f;
        int gapPx = (int)MathF.Round(4f * scale);
        int below = Math.Max(0, mb - bottomRight.Y - gapPx);
        int above = Math.Max(0, topLeft.Y - gapPx - mt);
        float contentH = choices.Count * ItemH;
        int desiredHeight = (int)MathF.Ceiling(MathF.Min(MaxListHeight, MathF.Max(28f, contentH) + Pad * 2f) * scale);
        bool openAbove = desiredHeight > below && above > below;
        int heightPx = Math.Clamp(desiredHeight, 1, Math.Max(1, openAbove ? above : below));
        int yPx = openAbove ? topLeft.Y - gapPx - heightPx : bottomRight.Y + gapPx;
        yPx = Math.Clamp(yPx, mt, Math.Max(mt, mb - heightPx));
        float viewH = MathF.Max(0f, heightPx / scale - Pad * 2f);

        int widthPx = bottomRight.X - topLeft.X;
        if (fitChoices)
        {
            float maxLabelWidth = MathF.Max(1f, (mr - ml) / scale);
            float widest = 0f;
            foreach (var choice in choices)
            {
                float labelWidth = D2dSharedContext.Instance.MeasureText(choice.Label, UiMetrics.FontFamily, LabelFont, 400,
                    maxLabelWidth, ItemH, wrap: false).Width;
                float iconSpace = choice.AppIcon != null ? AppIconSpace : choice.Icon != null ? GlyphSpace : 0f;
                widest = MathF.Max(widest, labelWidth + iconSpace);
            }
            float preferredWidth = widest + 2f * (Pad + RowInset + LabelInset) + 2f;
            if (contentH - viewH > 0.5f) preferredWidth += ScrollSpace;
            widthPx = Math.Max(widthPx, (int)MathF.Ceiling(preferredWidth * scale));
        }
        widthPx = Math.Clamp(widthPx, 1, Math.Max(1, mr - ml));
        int xPx = Math.Clamp(topLeft.X, ml, Math.Max(ml, mr - widthPx));

        pop._scroll.ContentHeight = contentH;
        pop._scroll.ViewportHeight = viewH;

        for (int i = 0; i < choices.Count; i++)
        {
            if (choices[i].Key == selectedKey)
            {
                pop._focusedIndex = i;
                pop._scroll.Offset = i * ItemH;
                pop._scroll.Clamp();
                break;
            }
        }

        pop.SetBoundsPx(xPx, yPx, widthPx / scale, heightPx / scale);
        pop.Show(activate: true);
        return pop;
    }

    protected override UiHitMap InputMap => _hit;
    protected override string? AccessibleFocusId => _focusedIndex >= 0 && _focusedIndex < _choices.Count
        ? _choices[_focusedIndex].Key : null;

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        Invalidate();
    }

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        _hit.Clear();
        DrawPopupSurface(g, _theme, widthDip, heightDip, UiMetrics.ControlRadius(9));

        var view = new UiRect(Pad, Pad, widthDip - Pad * 2f, heightDip - Pad * 2f);
        _scroll.ViewportHeight = view.Height;
        _scroll.ContentHeight = _choices.Count * ItemH;
        _scroll.Clamp();

        float itemW = _scroll.MaxOffset > 0.5f ? view.Width - ScrollSpace : view.Width;
        g.PushClip(view);
        for (int i = 0; i < _choices.Count; i++)
        {
            float iy = view.Y + i * ItemH - _scroll.Offset;
            if (iy + ItemH < view.Y || iy > view.Bottom) continue;
            var r = new UiRect(view.X, iy, itemW, ItemH);
            var choice = _choices[i];
            bool sel = choice.Key == _selectedKey;
            bool hot = i == _hoverIndex;
            bool focus = _keyboardFocus && i == _focusedIndex;
            var inner = r.Deflate(RowInset);
            float radius = UiMetrics.ControlRadius(7);
            var ink = _theme.TextPrimary;
            if (g.Surfaces == null)
            {
                if (sel || hot || i == _focusedIndex)
                {
                    g.FillRoundedRect(inner, radius, _theme.Accent);
                    ink = _theme.OnAccent;
                }
            }
            else
            {
                if (sel || hot) g.FillRoundedRect(inner, radius, sel ? _theme.Selection(g) : _theme.NavHover);
                if (sel) ink = _theme.SelectionInk(g);
                if (focus) g.DrawRoundedRect(inner, radius, _theme.SelectionInk(g), 1f);
            }
            var label = inner.Deflate(LabelInset, 0f);
            if (choice.AppIcon is { } appIcon)
            {
                appIcon.Draw(g, new UiRect(label.X, label.CenterY - 8f, 16f, 16f), ink, _onAppIconLoaded);
                label = label.Deflate(AppIconSpace, 0, 0, 0);
            }
            else if (choice.Icon is UiIcon icon)
            {
                g.DrawIcon(icon, new UiRect(label.X, label.CenterY - 7f, 14f, 14f), ink);
                label = label.Deflate(GlyphSpace, 0, 0, 0);
            }
            // The full label stays available to the tooltip, type-ahead and selection callbacks.
            _hit.Add(choice.Key, UiHitMap.Intersect(view, r), UiCursorKind.Arrow, choice.Label);
            _hit.Describe(choice.Key, choice.Label, UiAccessibleRole.ListItem, sel);
            g.DrawText(choice.Label, label, ink, LabelFont, 400,
                UiTextAlign.Leading, UiVertAlign.Center, wrap: false, ellipsis: true);
        }
        g.PopClip();

        _scroll.Draw(g, _theme, _hit, "combo.scroll", view);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        if (leftDown && DragScroll(_scroll, yDip)) return;
        _hit.UpdateHover(xDip, yDip);
        int idx = HitChoiceIndex(xDip, yDip);
        if (idx != _hoverIndex || _keyboardFocus)
        {
            _keyboardFocus = false;
            _hoverIndex = idx;
            if (idx >= 0) _focusedIndex = idx;
            SetCursorKind(idx >= 0 ? UiCursorKind.Hand : UiCursorKind.Arrow);
            Invalidate();
        }
    }

    protected override void OnPointerLeave()
    {
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Invalidate();
        }
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (_closing || e.Button != UiMouseButton.Left) return;
        if (_scroll.TrackRect.Contains(e.X, e.Y) && _scroll.BeginDrag(e.Y))
        {
            Invalidate();
            return;
        }
        _pressedIndex = HitChoiceIndex(e.X, e.Y);
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (_closing || e.Button != UiMouseButton.Left) return;
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            Invalidate();
            return;
        }
        int idx = HitChoiceIndex(e.X, e.Y);
        int pressed = _pressedIndex;
        _pressedIndex = -1;
        if (idx >= 0 && idx == pressed)
        {
            CommitIndex(idx);
        }
    }

    protected override void OnCaptureLost()
    {
        _pressedIndex = -1;
        _scroll.EndDrag();
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (_scroll.OnWheel(delta)) Invalidate();
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (_closing) return false;
        if (vk == 0x1B /*ESC*/) { CloseToOwner(); return true; }
        if (_choices.Count == 0) return false;

        int next = _focusedIndex;
        switch (vk)
        {
            case 0x26 /*UP*/:
                next = _focusedIndex <= 0 ? _choices.Count - 1 : _focusedIndex - 1;
                break;
            case 0x28 /*DOWN*/:
                next = _focusedIndex < 0 ? 0 : (_focusedIndex + 1) % _choices.Count;
                break;
            case 0x24 /*HOME*/:
                next = 0;
                break;
            case 0x23 /*END*/:
                next = _choices.Count - 1;
                break;
            case 0x21 /*PRIOR*/:
                next = Math.Max(0, (_focusedIndex < 0 ? 0 : _focusedIndex) - 6);
                break;
            case 0x22 /*NEXT*/:
                next = Math.Min(_choices.Count - 1, (_focusedIndex < 0 ? 0 : _focusedIndex) + 6);
                break;
            case 0x0D /*RETURN*/:
            case 0x20 /*SPACE*/:
                if (_focusedIndex >= 0 && _focusedIndex < _choices.Count) CommitIndex(_focusedIndex);
                return true;
            default:
                return false;
        }

        FocusChoice(next);
        return true;
    }

    private void FocusChoice(int index)
    {
        _keyboardFocus = true;
        _focusedIndex = index;
        _hoverIndex = -1;
        _scroll.EnsureVisible(index * ItemH, (index + 1) * ItemH, 4f);
        Invalidate();
    }

    protected override void OnChar(char ch)
    {
        if (char.IsControl(ch) || _choices.Count == 0) return;
        long now = Environment.TickCount64;
        if (now - _lastTypeTick > 900) _typeAhead = "";
        _lastTypeTick = now;
        _typeAhead += char.ToUpperInvariant(ch);

        int start = _focusedIndex >= 0 ? (_focusedIndex + 1) % _choices.Count : 0;
        for (int step = 0; step < _choices.Count; step++)
        {
            int idx = (start + step) % _choices.Count;
            if (_choices[idx].Label.StartsWith(_typeAhead, StringComparison.OrdinalIgnoreCase))
            {
                FocusChoice(idx);
                return;
            }
        }
        // Single-char cycle fallback when prefix fails
        if (_typeAhead.Length > 1)
        {
            _typeAhead = char.ToUpperInvariant(ch).ToString();
            for (int step = 0; step < _choices.Count; step++)
            {
                int idx = (start + step) % _choices.Count;
                if (_choices[idx].Label.StartsWith(_typeAhead, StringComparison.OrdinalIgnoreCase))
                {
                    FocusChoice(idx);
                    return;
                }
            }
        }
    }

    protected override void OnActivated(bool active)
    {
        // Defer teardown out of WM_ACTIVATE so Win32 completes activating the clicked owner/companion window.
        if (!active) RequestClose();
    }

    protected override void OnClosed()
    {
        _closing = true;
        LastClosedTick = Environment.TickCount64;
        base.OnClosed();
        Closed?.Invoke();
    }

    private void CommitIndex(int idx)
    {
        if (_closing) return;
        var picked = _choices[idx];
        CloseToOwner();
        _onSelected(picked);
    }

    protected override void PerformAccessibleItem(string id, bool activate)
    {
        if (_closing) return;
        for (int i = 0; i < _choices.Count; i++)
        {
            if (_choices[i].Key != id) continue;
            if (activate) { CommitIndex(i); return; }
            FocusChoice(i);
            RequestFocus();
            return;
        }
    }

    private void CloseToOwner()
    {
        if (_closing) return;
        _closing = true;
        // Transfer foreground to the owner before destroying the active popup HWND.
        if (_owner.IsVisible) _owner.RequestFocus();
        CloseWindow();
    }

    private int HitChoiceIndex(float x, float y)
    {
        var view = new UiRect(Pad, Pad, WidthDip - Pad * 2f - (_scroll.MaxOffset > 0.5f ? ScrollSpace : 0f), HeightDip - Pad * 2f);
        if (!view.Contains(x, y)) return -1;
        int idx = (int)MathF.Floor((y - view.Y + _scroll.Offset) / ItemH);
        return idx >= 0 && idx < _choices.Count ? idx : -1;
    }
}
