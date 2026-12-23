using System.Diagnostics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell
{
    private const int SelectionDuration = 180, HoverDuration = 100, PageDuration = 145, SidebarDuration = 200;
    private const float PageTravel = 5f;
    private const float ItemStep = UiMetrics.NavItemHeight + 4f;

    private static readonly UiSwitchSegment[] NavigationItems =
    [
        new("nav.Apps", "Nav.Apps", UiIcon.Apps),
#if SONICROUTE_PHONE
        new("nav.Devices", "Phone.Title", UiIcon.Devices),
#endif
        new("nav.Hotkeys", "Nav.Hotkeys", UiIcon.Keyboard),
        new("nav.Theme", "Nav.Theme", UiIcon.Theme),
        new("nav.Settings", "Nav.Settings", UiIcon.Settings),
        new("nav.Automation", "Nav.Automation", UiIcon.Automation),
#if SONICROUTE_PLUGINS
        new("nav.Plugins", "Plugin.Title", UiIcon.Plugins),
#endif
        new("nav.Experimental", "Nav.Experimental", UiIcon.Experiment),
    ];

    private struct NavigationItemMotion
    {
        internal UiTransition Hover, Press, Selection;
    }

    private struct NavigationHighlight
    {
        internal int Tab;
        internal UiTransition Offset, Opacity, Travel;
        internal float StartStretch;

        internal readonly float Stretch => Travel.Value < .45f
            ? float.Lerp(StartStretch, .12f, Travel.Value / .45f)
            : .12f * (1f - Travel.Value) / .55f;
    }

    private NavigationItemMotion[] _navigationMotion = new NavigationItemMotion[NavigationItems.Length];
    private NavigationHighlight[] _navigationHighlights = new NavigationHighlight[NavigationItems.Length];
    private int _selectedHighlight;
    private bool _navigationAnimating, _navigationDirty;
    private UiRect _navigationBounds, _navigationPatch, _navigationMotionPatch;
    private UiRect _pageSnapshotBounds, _pageMotionPatch;
    private UiTransition _sidebarMotion, _pageOpacity, _pageOffset;
    private float _sidebarWidth;

    private float SidebarTargetWidth => _config.MainSidebarCollapsed ? UiMetrics.NavCollapsedWidth : UiMetrics.NavExpandedWidth;

    private int BuiltinCount => _config.ExperimentalUnlocked && _config.ExperimentalMode ? NavigationItems.Length : NavigationItems.Length - 1;
#if SONICROUTE_PLUGINS
    private int NavigationCount => BuiltinCount + _extensions.Length;
#else
    private UiScrollState? _navScroll;
    private bool _revealSelection;
    private int _layoutBuiltins;
    private int SelectedIndex => (int)_currentTab;
    private int NavigationCount => BuiltinCount;
#endif
    private float NavigationItemTop => _navigationBounds.Y + 22f - (_navScroll?.Offset ?? 0f);

    private bool PageMotionRunning => _pageOpacity.Running || _pageOffset.Running;

    private float ItemOffset(int index)
    {
        int count = BuiltinCount;
#if SONICROUTE_PLUGINS
        if (index < count) return index * ItemStep + (index == (int)MainNavTab.Experimental ? 4 : 0);
        return count * ItemStep + (count == NavigationItems.Length ? 4 : 0) + _extensions[index - count].Offset;
#else
        return index * ItemStep + (index == (int)MainNavTab.Experimental ? 4 : 0);
#endif
    }

    private void ResetNavigationMotion()
    {
        Array.Clear(_navigationMotion);
        Array.Clear(_navigationHighlights);
        _navigationAnimating = _navigationDirty = false;
        _selectedHighlight = 0;
        _layoutBuiltins = BuiltinCount;
        _revealSelection = true;
        int selected = SelectedIndex;
        _navigationMotion[selected].Selection.Set(1);
        ref var highlight = ref _navigationHighlights[0];
        highlight.Tab = selected;
        highlight.Offset.Set(ItemOffset(selected));
        highlight.Opacity.Set(1);
        highlight.Travel.Set(1f);
        _sidebarMotion.Set(_sidebarWidth = SidebarTargetWidth);
        FinishPageMotion();
        _pageMotionPatch = default;
    }

    private void BeginNavigationMotion(int previous, int target)
    {
        _revealSelection = true;
        if (!IsVisible || IsMinimized || _layoutBuiltins != BuiltinCount || !ClientAreaAnimationsEnabled())
        {
            ResetNavigationMotion();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        int distance = target - previous;
        int direction = Math.Sign(distance);
        bool adjacent = Math.Abs(distance) == 1;
        if (!adjacent)
        {
            ref var departing = ref _navigationHighlights[_selectedHighlight];
            departing.Offset.Set(departing.Offset.Value);
            departing.Opacity.RetargetSoft(0f, now, SelectionDuration);
            _selectedHighlight = FindHighlight(target);
        }

        ref var next = ref _navigationHighlights[_selectedHighlight];
        float destination = ItemOffset(target);
        if (next.Opacity.Value == 0f)
            next.Offset.Set(destination - direction * 6f);
        next.StartStretch = next.Travel.Running ? next.Stretch : 0f;
        if (adjacent)
        {
            next.Travel.Set(0f);
            next.Travel.RetargetSoft(1f, now, SelectionDuration);
        }
        next.Tab = target;
        next.Offset.RetargetSoft(destination, now, SelectionDuration);
        next.Opacity.RetargetSoft(1f, now, SelectionDuration);

        for (int i = 0; i < _navigationMotion.Length; i++)
            _navigationMotion[i].Selection.RetargetSoft(i == target ? 1f : 0f, now, SelectionDuration);
        _navigationAnimating = true;

        if (!PageMotionRunning)
        {
            _pageOpacity.Set(.56f);
            _pageOffset.Set(direction * PageTravel);
        }
        else
        {
            _pageOpacity.Set(_pageOpacity.Value);
            _pageOffset.Set(_pageOffset.Value);
        }
        _pageOpacity.RetargetSoft(1f, now, PageDuration);
        _pageOffset.RetargetSoft(0f, now, PageDuration);
        RequestAnimationFrame();
    }

    private int FindHighlight(int target)
    {
        int available = 0;
        float smallest = float.MaxValue;
        for (int i = 0; i < _navigationHighlights.Length; i++)
        {
            ref var highlight = ref _navigationHighlights[i];
            float opacity = highlight.Opacity.Value;
            if (i != _selectedHighlight && opacity > 0f && highlight.Tab == target &&
                MathF.Abs(highlight.Offset.Value - ItemOffset(target)) <= 6f) return i;
            if (i != _selectedHighlight && opacity < smallest)
            {
                available = i;
                smallest = opacity;
            }
        }
        return available;
    }

    private static bool IsNavigationItem(string? id) => id?.StartsWith("nav.", StringComparison.Ordinal) == true;

    private void UpdateNavigationPointer()
    {
        long now = Stopwatch.GetTimestamp();
        int hoverDuration = ClientAreaAnimationsEnabled() ? HoverDuration : 0;
        for (int i = 0; i < NavigationCount; i++)
        {
#if SONICROUTE_PLUGINS
            string id = i < BuiltinCount ? NavigationItems[i].Id : _extensions[i - BuiltinCount].Page.NavigationId;
#else
            string id = NavigationItems[i].Id;
#endif
            ref var motion = ref _navigationMotion[i];
            motion.Hover.RetargetSoft(_hit.IsHover(id) ? 1f : 0f, now, hoverDuration);
            motion.Press.RetargetSoft(_hit.IsActive(id) ? 1f : 0f, now, hoverDuration == 0 ? 0 : 85);
            _navigationAnimating |= motion.Hover.Running || motion.Press.Running;
        }
        _navigationDirty = _navigationAnimating;
        if (_navigationAnimating) RequestAnimationFrame();
        else Invalidate();
    }

    private bool AdvanceNavigationItems(long now)
    {
        bool changed = _navigationDirty;
        _navigationDirty = _navigationAnimating = false;
        bool builtinsOnly = true;
        float first = float.MaxValue, last = float.MinValue;
        for (int i = 0; i < _navigationMotion.Length; i++)
        {
            ref var motion = ref _navigationMotion[i];
            ref var highlight = ref _navigationHighlights[i];
            if (motion.Hover.Advance(now) | motion.Press.Advance(now) | motion.Selection.Advance(now))
            {
                if (i < BuiltinCount)
                {
                    float offset = ItemOffset(i);
                    first = MathF.Min(first, offset);
                    last = MathF.Max(last, offset);
                }
                else builtinsOnly = false;
                changed = true;
            }
            float previous = highlight.Offset.Value;
            if (highlight.Offset.Advance(now) | highlight.Opacity.Advance(now) | highlight.Travel.Advance(now))
            {
                // Include both ends of the sweep, even when the old highlight just faded out.
                builtinsOnly &= highlight.Tab < BuiltinCount;
                first = MathF.Min(first, MathF.Min(previous, highlight.Offset.Value));
                last = MathF.Max(last, MathF.Max(previous, highlight.Offset.Value));
                changed = true;
            }
            _navigationAnimating |= motion.Hover.Running || motion.Press.Running || motion.Selection.Running ||
                highlight.Offset.Running || highlight.Opacity.Running || highlight.Travel.Running;
        }
        _navigationMotionPatch = _navigationPatch;
        if (first <= last && builtinsOnly && _navScroll == null && !_sidebarMotion.Running)
        {
            // Allow for 12% vertical stretch about the row centre and antialiasing.
            const float margin = UiMetrics.NavItemHeight * .06f + 1f;
            float origin = NavigationItemTop;
            float top = MathF.Max(_navigationPatch.Y, origin + first - margin);
            float bottom = MathF.Min(_navigationPatch.Bottom, origin + last + UiMetrics.NavItemHeight + margin);
            if (bottom > top) _navigationMotionPatch = _navigationPatch with { Y = top, Height = bottom - top };
        }
        return changed;
    }

    private void DrawNavigationItems(D2dTarget g, bool registerTargets)
    {
        var bounds = _navigationBounds;
        float expanded = Math.Clamp((bounds.Width - UiMetrics.NavCollapsedWidth) /
            (UiMetrics.NavExpandedWidth - UiMetrics.NavCollapsedWidth), 0f, 1f);
        float inset = float.Lerp(12f, 14f, expanded);
        var row = new UiRect(bounds.X + inset, NavigationItemTop, bounds.Width - 2f * inset, UiMetrics.NavItemHeight);
        int count = NavigationCount;
        int selectedIndex = SelectedIndex;
        bool partialRows = !registerTargets && _navigationMotionPatch != _navigationPatch;
        var clip = partialRows ? _navigationMotionPatch : _navigationPatch;
        for (int i = 0; i < count; i++)
        {
            ref var motion = ref _navigationMotion[i];
            float hover = motion.Hover.Value * (1f - motion.Selection.Value);
            var rect = row.Offset(0f, ItemOffset(i));
            if (hover > 0f)
                g.FillRoundedRect(ScaleRect(rect, 1f - .06f * motion.Press.Value), UiMetrics.NavItemRadius, _theme.NavHover.WithAlphaFraction(hover));
        }

        for (int i = 0; i < _navigationHighlights.Length; i++)
        {
            ref var highlight = ref _navigationHighlights[i];
            if (highlight.Opacity.Value <= 0f) continue;
            var rect = row.Offset(0f, highlight.Offset.Value);
            float stretch = highlight.Travel.Running ? highlight.Stretch : 0f;
            float press = _navigationMotion[highlight.Tab].Press.Value;
            float scale = 1f - .06f * press;
            g.FillRoundedRect(ScaleRect(rect, scale, stretch), UiMetrics.NavItemRadius, _theme.NavSelected.WithAlphaFraction(highlight.Opacity.Value));
        }

        for (int i = 0; i < count; i++)
        {
            var rect = row.Offset(0f, ItemOffset(i));
#if SONICROUTE_PLUGINS
            float header = partialRows && i < BuiltinCount ? 0f : GroupHeight;
            if (rect.Bottom < clip.Y || rect.Y - header > clip.Bottom) continue;
            var extra = i < BuiltinCount ? default : _extensions[i - BuiltinCount];
            var page = extra.Page;
            var item = page == null ? NavigationItems[i] : new UiSwitchSegment(page.NavigationId, "", page.Nav.Icon);
            var motion = _navigationMotion[i];
            bool selected = i == selectedIndex;
            string label = page == null ? L10n.T(item.LabelKey) :
                page.Tree.PageTitle is { Length: > 0 } title ? title : page.PageLabel;
            if (page != null) DrawGroup(g, rect, extra.Header, expanded);
            if (registerTargets)
            {
                string description = page?.PageLabel ?? label;
                if (page?.Nav.Badge is { Length: > 0 } badge) description += " · " + badge;
                bool labelClipped = rect.Width > 60f && UiPrimitives.MeasureTextWidth(label, UiMetrics.NavFontSize, selected ? 600 : 400) > rect.Width - 52f;
                _hit.Add(item.Id, rect, UiCursorKind.Hand, page != null || _config.MainSidebarCollapsed || _sidebarMotion.Running || labelClipped ? description : null);
                _hit.Describe(item.Id, description, UiAccessibleRole.PageTab, selected);
            }
            var idle = UiColor.Blend(_theme.TextSecondary, _theme.TextPrimary, .45f * motion.Hover.Value);
            var color = UiColor.Blend(idle, _theme.Accent, motion.Selection.Value);
            float scale = 1f - .06f * motion.Press.Value;
            float iconInset = float.Lerp((UiMetrics.NavItemHeight - 19f) * .5f, 14f, expanded);
            var icon = new UiRect(rect.X + iconInset, rect.CenterY - 9.5f, 19f, 19f);
            icon = ScaleRect(icon, scale * (1f + .05f * motion.Selection.Value));
            if (page?.Nav.Path is { } path) PluginPainter.DrawVector(g, path, icon, color, 1.8f * icon.Width / 24);
            else g.DrawIcon(item.Icon, icon, color, 1.8f);
            float reserve = page == null ? 0 : DrawNavBadge(g, rect, icon, page.Nav, expanded);
#else
            if (rect.Bottom < clip.Y || rect.Y > clip.Bottom) continue;
            var item = NavigationItems[i];
            var motion = _navigationMotion[i];
            bool selected = i == selectedIndex;
            string label = L10n.T(item.LabelKey);
            if (registerTargets)
            {
                bool labelClipped = rect.Width > 60f && UiPrimitives.MeasureTextWidth(label, UiMetrics.NavFontSize, selected ? 600 : 400) > rect.Width - 52f;
                _hit.Add(item.Id, rect, UiCursorKind.Hand, _config.MainSidebarCollapsed || _sidebarMotion.Running || labelClipped ? label : null);
                _hit.Describe(item.Id, label, UiAccessibleRole.PageTab, selected);
            }
            var idle = UiColor.Blend(_theme.TextSecondary, _theme.TextPrimary, .45f * motion.Hover.Value);
            var color = UiColor.Blend(idle, _theme.Accent, motion.Selection.Value);
            float scale = 1f - .06f * motion.Press.Value;
            float iconInset = float.Lerp((UiMetrics.NavItemHeight - 19f) * .5f, 14f, expanded);
            var icon = new UiRect(rect.X + iconInset, rect.CenterY - 9.5f, 19f, 19f);
            icon = ScaleRect(icon, scale * (1f + .05f * motion.Selection.Value));
            g.DrawIcon(item.Icon, icon, color, 1.8f);
            const float reserve = 0f;
#endif
            if (rect.Width > 60f + reserve)
            {
                var text = new UiRect(rect.X + 44f, rect.Y, rect.Width - 52f - reserve, rect.Height);
                if (scale != 1f)
                    g.PushTransform(D2dMatrix3x2.ScaleTranslate(scale, text.CenterX * (1f - scale), text.CenterY * (1f - scale)));
                g.DrawText(label, text, _theme.TextPrimary.WithAlphaFraction(expanded),
                    UiMetrics.NavFontSize, selected ? 600 : 400, UiTextAlign.Leading, UiVertAlign.Center);
                if (scale != 1f) g.PopTransform();
            }
        }
    }

    private static UiRect ScaleRect(UiRect rect, float scale, float stretch = 0f)
    {
        float w = rect.Width * scale, h = rect.Height * scale * (1f + stretch);
        return new UiRect(rect.CenterX - w * .5f, rect.CenterY - h * .5f, w, h);
    }

    private void FinishPageMotion()
    {
        _pageOpacity.Set(1f);
        _pageOffset.Set(0f);
    }

    private void RenderMovingPage(D2dTarget g, UiRect content, IViewDockPage? dock)
    {
        _pageMotionPatch = default;
        // A native editor owns its own HWND and must stay aligned with the hit map.
        if (_inlineEdit.IsOpen) FinishPageMotion();
        if (!PageMotionRunning)
        {
            g.ReleaseSnapshot();
            DrawPage(g, content, dock);
            return;
        }

        float dpi = DpiScale;
        float top = MathF.Floor(_pageViewport.Y * dpi) / dpi;
        float left = MathF.Floor(_pageViewport.X * dpi) / dpi;
        var bounds = new UiRect(left, top, MathF.Ceiling(_pageViewport.Right * dpi) / dpi - left,
            MathF.Ceiling(_pageViewport.Bottom * dpi) / dpi - top);
#if SONICROUTE_PLUGINS
        if (_extension == null && !_sidebarMotion.Running && g.BeginSnapshot(bounds, dpi) is { } snapshot)
#else
        if (!_sidebarMotion.Running && g.BeginSnapshot(bounds, dpi) is { } snapshot)
#endif
        {
            _pageSnapshotBounds = bounds;
            try { DrawPage(snapshot, content, dock); }
            finally
            {
                if (g.EndSnapshot())
                    _pageMotionPatch = PageMotionBounds(content, dock);
                else
                {
                    FinishPageMotion();
                    Invalidate();
                }
            }
            DrawPageSnapshot(g);
            return;
        }

        // A real width change needs a new responsive layout. Compose it directly
        // instead of allocating a differently sized snapshot on each frame.
        g.ReleaseSnapshot();
        g.PushOpacityLayer(_pageViewport, _pageOpacity.Value);
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1f, 0f, _pageOffset.Value));
        DrawPage(g, content, dock);
        g.PopTransform();
        g.PopOpacityLayer();
    }

    private void DrawPage(D2dTarget g, UiRect content, IViewDockPage? dock)
    {
        _hit.PushClip(_pageViewport);
#if SONICROUTE_PLUGINS
        if (_extension != null) PluginPainter.Paint(this, g, _theme, content, _extension, viewport: _pageViewport);
        else _activePage!.Render(g, _theme, _hit, content);
#else
        _activePage!.Render(g, _theme, _hit, content);
#endif
        _hit.PopClip();
        dock?.RenderDock(g, _theme, _hit, _pageViewport.X);
    }

    private void DrawPageSnapshot(D2dTarget g) =>
        g.DrawSnapshot(_pageSnapshotBounds.Offset(0f, _pageOffset.Value), _pageOpacity.Value);

    private UiRect PageMotionBounds(UiRect content, IViewDockPage? dock)
    {
        // Plain built-in pages draw inside the padded content area. Keep the static
        // window edges in the DIB and cover the entire sweep, including filtering.
#if SONICROUTE_PLUGINS
        if (dock != null || _config.MainBackgroundImage != null || _hit.ShowFocus || PluginSkin.Current != null)
            return _pageViewport;
        if (PluginUi.Active && (PluginUi.Shared("main.backdrop").Any() || PluginUi.Shared("main.overlay").Any() ||
            _currentTab == MainNavTab.Hotkeys && PluginUi.Shared("hotkeys.register").Any()))
            return _pageViewport;
#else
        if (dock != null || _config.MainBackgroundImage != null || _hit.ShowFocus)
            return _pageViewport;
#endif
        var sweep = content.Deflate(-4f, -PageTravel - 4f);
        float inset = UiMetrics.MainCornerRadius + 1f;
        return sweep.X >= _pageViewport.X + 1f && sweep.Y >= _pageViewport.Y + 1f &&
            sweep.Right <= _pageViewport.Right - inset && sweep.Bottom <= _pageViewport.Bottom - inset
            ? sweep : _pageViewport;
    }

    private void DrawPageMotionPatch(D2dTarget g)
    {
        if (_pageMotionPatch != _pageViewport)
        {
            // BindDC already clips drawing to the interior patch.
            g.FillRect(_pageViewport, _theme.WindowBgAlpha);
            DrawPageSnapshot(g);
            return;
        }
        float radius = IsMaximized ? 0f : UiMetrics.MainCornerRadius;
        var window = new UiRect(0f, 0f, WidthDip, HeightDip);
        nint layer = radius > 0f ? g.PushRoundedLayer(window, radius) : 0;
        DrawMainBackdrop(g, window, radius, alreadyClipped: layer != 0);
        g.PushClip(_pageViewport);
        DrawPageSnapshot(g);
        g.PopClip();
        if (layer != 0) g.PopRoundedLayer(layer);
        g.DrawRoundedRect(window.Deflate(.5f), radius, _theme.Border, 1f);
    }

    protected override void OnAnimationSettingsChanged()
    {
#if SONICROUTE_HOLIDAYS
        _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
        if (!IsVisible) return;
        if (_clientAnimationsEnabled)
        {
            if (SyncHoliday(!IsMinimized)?.NeedsAnimation == true) RequestAnimationFrame();
            Invalidate();
            return;
        }
        ResetNavigationMotion();
        UpdateNavigationPointer();
        _modeSlide.Set(SelectedMode);
        if (_activePage is IViewAnimationPatch page) page.FinishAnimationPatches();
        SyncHoliday(!IsMinimized);
        Invalidate();
#else
        if (!IsVisible || ClientAreaAnimationsEnabled()) return;
        ResetNavigationMotion();
        UpdateNavigationPointer();
        _modeSlide.Set(SelectedMode);
        if (_activePage is IViewAnimationPatch page) page.FinishAnimationPatches();
        Invalidate();
#endif
    }
}
