using System.Diagnostics;
using SonicRoute.Native.Product;

namespace SonicRoute.Native.Ui;

internal abstract unsafe partial class LayeredWindow
{
    private UiTransition _panelX, _panelY, _panelAlpha;
    private LayeredWindow? _dockOwner;
    private int _frameX, _frameY;
    private byte _frameAlpha = 255;
    private const byte MinBlurAlpha = 20;
    private bool _panelPresentation, _panelClosing;
    private nint _frameMonitor;
    private long _frameInterval;

    internal long NextFrame { get; private set; }
    internal bool IsPanelOpen => IsVisible && !_panelClosing;
    internal bool IsPanelClosing => _panelClosing;
    protected bool PanelAnimationsEnabled { get; private set; }
    protected bool IsHolidayOnlyFrame { get; private set; }
    protected bool UsedUiLayerCache { get; set; }
    protected virtual bool WasHolidayOnlyAdvance => false;
    protected long MonitorFrameInterval => _frameInterval;
    protected byte FrameAlpha => _frameAlpha;

    protected void SetFrameAlpha(byte alpha)
    {
        byte previous = _frameAlpha;
        _frameAlpha = alpha;
        // The compositor's blur is independent of the layered bitmap's alpha.
        // A redraw during fade-out must stay unblurred, and a reversed fade
        // needs a fresh surface when it becomes visible again.
        if (alpha < MinBlurAlpha)
        {
            if (AcrylicActive) ReleaseAcrylic();
        }
        else if (previous < MinBlurAlpha) Invalidate();
    }

    protected void ShowAnimatedPanel(LayeredWindow? owner = null, bool activate = true, bool animate = true)
    {
        if (_disposed) return;
        bool wasVisible = IsVisible;
        bool wasClosing = _panelClosing;
        _panelPresentation = true;
        _panelClosing = false;
        _dockOwner = owner;
        PanelAnimationsEnabled = ClientAreaAnimationsEnabled();
        EnsureCreated(GetWindowTitle());
        if (!wasVisible)
        {
            var (x, y) = PanelTravel(owner == null ? 12f : 14f);
            bool slide = animate && PanelAnimationsEnabled;
            _panelX.Set(slide ? x : 0);
            _panelY.Set(slide ? y : 0);
            _panelAlpha.Set(slide ? 0.08f : 1f);
            RecordPanelFrame();
        }

        if (!animate || !PanelAnimationsEnabled)
        {
            SetPanelTarget(open: true, milliseconds: 0);
            if (wasVisible) PresentPanelFrame();
        }

        if (!wasVisible) Show(activate);
        else
        {
            // While closing, invalidations (including theme changes) are suppressed.
            if (wasClosing) Invalidate();
            if (activate && !NoActivate)
            {
                SetForegroundWindow(Handle);
                SetFocus(Handle);
            }
        }

        if (animate && PanelAnimationsEnabled && (!wasVisible || wasClosing))
            SetPanelTarget(open: true, owner == null ? 220 : 200);
    }

    private void CloseAnimatedPanel()
    {
        _panelClosing = true;
        PluginInput?.Clear();
        _paintPending = false;
        ReleasePointerCapture();
        ReleaseAccessibility();
        OnPanelClosing();
        int duration = _dockOwner == null ? 130 : 140;
        SetPanelTarget(open: false, duration);
    }

    private (float X, float Y) PanelTravel(float distance)
    {
        if (_dockOwner is not { } owner) return (0, distance);
        int left = owner.LeftPx - (LeftPx + WidthPx);
        int right = LeftPx - (owner.LeftPx + owner.WidthPx);
        int above = owner.TopPx - (TopPx + HeightPx);
        int below = TopPx - (owner.TopPx + owner.HeightPx);
        return Math.Max(above, below) > Math.Max(left, right)
            ? (0, above > below ? distance : -distance)
            : (left > right ? distance : -distance, 0);
    }

    private void SetPanelTarget(bool open, int milliseconds)
    {
        long now = Stopwatch.GetTimestamp();
        float alpha = open ? 1f : 0f;
        var (x, y) = open ? (0f, 0f) : PanelTravel(_dockOwner == null ? 6f : 10f);
        float remaining = MathF.Abs(alpha - _panelAlpha.Value);
        int duration = (int)MathF.Round(milliseconds * Math.Clamp(remaining / 0.92f, 0.35f, 1f));
        _panelX.Retarget(x, now, duration, accelerate: !open);
        _panelY.Retarget(y, now, duration, accelerate: !open);
        _panelAlpha.Retarget(alpha, now, duration, accelerate: !open);
        if (duration != 0)
        {
            RequestAnimationFrame(now);
            WakeFrameIfDelayed();
        }
    }

    private void HoldPanelPosition()
    {
        if (!_panelPresentation || _panelClosing) return;
        _panelX.Set(_panelX.Value);
        _panelY.Set(_panelY.Value);
    }

    private void ResumePanelPosition()
    {
        if (!_visible || !_panelPresentation || _panelClosing || _leftClickCount != 0 || _rightPointerDown ||
            (_panelX.Value == 0 && _panelY.Value == 0)) return;
        long now = Stopwatch.GetTimestamp();
        int duration = PanelAnimationsEnabled ? 100 : 0;
        _panelX.Retarget(0f, now, duration);
        _panelY.Retarget(0f, now, duration);
        if (duration == 0) PresentPanelFrame();
        else RequestAnimationFrame(now);
    }

    protected void RequestAnimationFrame() => RequestAnimationFrame(Stopwatch.GetTimestamp());

    private void RequestAnimationFrame(long now)
    {
        if (!_visible || IsMinimized || Handle == 0 || NextFrame != 0 ||
            NativeApplicationWindow.FrameClock is not { } clock) return;
        ReadFrameMonitor(refreshRate: true);
        NextFrame = NextFrameAfter(now);
        clock.Request(this);
    }

    private bool ReadFrameMonitor(bool refreshRate)
    {
        var bounds = new WinRect { Left = LeftPx + _frameX, Top = TopPx + _frameY,
            Right = LeftPx + _frameX + WidthPx, Bottom = TopPx + _frameY + HeightPx };
        nint monitor = MonitorFromRect(ref bounds, 2);
        if (!refreshRate && monitor == _frameMonitor) return false;
        _frameMonitor = monitor;
        long interval = UiFrameClock.GetFrameInterval(monitor);
        if (interval == _frameInterval) return false;
        _frameInterval = interval;
        return true;
    }

    private void UpdateFrameMonitor(bool refreshRate = false)
    {
        if (NextFrame == 0 || !ReadFrameMonitor(refreshRate)) return;
        NextFrame = NextFrameAfter(Stopwatch.GetTimestamp());
        NativeApplicationWindow.FrameClock?.UpdateDeadline();
    }

    private long NextFrameAfter(long now)
    {
        long interval = _frameInterval;
        if (!_panelX.Running && !_panelY.Running && !_panelAlpha.Running)
        {
            long slow = PluginInput?.Animating == true ? 0 : SlowFrameInterval;
            if (slow > interval) interval = slow;
        }
        return now - now % interval + interval;
    }

    private void WakeFrameIfDelayed()
    {
        if (NextFrame == 0 || _frameInterval <= 0) return;
        long now = Stopwatch.GetTimestamp();
        long fast = now - now % _frameInterval + _frameInterval;
        if (NextFrame > fast)
        {
            NextFrame = fast;
            NativeApplicationWindow.FrameClock?.UpdateDeadline();
        }
    }

    protected void RefreshFrameCadence()
    {
        if (NextFrame == 0 || _frameInterval <= 0) return;
        NextFrame = NextFrameAfter(Stopwatch.GetTimestamp());
        NativeApplicationWindow.FrameClock?.UpdateDeadline();
    }

    private void CancelAnimationFrame()
    {
        if (NextFrame == 0) return;
        NextFrame = 0;
        NativeApplicationWindow.FrameClock?.Cancel(this);
        if (_paintPending && _visible && !IsMinimized)
            PostMessageW(Handle, WmUserInvalidate, 0, 0);
    }

    internal void AdvanceFrame(long now)
    {
        NextFrame = NextFrameAfter(now);
        try { DrawAnimationFrame(now); }
        finally
        {
            // Expensive paints may span several refresh slots.
            long finished = Stopwatch.GetTimestamp();
            if (NextFrame != 0 && NextFrame <= finished) NextFrame = NextFrameAfter(finished);
        }
    }

    private void DrawAnimationFrame(long now)
    {
        if (!_visible || IsMinimized)
        {
            CancelAnimationFrame();
            return;
        }

        _panelX.Advance(now);
        _panelY.Advance(now);
        _panelAlpha.Advance(now);
        bool moving = _panelX.Running || _panelY.Running || _panelAlpha.Running;
        bool closing = _panelClosing;
        if (closing && !moving && CanFinishPanelClose)
        {
            HideImmediately();
            return;
        }

        byte oldAlpha = _frameAlpha;
        bool paintWasPending = _paintPending;
        bool contentChanged = !closing && AdvancePanelContent(now);
        if (!_visible || IsMinimized) return;
        bool interactionChanged = !closing && InputMap is { } map && map.AdvanceInteraction(now);
        contentChanged |= interactionChanged || PluginInput?.Animating == true;
        int oldX = _frameX, oldY = _frameY;
        bool presentationChanged = _panelPresentation ? RecordPanelFrame() : oldAlpha != _frameAlpha;
        bool redraw = contentChanged || _paintPending;
        if (redraw)
        {
            bool holidayOnly = !paintWasPending && !_paintPending && !interactionChanged && !closing && !moving
                && WasHolidayOnlyAdvance && ActiveEditor is not { IsOpen: true };
            DrawSurface(WidthPx, HeightPx, holidayOnly: holidayOnly);
        }
        if (presentationChanged || redraw) PresentCurrentFrame();
        if (!moving && !closing && !HasAnimatedPanelContent && PluginInput?.Animating != true && InputMap?.HasInteractionAnimation != true)
            CancelAnimationFrame();
        else if (oldX != _frameX || oldY != _frameY) UpdateFrameMonitor();
    }

    private bool RecordPanelFrame()
    {
        int x = (int)MathF.Round(_panelX.Value * DpiScale);
        int y = (int)MathF.Round(_panelY.Value * DpiScale);
        byte alpha = (byte)Math.Clamp(MathF.Round(_panelAlpha.Value * 255f), 0f, 255f);
        bool changed = x != _frameX || y != _frameY || alpha != _frameAlpha;
        (_frameX, _frameY) = (x, y);
        SetFrameAlpha(alpha);
        return changed;
    }

    private void PresentPanelFrame(bool recalculate = true)
    {
        if (recalculate && !RecordPanelFrame()) return;
        var dest = new Point { X = LeftPx + _frameX, Y = TopPx + _frameY };
        PresentSurface(WidthPx, HeightPx, &dest);
    }

    private void ResetPanelPresentation()
    {
        CancelAnimationFrame();
        _panelClosing = false;
        _panelX.Set(0);
        _panelY.Set(0);
        _panelAlpha.Set(1);
        _frameX = _frameY = 0;
        _frameAlpha = 255;
        _trackingLeave = false;
        if (InputMap is { } map)
        {
            map.ClearHover();
            map.ResetInteraction();
        }
    }

    private void RefreshAnimationSettings()
    {
        if (!_panelPresentation || !IsVisible) return;
        PanelAnimationsEnabled = ClientAreaAnimationsEnabled();
        if (PanelAnimationsEnabled) return;
        if (_panelClosing) HideImmediately();
        else
        {
            SetPanelTarget(open: true, milliseconds: 0);
            PresentPanelFrame();
            Invalidate();
        }
    }

    protected virtual void OnPanelClosing() { }
    protected virtual bool CanFinishPanelClose => true;
    protected virtual bool HasAnimatedPanelContent => false;
    protected virtual long SlowFrameInterval => 0;
    protected virtual bool AdvancePanelContent(long now) => false;
}
