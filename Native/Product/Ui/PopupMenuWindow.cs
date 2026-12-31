using System;
using System.Collections.Generic;

namespace SonicRoute.Native.Ui;

internal sealed class UiMenuItem
{
    private static int _nextAccessibleId;
    private string? _accessibleId;
    private bool? _checked;
    internal string AccessibleId => _accessibleId ??= "menu.item." + System.Threading.Interlocked.Increment(ref _nextAccessibleId);
    internal bool MatchesAccessibleId(string id) => _accessibleId == id;
    internal bool? CheckedState => _checked;
    internal Product.PluginView? PluginView { get; init; }
    internal Product.PluginView? PluginSource { get; init; }
    internal string PluginContext { get; init; } = "";
    internal static void AddPlugin(List<UiMenuItem> menu, string slot, string context = "")
    {
        foreach (var view in Product.PluginUi.Shared(slot))
        {
            if (view.Disposed || !view.Client.Online) continue;
            if (view.MenuSpec is { ValueKind: System.Text.Json.JsonValueKind.Array } spec)
            {
                int budget = 1024;
                menu.AddRange(BuildPluginMenu(view, spec, context, 0, ref budget));
            }
            else
                menu.Add(new() { Text = view.Client.Title, PluginView = view, PluginContext = context });
        }
    }
    private static List<UiMenuItem> BuildPluginMenu(Product.PluginView view, System.Text.Json.JsonElement items,
        string context, int depth, ref int budget)
    {
        var list = new List<UiMenuItem>();
        foreach (var item in items.EnumerateArray())
        {
            if (--budget < 0) break;
            if (item.ValueKind == System.Text.Json.JsonValueKind.Object && item.TryGetProperty("separator", out var sep) && sep.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                list.Add(new() { IsSeparator = true, PluginSource = view });
                continue;
            }
            string rawLabel = item.ValueKind == System.Text.Json.JsonValueKind.String ? item.GetString() ?? "" :
                item.ValueKind == System.Text.Json.JsonValueKind.Object && item.TryGetProperty("label", out var lbl) && lbl.ValueKind == System.Text.Json.JsonValueKind.String ? lbl.GetString()! : "";
            string label = Product.PluginUi.ExpandTemplate(rawLabel, view, null, context);
            if (!Product.PluginManifest.Label(label)) continue;

            bool ResolveFlag(string prop)
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object || !item.TryGetProperty(prop, out var v)) return false;
                if (v.ValueKind == System.Text.Json.JsonValueKind.True) return true;
                if (v.ValueKind == System.Text.Json.JsonValueKind.String && v.GetString() is { Length: > 0 } key)
                    return view.Tree.State.GetValueOrDefault(key) is "true" or "True" or "1";
                return false;
            }
            string StrProp(string prop, string fallback = "") =>
                item.ValueKind == System.Text.Json.JsonValueKind.Object && item.TryGetProperty(prop, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                    ? v.GetString()! : fallback;

            string val = Product.PluginUi.ExpandTemplate(StrProp("value", label), view, null, context);
            string nodeId = StrProp("id", view.Id);
            string openPage = StrProp("openPage");
            string actionKey = StrProp("action", val);
            UiIcon? icon = Enum.TryParse<UiIcon>(StrProp("icon"), true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
            List<UiMenuItem>? sub = depth < 6 && item.ValueKind == System.Text.Json.JsonValueKind.Object &&
                item.TryGetProperty("items", out var children) && children.ValueKind == System.Text.Json.JsonValueKind.Array
                ? BuildPluginMenu(view, children, context, depth + 1, ref budget) : null;

            list.Add(new()
            {
                Text = label,
                PluginSource = view,
                Enabled = !ResolveFlag("disabled"),
                Checked = ResolveFlag("checked"),
                Icon = icon,
                SubItems = sub,
                Click = () =>
                {
                    if (view.Disposed || !view.Client.Online) return;
                    if (openPage.Length > 0) view.Client.OpenPage(openPage);
                    if (view.Client.Slot.Manifest.Ui != null)
                    {
                        if (actionKey.Length > 0) view.Client.Invoke(actionKey, view, val, context);
                    }
                    else
                    {
                        view.Client.Send(new("ui.event", Id: view.Id, Node: nodeId, Verb: "menu", Value: val, Text: context, Args: [val]));
                    }
                }
            });
        }
        return list;
    }
    public string Text { get; set; } = "";
    public Action? Click { get; init; }
    public bool IsSeparator { get; init; }
    public bool IsText { get; private init; }
    internal bool CanSelect => Enabled && !IsText && !IsSeparator;
    public bool Checked { get => _checked == true; init => _checked = value; }
    public bool Enabled { get; init; } = true;
    public UiIcon? Icon { get; init; }
    internal string[]? IconPath { get; init; }
    public ComboAppIcon? AppIcon { get; init; }
    public string? Tooltip { get; set; }
    public List<UiMenuItem>? SubItems { get; init; }
    public Func<List<UiMenuItem>>? BuildSubItems { get; init; }
    internal bool HasSubmenu => BuildSubItems != null || SubItems is { Count: > 0 };
    public Action<PopupMenuWindow>? SubmenuOpened { get; init; }
    public float MaxTextWidth { get; init; } = float.PositiveInfinity;

    public static UiMenuItem Separator() => new() { IsSeparator = true };
    public static UiMenuItem Information(string text, bool available = true) => new() { Text = text, IsText = true, Enabled = available };
}

/// <summary>
/// High-fidelity floating popup menu matching WPF App.xaml ConvenienceMenu / ConvenienceMenuItem.
/// Supports multi-level submenus without focus-loss teardown, vertical scrolling, async item updates, and full keyboard navigation.
/// </summary>
internal sealed class PopupMenuWindow : LayeredWindow
{
    internal event Action? Closed;

    private const float PadX = 5f; // 1 DIP frame + 4 DIP WPF menu padding
    private const float PadY = 5f;
    private const float ItemH = 30f;
    private const float SepH = 9f;

    private UiThemePalette _theme;
    private List<UiMenuItem> _items;
    private readonly List<UiRect> _itemRects = new();
    private readonly UiScrollState _scroll = new();
    private readonly UiHitMap _hit = new();
    private readonly PopupMenuWindow? _parentMenu;
    private PopupMenuWindow? _subMenu;
    private int _hoverIndex = -1;
    private int _focusedIndex = -1;
    private int _openSubIndex = -1;
    private UiMenuItem? _pressedItem;
    private float _contentHeight;
    private bool _closingAll, _focusOnLoad;
    private readonly Func<TimeSpan, Action, IDisposable>? _schedule;
    private IDisposable? _pendingHover;
    private int _anchorX, _anchorY;
    private int? _flipEdge;
    private bool _alignBottomUp;
    private bool TrayStyle => _schedule != null;
    protected override UiHitMap InputMap => _hit;
    protected override string? AccessibleFocusId => _focusedIndex >= 0 && _focusedIndex < _items.Count
        ? _items[_focusedIndex].AccessibleId : null;
    protected override bool AccessibleWindowFocused => _subMenu is not { IsVisible: true } &&
        AccessibilityApi.GetFocus() == GetRootMenu().Handle;

    private PopupMenuWindow(UiThemePalette theme, List<UiMenuItem> items, nint owner, PopupMenuWindow? parentMenu,
        Func<TimeSpan, Action, IDisposable>? schedule = null)
        : base(220f, 120f, 24f, 20f)
    {
        _theme = theme;
        _items = items;
        _parentMenu = parentMenu;
        TopMost = true;
        ToolWindow = true;
        _schedule = schedule ?? parentMenu?._schedule;
        // One foreground HWND owns keyboard navigation and outside activation for the whole chain.
        NoActivate = parentMenu != null;
        DestroyOnClose = true;
        OwnerHandle = owner;
    }

    public static PopupMenuWindow ShowAtCursor(UiThemePalette theme, List<UiMenuItem> items, nint owner, int screenXPx, int screenYPx, bool alignBottomUp = false,
        Func<TimeSpan, Action, IDisposable>? schedule = null)
    {
        var menu = new PopupMenuWindow(theme, items, owner, null, schedule);
        menu.OpenAt(screenXPx, screenYPx, alignBottomUp);
        return menu;
    }

    public static PopupMenuWindow ShowAtRect(UiThemePalette theme, List<UiMenuItem> items, LayeredWindow owner, UiRect anchorDip)
    {
        var pt = owner.DipToScreenPx(anchorDip.X, anchorDip.Bottom + 4f);
        var menu = new PopupMenuWindow(theme, items, owner.Handle, null);
        menu.OpenAt(pt.X, pt.Y, alignBottomUp: false);
        return menu;
    }

    public void UpdateItems(List<UiMenuItem> items)
    {
        if (Handle == 0 || IsDisposed || _closingAll) return;
        ReleasePointerCapture();
        CloseSubMenu();
        _items = items;
        int focus = _focusOnLoad ? items.FindIndex(i => i.CanSelect) : -1;
        _focusedIndex = _hoverIndex = focus;
        _focusOnLoad = false;
        _scroll.Offset = 0;
        Place();
    }

    internal void RemoveExpiredPluginItems()
    {
        if (_items.RemoveAll(item => (item.PluginView ?? item.PluginSource) is { } page && (page.Disposed || !page.Client.Online)) > 0)
        {
            CloseSubMenu();
            _hoverIndex=_focusedIndex=-1;
            _pressedItem=null;
            if (_items.Count==0) CloseWindow(); else Place();
        }
    }

    public void UpdateItem(UiMenuItem previous, UiMenuItem next)
    {
        if (Handle == 0 || _closingAll) return;
        int index = _items.IndexOf(previous);
        if (index < 0) return;
        _items[index] = next;
        Place();
        if (_openSubIndex == index && _subMenu != null)
        {
            if (next.HasSubmenu) _subMenu.UpdateItems(next.BuildSubItems?.Invoke() ?? next.SubItems!);
            else CloseSubMenu();
        }
    }

    public void UpdateParentLabel(string text, string tooltip)
    {
        if (_parentMenu is { } parent && parent._openSubIndex >= 0 && parent._subMenu == this)
            parent.UpdateLabel(parent._items[parent._openSubIndex], text, tooltip);
    }

    public void UpdateLabel(UiMenuItem item, string text, string tooltip)
    {
        if (Handle == 0 || !_items.Contains(item)) return;
        item.Tooltip = tooltip;
        if (item.Text == text) { Invalidate(); return; }
        item.Text = text;
        Place();
    }

    private void OpenAt(int anchorXPx, int anchorYPx, bool alignBottomUp, int? flipEdgePx = null)
    {
        (_anchorX, _anchorY, _alignBottomUp, _flipEdge) = (anchorXPx, anchorYPx, alignBottomUp, flipEdgePx);
        Place();
        Show(activate: _parentMenu == null);
    }

    private void Place()
    {
        GetMonitorWorkAreaForPoint(_anchorX, _anchorY, out int ml, out int mt, out int mr, out int mb, out uint dpi);
        float scale = dpi / 96f;
        MeasureAndLayout((mr - ml) / scale, (mb - mt) / scale, out float w, out float h);
        int wp = (int)MathF.Ceiling(w * scale), hp = (int)MathF.Ceiling(h * scale);
        int x = _anchorX, y = _alignBottomUp ? _anchorY - hp : _anchorY;
        if (x + wp > mr) x = _flipEdge.GetValueOrDefault(mr) - wp;
        if (_parentMenu == null && !_alignBottomUp && y + hp > mb) y = _anchorY - hp;
        x = Math.Clamp(x, ml, Math.Max(ml, mr - wp));
        y = Math.Clamp(y, mt, Math.Max(mt, mb - hp));
        SetBoundsPx(x, y, w, h);
        if (_subMenu is { } child && _openSubIndex >= 0)
        {
            SetChildAnchor(child, _openSubIndex);
            child.Place();
        }
    }

    private void MeasureAndLayout(float maxWDip, float maxHDip, out float widthDip, out float heightDip)
    {
        var ctx = D2dSharedContext.Instance;
        float maxW = TrayStyle ? 24f : 160f;
        bool anyLeftCol = false;
        foreach (var item in _items)
        {
            if (item.Icon is not null || item.IconPath != null || item.AppIcon != null)
                anyLeftCol = true;
        }

        float y = 0f;
        _itemRects.Clear();
        foreach (var item in _items)
        {
            if (item.IsSeparator)
            {
                _itemRects.Add(new UiRect(PadX, y, 0f, SepH));
                y += SepH;
                continue;
            }
            var size = ctx.MeasureText(item.Text, UiMetrics.FontFamily, 12.5f, 400, maxWDip, 32f, false);
            float h = TrayStyle ? size.Height + 12f : ItemH;
            float textW = MathF.Min(size.Width, item.MaxTextWidth);
            float subW = item.Checked || item.HasSubmenu ? 22f : 0f;
            float rowW = PadX * 2f + (anyLeftCol ? 28f : 10f) + textW + subW + 20f;
            if (TrayStyle)
            {
                // WPF ItemBorder has 8 DIP horizontal padding and 10 DIP before its mark.
                float mark = item.Checked || item.HasSubmenu
                    ? 10f + ctx.MeasureText(item.Checked ? "✓" : "›", UiMetrics.FontFamily, 12.5f, 400, 40f, 32f, false).Width : 0f;
                bool hasIcon = item.AppIcon != null || item.Icon is not null || item.IconPath != null;
                rowW = PadX * 2f + 16f + textW + mark + (hasIcon ? 20f : 0f);
            }
            if (rowW > maxW) maxW = rowW;
            _itemRects.Add(new UiRect(PadX, y, 0f, h));
            y += h;
        }

        _contentHeight = y;
        bool needsScroll = y + PadY * 2f > maxHDip;
        widthDip = Math.Clamp(MathF.Ceiling(maxW + (needsScroll ? UiMetrics.ScrollBarWidth + 4f : 0f)), TrayStyle ? 24f : 140f, MathF.Max(TrayStyle ? 24f : 140f, maxWDip));
        heightDip = Math.Clamp(y + PadY * 2f, TrayStyle ? 20f : 44f, MathF.Max(TrayStyle ? 20f : 44f, maxHDip));
        float itemW = widthDip - PadX * 2f - (needsScroll ? UiMetrics.ScrollBarWidth + 2f : 0f);
        for (int i = 0; i < _itemRects.Count; i++)
        {
            var r = _itemRects[i];
            _itemRects[i] = new UiRect(r.X, r.Y, itemW, r.Height);
        }
    }

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        Invalidate();
    }

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        _hit.Clear();
        DrawPopupSurface(g, _theme, widthDip, heightDip, UiMetrics.MenuCornerRadius);

        bool anyLeftCol = false;
        foreach (var it in _items)
        {
            if (it.Icon is not null || it.IconPath != null || it.AppIcon != null) { anyLeftCol = true; break; }
        }

        var view = new UiRect(PadX, PadY, widthDip - PadX * 2f, heightDip - PadY * 2f);
        _scroll.ViewportHeight = view.Height;
        _scroll.ContentHeight = _contentHeight;
        _scroll.Clamp();

        g.PushClip(view);
        _hit.PushClip(view);
        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var r = _itemRects[i].Offset(0f, view.Y - _scroll.Offset);
            if (r.Bottom < view.Y || r.Y > view.Bottom) continue;

            if (item.IsSeparator)
            {
                float sy = r.CenterY;
                g.DrawLine(r.X + 4f, sy, r.Right - 4f, sy, _theme.Rule(g), 1f, roundCaps: false);
                continue;
            }
            if (item.PluginView is { } page)
            {
                Product.PluginPainter.Paint(this,g,_theme,r,page,item.PluginContext,view);
                continue;
            }
            bool highlighted = i == _hoverIndex || i == _focusedIndex || i == _openSubIndex;
            bool selected = item.Checked && item.Enabled && g.Surfaces != null;
            if ((highlighted || selected) && item.CanSelect)
                g.FillRoundedRect(r, UiMetrics.ControlRadius(g.Surfaces == null ? 4 : 7),
                    highlighted ? _theme.NavHover : _theme.Selection(g));

            if (_hit.AccessibilityEnabled)
            {
                string id = item.AccessibleId;
                if (item.IsText)
                    _hit.DescribeControl(id, r, item.Text, UiAccessibleRole.Text, null, item.Enabled);
                else
                {
                    _hit.Add(id, r, UiCursorKind.Arrow, item.Tooltip);
                    _hit.Describe(id, item.Text, UiAccessibleRole.MenuItem, item.CheckedState, item.Enabled);
                }
            }
            else if (!string.IsNullOrEmpty(item.Tooltip))
                _hit.Add("menu.tip." + i, r, UiCursorKind.Arrow, item.Tooltip);
            if (TrayStyle)
            {
                UiColor color = selected ? _theme.SelectionInk(g)
                    : item.Enabled ? _theme.TextPrimary : _theme.TextPrimary.WithAlphaFraction(0.5f);
                string? mark = item.HasSubmenu ? "›" : item.Checked ? "✓" : null;
                var label = r.Deflate(8f, 0f);
                if (item.AppIcon is { } trayIcon)
                {
                    trayIcon.Draw(g, new(label.X, r.CenterY - 7f, 14f, 14f), color, Invalidate);
                    label = new(label.X + 20f, label.Y, MathF.Max(1f, label.Width - 20f), label.Height);
                }
                else if (item.IconPath != null || item.Icon is UiIcon)
                {
                    var glyphBox = new UiRect(label.X, r.CenterY - 7f, 14f, 14f);
                    if (item.IconPath is { } trayPath) Product.PluginPainter.DrawVector(g, trayPath, glyphBox, color, 1.1f);
                    else if (item.Icon is UiIcon trayGlyph) g.DrawIcon(trayGlyph, glyphBox, color, 1.8f);
                    label = new(label.X + 20f, label.Y, MathF.Max(1f, label.Width - 20f), label.Height);
                }
                if (mark != null)
                {
                    g.DrawText(mark, label, color, 12.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
                    float markWidth = D2dSharedContext.Instance.MeasureText(mark, UiMetrics.FontFamily, 12.5f, 400, 40f, 32f, false).Width;
                    label = new UiRect(label.X, label.Y, MathF.Max(1f, label.Width - markWidth - 10f), label.Height);
                }
                label = new UiRect(label.X, label.Y, MathF.Min(label.Width, item.MaxTextWidth), label.Height);
                g.DrawText(item.Text, label, color, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                continue;
            }
            float textLeft = r.X + (anyLeftCol ? 28f : 10f);
            if (item.AppIcon is { } appIcon)
                appIcon.Draw(g, new(r.X + 6f, r.CenterY - 8f, 16f, 16f), _theme.TextSecondary, Invalidate);
            else if (item.Icon is UiIcon || item.IconPath != null)
            {
                UiColor icCol = !item.Enabled ? _theme.TextSecondary.WithAlphaFraction(0.55f)
                    : highlighted || selected ? _theme.SelectionInk(g) : _theme.Caption(g);
                var glyph = new UiRect(r.X + 7f, r.CenterY - 7f, 14f, 14f);
                if (item.IconPath is { } path) Product.PluginPainter.DrawVector(g, path, glyph, icCol, 1.1f);
                else if (item.Icon is UiIcon ic) g.DrawIcon(ic, glyph, icCol, 1.8f);
            }
            UiColor fg = !item.Enabled
                ? _theme.TextSecondary.WithAlphaFraction(0.55f)
                : selected ? _theme.SelectionInk(g) : _theme.TextPrimary;

            float rightReserve = 10f;
            if (item.Checked)
            {
                g.DrawIcon(UiIcon.Check, new UiRect(r.Right - rightReserve - 12f, r.CenterY - 6f, 12f, 12f), fg);
                rightReserve += 20f;
            }
            if (item.HasSubmenu)
            {
                g.DrawIcon(UiIcon.ChevronRight, new UiRect(r.Right - 16f, r.CenterY - 5f, 10f, 10f), _theme.TextSecondary, 1.8f);
                rightReserve += 16f;
            }
            g.DrawText(item.Text, new UiRect(textLeft, r.Y, MathF.Max(10f, r.Right - rightReserve - textLeft), r.Height),
                fg, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }
        _hit.PopClip();
        g.PopClip();

        _scroll.Draw(g, _theme, _hit, "menu.scroll", view);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        for (var ancestor = _parentMenu; ancestor != null; ancestor = ancestor._parentMenu)
            ancestor.CancelPendingHover();
        if (leftDown && _scroll.DragMove(yDip)) { Invalidate(); return; }
        _hit.UpdateHover(xDip, yDip);
        int next = HitIndex(xDip, yDip);
        if (next != _hoverIndex)
        {
            _hoverIndex = next;
            _focusedIndex = next;
            SetCursorKind(!TrayStyle && next >= 0 && _items[next].CanSelect ? UiCursorKind.Hand : UiCursorKind.Arrow);
            CancelPendingHover();
            // Give diagonal travel to the existing child a chance to cross its parent row.
            if (!leftDown && _openSubIndex >= 0 && _schedule != null && next != _openSubIndex)
                _pendingHover = _schedule(TimeSpan.FromMilliseconds(220), () =>
                {
                    _pendingHover = null;
                    if (Handle != 0 && _hoverIndex == next) HandleSubMenuHover(next);
                });
            else if (!leftDown) HandleSubMenuHover(next);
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
        if (e.Button != UiMouseButton.Left) return;
        CancelPendingHover();
        if (_scroll.TrackRect.Contains(e.X, e.Y) && _scroll.BeginDrag(e.Y))
        {
            Invalidate();
            return;
        }
        int index = HitIndex(e.X, e.Y);
        _pressedItem = index >= 0 && _items[index].CanSelect ? _items[index] : null;
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            Invalidate();
            return;
        }
        int idx = HitIndex(e.X, e.Y);
        var pressed = _pressedItem;
        _pressedItem = null;
        if (idx >= 0 && ReferenceEquals(_items[idx], pressed)) ActivateItem(idx);
    }

    protected override void OnCaptureLost()
    {
        _pressedItem = null;
        _scroll.EndDrag();
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (_scroll.MaxOffset > 0.5f)
        {
            CloseSubMenu();
            _scroll.OnWheel(delta);
            Invalidate();
        }
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        CancelPendingHover();
        if (_subMenu is { IsVisible: true } child) return child.OnKeyDown(vk, ctrl, shift, alt);
        if (vk == 0x1B /*VK_ESCAPE*/ || (vk == 0x25 /*VK_LEFT*/ && _parentMenu is not null))
        {
            if (_parentMenu is not null)
            {
                _parentMenu.CloseSubMenu();
                _parentMenu.Invalidate();
            }
            else
            {
                CloseChain();
            }
            return true;
        }
        if (vk == 0x27 /*VK_RIGHT*/ && _focusedIndex >= 0 && _focusedIndex < _items.Count)
        {
            var cur = _items[_focusedIndex];
            if (cur.CanSelect && cur.HasSubmenu)
            {
                OpenSubMenu(_focusedIndex);
                if (_subMenu is not null && _subMenu._items.Count > 0)
                {
                    int first = _subMenu._items.FindIndex(i => i.CanSelect);
                    _subMenu._focusOnLoad = first < 0;
                    _subMenu._focusedIndex = first;
                    _subMenu._hoverIndex = first;
                    _subMenu.Invalidate();
                }
                return true;
            }
        }
        if (vk is 0x26 or 0x28 or 0x09)
        {
            int dir = vk == 0x28 || (vk == 0x09 && !shift) ? 1 : -1;
            int count = _items.Count;
            if (count == 0) return true;
            int idx = _focusedIndex < 0 ? (dir > 0 ? -1 : count) : _focusedIndex;
            for (int step = 0; step < count; step++)
            {
                idx = (idx + dir + count) % count;
                if (_items[idx].CanSelect)
                {
                    _focusedIndex = idx;
                    _hoverIndex = idx;
                    var rr = _itemRects[idx];
                    _scroll.EnsureVisible(rr.Y, rr.Bottom, 4f);
                    Invalidate();
                    break;
                }
            }
            return true;
        }
        if (vk is 0x0D or 0x20 && _focusedIndex >= 0)
        {
            ActivateItem(_focusedIndex);
            return true;
        }
        return false;
    }

    protected override void OnActivated(bool active)
    {
        if (!active && _parentMenu == null && !_closingAll && PluginInput?.HasOpenPopup != true)
        {
            _closingAll = true;
            PostCloseWindow();
        }
    }

    protected override void PerformAccessibleItem(string id, bool activate)
    {
        int index = _items.FindIndex(item => item.MatchesAccessibleId(id));
        if (index < 0 || !_items[index].CanSelect) return;
        CancelPendingHover();
        _focusedIndex = _hoverIndex = index;
        if (activate) { ActivateItem(index); return; }
        CloseSubMenu();
        GetRootMenu().RequestFocus();
        var rect = _itemRects[index];
        _scroll.EnsureVisible(rect.Y, rect.Bottom, 4f);
        Invalidate();
    }

    protected override void OnClosed()
    {
        CloseSubMenu();
        Closed?.Invoke();
        Closed = null;
        base.OnClosed();
    }

    private PopupMenuWindow GetRootMenu()
    {
        var cur = this;
        while (cur._parentMenu is not null) cur = cur._parentMenu;
        return cur;
    }

    private void CloseChain()
    {
        if (_closingAll) return;
        _closingAll = true;
        CloseSubMenu();
        CloseWindow();
    }

    private void ActivateItem(int idx)
    {
        if (_closingAll || idx < 0 || idx >= _items.Count) return;
        var item = _items[idx];
        if (!item.CanSelect) return;
        if (item.HasSubmenu)
        {
            OpenSubMenu(idx);
            return;
        }

        var root = GetRootMenu();
        root.CloseChain();
        item.Click?.Invoke();
    }

    private void HandleSubMenuHover(int idx)
    {
        if (idx >= 0 && _items[idx].HasSubmenu && _items[idx].CanSelect)
        {
            if (_openSubIndex != idx) OpenSubMenu(idx);
        }
        else if (_openSubIndex != -1)
        {
            CloseSubMenu();
        }
    }

    private void OpenSubMenu(int idx)
    {
        if (_openSubIndex == idx && _subMenu is { IsVisible: true }) return;
        CloseSubMenu();
        var sub = _items[idx].BuildSubItems?.Invoke() ?? _items[idx].SubItems;
        if (sub is null || sub.Count == 0) return;
        _openSubIndex = idx;
        var child = _subMenu = new PopupMenuWindow(_theme, sub, Handle, this);
        SetChildAnchor(child, idx);
        child.OpenAt(child._anchorX, child._anchorY, false, child._flipEdge);
        _items[idx].SubmenuOpened?.Invoke(child);
        Invalidate();
    }

    private void SetChildAnchor(PopupMenuWindow child, int idx)
    {
        var r = _itemRects[idx].Offset(0f, PadY - _scroll.Offset);
        var pt = DipToScreenPx(r.Right, r.Y);
        (child._anchorX, child._anchorY, child._flipEdge) = (pt.X, pt.Y, DipToScreenPx(r.X, r.Y).X);
    }

    private void CancelPendingHover()
    {
        _pendingHover?.Dispose();
        _pendingHover = null;
    }

    private void CloseSubMenu()
    {
        CancelPendingHover();
        _openSubIndex = -1;
        if (_subMenu is not null)
        {
            var s = _subMenu;
            _subMenu = null;
            s._closingAll = true;
            s.CloseSubMenu();
            s.CloseWindow();
        }
    }

    private int HitIndex(float x, float y)
    {
        float maxRight = WidthDip - PadX - (_scroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth + 2f : 0f);
        if (x < PadX || x > maxRight || y < PadY || y > HeightDip - PadY) return -1;
        float contentY = y - PadY + _scroll.Offset;
        for (int i = 0; i < _itemRects.Count; i++)
        {
            if (_items[i].IsSeparator || _items[i].IsText) continue;
            var r = _itemRects[i];
            if (contentY >= r.Y && contentY < r.Bottom) return i;
        }
        return -1;
    }


}
