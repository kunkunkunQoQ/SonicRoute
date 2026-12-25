using System.Globalization;

namespace SonicRoute.Native.Ui;

internal readonly record struct UiNumericRange(int Minimum, int Maximum, int UnitsPerDisplay, int KeyStep,
    string Unit, IReadOnlyList<int> Presets)
{
    public string Format(int value) => Unit.Length == 0 ? Number(value) : Number(value) + " " + Unit;

    public string Number(int value) => (value / (double)UnitsPerDisplay).ToString(UnitsPerDisplay > 100 ? "0.####" : "0.##", CultureInfo.InvariantCulture);
}

/// <summary>Owned dropdown for continuous settings. A preview becomes a setting only when committed.</summary>
internal sealed class NumericSliderPopupWindow : LayeredWindow
{
    private const string SliderId = "numeric.slider";
    private const float Pad = 10f, TrackHeight = 42f, TickHeight = 25f, MinimumWidth = 266f;
    private const float SnapDistance = 5f, ReleaseDistance = 9f;
    private const float TickFontSize = 11f;
    private readonly record struct Tick(int Value, string Id, string Label, float X, UiRect Bounds);

    private readonly LayeredWindow _owner;
    private readonly UiNumericRange _range;
    private readonly string _label;
    private readonly Func<int, int> _onCommit;
    private readonly Action<string, double> _setAccessibleValue;
    private readonly UiHitMap _hit = new();
    private readonly List<Tick> _ticks = new();
    private UiThemePalette _theme;
    private UiRect _track;
    private bool _dragging;
    private bool _keyboardFocus;
    private int _editKey;
    private int _pressedTick = -1, _snappedTick = -1, _detachedTick = -1;
    private int _committed, _preview;
    private string _valueText;
    private bool _closing;

    public UiRect Anchor { get; private init; }

    internal void RequestClose()
    {
        if (_closing || IsDisposed) return;
        _closing = true;
        PostCloseWindow();
    }

    private NumericSliderPopupWindow(UiThemePalette theme, LayeredWindow owner, string label, UiNumericRange range,
        int value, Func<int, int> onCommit, bool keyboardFocus)
        : base(MinimumWidth, TrackHeight + TickHeight + 2f * Pad, 1f, 1f)
    {
        _theme = theme;
        _owner = owner;
        _label = label;
        _range = range;
        _committed = _preview = value;
        _valueText = range.Format(value);
        _onCommit = onCommit;
        _keyboardFocus = keyboardFocus;
        _setAccessibleValue = (_, value) =>
        {
            SetPreview((int)Math.Round(value * _range.UnitsPerDisplay));
            CommitPreview();
        };
        OwnerHandle = owner.Handle;
        ToolWindow = TopMost = DestroyOnClose = true;
    }

    public static NumericSliderPopupWindow ShowFor(UiThemePalette theme, LayeredWindow owner, UiRect anchor,
        string label, UiNumericRange range, int value, Func<int, int> onCommit, bool keyboardFocus)
    {
        var popup = new NumericSliderPopupWindow(theme, owner, label, range, value, onCommit, keyboardFocus) { Anchor = anchor };
        var top = owner.DipToScreenPx(anchor.X, anchor.Y);
        var bottom = owner.DipToScreenPx(anchor.Right, anchor.Bottom);
        var center = owner.DipToScreenPx(anchor.CenterX, anchor.CenterY);
        GetMonitorWorkAreaForPoint(center.X, center.Y, out int left, out int upper, out int right, out int lower, out uint dpi);
        float scale = dpi / 96f;
        int gap = (int)MathF.Round(4f * scale);
        int height = Math.Min((int)MathF.Ceiling(popup.HeightDip * scale), Math.Max(1, lower - upper));
        int width = Math.Clamp(Math.Max(bottom.X - top.X, (int)MathF.Ceiling(MinimumWidth * scale)), 1, Math.Max(1, right - left));
        int below = lower - bottom.Y - gap;
        int above = top.Y - gap - upper;
        int y = below < height && above > below ? top.Y - gap - height : bottom.Y + gap;
        popup.SetBoundsPx(Math.Clamp(top.X, left, Math.Max(left, right - width)),
            Math.Clamp(y, upper, Math.Max(upper, lower - height)), width / scale, height / scale);
        popup.Show(activate: true);
        return popup;
    }

    protected override string GetWindowTitle() => _label;
    protected override UiHitMap InputMap => _hit;
    protected override string AccessibleFocusId => SliderId;

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        Invalidate();
    }

    protected override void OnDpiChanged(uint newDpi) => ReleasePointerCapture();

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        _hit.Clear();
        var outer = new UiRect(1f, 1f, widthDip - 2f, heightDip - 2f);
        g.FillRoundedRect(outer, UiMetrics.ControlRadius(9), _theme.SurfaceBg);
        g.DrawRoundedRect(outer, UiMetrics.ControlRadius(9), _theme.Border, 1f);
        var track = new UiRect(Pad, Pad, widthDip - 2f * Pad, TrackHeight);
        if (track.IsEmpty) return;
        if (_track != track)
        {
            _track = track;
            LayoutTicks();
        }

        g.FillRoundedRect(track, 8f, _theme.SliderBg);
        float progress = _range.Minimum == _range.Maximum ? 1f : Position(_preview);
        var fill = track with { Width = track.Width * progress };
        if (!fill.IsEmpty) g.FillRoundedRect(fill, MathF.Min(8f, fill.Width / 2f), _theme.Accent);
        if (_keyboardFocus) g.DrawRoundedRect(track, 8f, _theme.Accent, 1f);

        // Use both theme inks when the accent boundary passes through the centered value.
        g.DrawText(_valueText, track, _theme.TextPrimary, 14f, 600, UiTextAlign.Center);
        if (!fill.IsEmpty)
        {
            g.PushClip(fill);
            g.DrawText(_valueText, track, _theme.AccentIconInk, 14f, 600, UiTextAlign.Center);
            g.PopClip();
        }

        _hit.Add(SliderId, track, UiCursorKind.Hand);
        if (_hit.AccessibilityEnabled)
        {
            double units = _range.UnitsPerDisplay;
            _hit.DescribeRange(SliderId, track, _label + " (" + _range.Unit + ")", true, _preview / units,
                _range.Maximum / units, 1 / units, _range.KeyStep / units, null, _setAccessibleValue,
                minimum: _range.Minimum / units);
        }
        foreach (var tick in _ticks)
        {
            bool selected = _preview == tick.Value;
            bool hot = _hit.IsHover(tick.Id);
            var ink = selected || hot ? _theme.TextPrimary : _theme.TextSecondary;
            g.DrawLine(tick.X, track.Bottom + 4f, tick.X, track.Bottom + 8f, selected || hot ? _theme.Accent : ink, 1f);
            g.DrawText(tick.Label, tick.Bounds.Deflate(0, 8f, 0, 0), ink, TickFontSize, selected ? 600 : 400, UiTextAlign.Center);
            _hit.Add(tick.Id, tick.Bounds, UiCursorKind.Hand);
            if (_hit.AccessibilityEnabled) _hit.Describe(tick.Id, _range.Format(tick.Value), UiAccessibleRole.ListItem, selected);
        }
    }

    private void LayoutTicks()
    {
        _ticks.Clear();
        foreach (int value in _range.Presets)
        {
            if (value < _range.Minimum || value > _range.Maximum) continue;
            float x = PositionX(value);
            string label = _range.Number(value);
            float textWidth = D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, TickFontSize, 600,
                _track.Width, TickHeight, wrap: false).Width;
            float width = MathF.Ceiling(textWidth) + 8f;
            if (width > _track.Width) continue;
            float left = Math.Clamp(x - width / 2f, _track.X, MathF.Max(_track.X, _track.Right - width));
            var bounds = new UiRect(left, _track.Bottom, width, TickHeight);
            if (_ticks.Exists(t => !UiHitMap.Intersect(t.Bounds, bounds).IsEmpty)) continue;
            _ticks.Add(new(value, "numeric.tick:" + value.ToString(CultureInfo.InvariantCulture), label, x, bounds));
        }
        _ticks.Sort(static (a, b) => a.Value.CompareTo(b.Value));
    }

    private float Position(int value) =>
        Math.Clamp((float)(value - (double)_range.Minimum) / Math.Max(1, _range.Maximum - _range.Minimum), 0f, 1f);

    private float PositionX(int value) => _track.X + 1f + Position(value) * MathF.Max(0f, _track.Width - 2f);

    private int PointerValue(float x)
    {
        double progress = Math.Clamp((x - _track.X - 1f) / MathF.Max(1f, _track.Width - 2f), 0f, 1f);
        if (_snappedTick >= 0)
        {
            if (MathF.Abs(x - _ticks[_snappedTick].X) <= ReleaseDistance) return _ticks[_snappedTick].Value;
            _detachedTick = _snappedTick;
            _snappedTick = -1;
        }
        // After pulling free, the same tick stays detached for the rest of this gesture.
        // This lets the pointer come back to a value immediately beside the preset.
        float nearest = SnapDistance;
        for (int i = 0; i < _ticks.Count; i++)
        {
            if (i == _detachedTick) continue;
            var tick = _ticks[i];
            if ((progress == 0 && tick.Value != _range.Minimum) || (progress == 1 && tick.Value != _range.Maximum))
                continue;
            float distance = MathF.Abs(x - tick.X);
            if (distance > nearest) continue;
            _snappedTick = i;
            nearest = distance;
        }
        return _snappedTick >= 0 ? _ticks[_snappedTick].Value
            : _range.Minimum + (int)Math.Round(progress * (_range.Maximum - _range.Minimum));
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        if (_hit.UpdateHover(xDip, yDip)) Invalidate();
        SetCursorKind(_dragging || _hit.Hovered != null ? UiCursorKind.Hand : UiCursorKind.Arrow);
        if (_dragging && leftDown) SetPreview(PointerValue(xDip));
    }

    protected override void OnPointerLeave()
    {
        if (_hit.UpdateHover(-1f, -1f)) Invalidate();
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (_closing || e.Button != UiMouseButton.Left) return;
        _keyboardFocus = false;
        _editKey = 0;
        _snappedTick = _detachedTick = -1;
        _dragging = _track.Contains(e.X, e.Y);
        _pressedTick = _ticks.FindIndex(t => t.Bounds.Contains(e.X, e.Y));
        SetPreview(_dragging ? PointerValue(e.X) : _pressedTick >= 0 ? _ticks[_pressedTick].Value : _committed);
        Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (_closing || e.Button != UiMouseButton.Left) return;
        bool commit = _dragging || (_pressedTick >= 0 && _ticks[_pressedTick].Bounds.Contains(e.X, e.Y));
        if (_dragging) SetPreview(PointerValue(e.X));
        _dragging = false;
        _pressedTick = -1;
        if (commit) CommitPreview();
        else SetPreview(_committed);
        OnPointerMove(e.X, e.Y, leftDown: false);
    }

    protected override void OnCaptureLost()
    {
        _dragging = false;
        _pressedTick = _snappedTick = _detachedTick = -1;
        SetPreview(_committed);
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (_closing) return false;
        if (vk == 0x1B || (vk == 0x26 && alt) || vk == 0x09)
        {
            _closing = true;
            CloseWindow();
            ReturnPopupFocus(_owner.Handle, advance: vk == 0x09, reverse: shift);
            return true;
        }
        if (ctrl || alt) return false;
        if (vk is 0x0D or 0x20)
        {
            if (!_dragging && _pressedTick < 0) CommitPreview();
            return true;
        }
        int step = shift ? 1 : _range.KeyStep;
        int next = vk switch
        {
            0x25 or 0x28 => _preview - step, // Left / Down
            0x26 or 0x27 => _preview + step, // Up / Right
            0x24 => _range.Minimum,         // Home
            0x23 => _range.Maximum,         // End
            0x21 => NextPreset(increase: true),
            0x22 => NextPreset(increase: false),
            _ => _preview
        };
        if (vk is < 0x21 or > 0x28) return false;
        if (_dragging || _pressedTick >= 0) return true;
        _editKey = vk;
        _keyboardFocus = true;
        SetPreview(Math.Clamp(next, _range.Minimum, _range.Maximum));
        Invalidate();
        return true;
    }

    protected override bool OnKeyUp(int vk)
    {
        if (_closing || vk != _editKey) return false;
        _editKey = 0;
        CommitPreview();
        return true;
    }

    private int NextPreset(bool increase)
    {
        if (increase)
        {
            foreach (var tick in _ticks)
                if (tick.Value > _preview) return tick.Value;
            return _range.Maximum;
        }
        for (int i = _ticks.Count - 1; i >= 0; i--)
            if (_ticks[i].Value < _preview) return _ticks[i].Value;
        return _range.Minimum;
    }

    protected override void PerformAccessibleItem(string id, bool activate)
    {
        if (_closing) return;
        if (!activate)
        {
            RequestFocus();
            _keyboardFocus = true;
            Invalidate();
            return;
        }
        if (_dragging || _pressedTick >= 0) return;
        foreach (var tick in _ticks)
        {
            if (tick.Id != id) continue;
            SetPreview(tick.Value);
            CommitPreview();
            break;
        }
    }

    protected override void OnActivated(bool active)
    {
        if (!active) RequestClose();
    }

    protected override void OnClosed()
    {
        _closing = true;
        base.OnClosed();
    }

    private void SetPreview(int value)
    {
        if (_preview == value) return;
        _preview = value;
        _valueText = _range.Format(value);
        Invalidate();
    }

    private void CommitPreview()
    {
        if (_preview != _committed) _committed = _onCommit(_preview);
        SetPreview(_committed);
    }
}
