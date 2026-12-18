using System;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell
{
    private const int PlacementSaveDebounceMs = 350;

    private IDisposable? _placementSaveTimer;
    private MainWindowPlacement? _baselinePlacement;
    private int _normalLeftPx;
    private int _normalTopPx;
    private float _normalWidthDip = UiMetrics.MainDefaultWidth;
    private float _normalHeightDip = UiMetrics.MainDefaultHeight;
    private bool _hasNormalBounds;
    private bool _rememberedMaximized;
    private bool _restoringPlacement;

    private bool PrepareWindowPlacementBeforeCreate(out uint expectedDpi)
    {
        if (_config.MainWindowPlacement?.Normalized() is { } saved)
        {
            ResolveRestoredBounds(saved, out int leftPx, out int topPx, out float widthDip, out float heightDip, out expectedDpi);
            SetInitialBoundsPx(leftPx, topPx, widthDip, heightDip, expectedDpi);
            _normalLeftPx = leftPx;
            _normalTopPx = topPx;
            _normalWidthDip = widthDip;
            _normalHeightDip = heightDip;
            _hasNormalBounds = true;
            _rememberedMaximized = saved.Maximized;
            return saved.Maximized;
        }

        GetMonitorWorkAreaForPoint(0, 0, out int ml, out int mt, out int mr, out int mb, out expectedDpi);
        ComputeCenteredBounds(ml, mt, mr, mb, expectedDpi, UiMetrics.MainDefaultWidth, UiMetrics.MainDefaultHeight,
            out int defLeftPx, out int defTopPx, out float defWidthDip, out float defHeightDip);
        SetInitialBoundsPx(defLeftPx, defTopPx, defWidthDip, defHeightDip, expectedDpi);
        _normalLeftPx = defLeftPx;
        _normalTopPx = defTopPx;
        _normalWidthDip = defWidthDip;
        _normalHeightDip = defHeightDip;
        _hasNormalBounds = true;
        _rememberedMaximized = false;
        return false;
    }

    private void FinalizeWindowPlacementAfterCreate(uint expectedDpi)
    {
        if (Handle == 0 || Dpi == expectedDpi) return;
        GetMonitorWorkAreaForWindow(Handle, out int workL, out int workT, out int workR, out int workB, out _);
        float scale = DpiScale;
        int workWPx = Math.Max(1, workR - workL);
        int workHPx = Math.Max(1, workB - workT);
        float workWDip = workWPx / scale;
        float workHDip = workHPx / scale;
        float minW = MathF.Min(UiMetrics.MainMinWidth, workWDip);
        float minH = MathF.Min(UiMetrics.MainMinHeight, workHDip);
        float widthDip = Math.Clamp(_normalWidthDip, minW, MathF.Max(minW, workWDip));
        float heightDip = Math.Clamp(_normalHeightDip, minH, MathF.Max(minH, workHDip));
        int wPx = Math.Clamp((int)MathF.Round(widthDip * scale), 1, workWPx);
        int hPx = Math.Clamp((int)MathF.Round(heightDip * scale), 1, workHPx);
        int leftPx = Math.Clamp(_normalLeftPx, workL, Math.Max(workL, workR - wPx));
        int topPx = Math.Clamp(_normalTopPx, workT, Math.Max(workT, workB - hPx));
        SetBoundsPx(leftPx, topPx, widthDip, heightDip);
        _normalLeftPx = leftPx;
        _normalTopPx = topPx;
        _normalWidthDip = widthDip;
        _normalHeightDip = heightDip;
    }

    private void RecordBaselinePlacementAfterFirstShow()
    {
        if (Handle == 0) return;
        if (!IsMaximized && !IsMinimized && !IsWindowMinimized && WidthDip >= MainWindowPlacement.MinDimension && HeightDip >= MainWindowPlacement.MinDimension)
        {
            _normalLeftPx = LeftPx;
            _normalTopPx = TopPx;
            _normalWidthDip = WidthDip;
            _normalHeightDip = HeightDip;
            _hasNormalBounds = true;
        }
        _rememberedMaximized = IsRestoredToMaximized;
        _baselinePlacement = BuildCurrentPlacement();
    }

    private static void ResolveRestoredBounds(
        MainWindowPlacement saved,
        out int leftPx,
        out int topPx,
        out float widthDip,
        out float heightDip,
        out uint monitorDpi)
    {
        GetMonitorWorkAreaForPoint(saved.Left, saved.Top, out _, out _, out _, out _, out uint pointDpi);
        float pointScale = pointDpi / 96f;
        int estW = Math.Max(1, (int)MathF.Round(saved.Width * pointScale));
        int estH = Math.Max(1, (int)MathF.Round(saved.Height * pointScale));
        GetMonitorWorkAreaForRect(saved.Left, saved.Top, saved.Left + estW, saved.Top + estH,
            out int workL, out int workT, out int workR, out int workB, out monitorDpi);

        float scale = monitorDpi / 96f;
        int workWPx = Math.Max(1, workR - workL);
        int workHPx = Math.Max(1, workB - workT);
        float workWDip = workWPx / scale;
        float workHDip = workHPx / scale;
        float minW = MathF.Min(UiMetrics.MainMinWidth, workWDip);
        float minH = MathF.Min(UiMetrics.MainMinHeight, workHDip);
        widthDip = Math.Clamp((float)saved.Width, minW, MathF.Max(minW, workWDip));
        heightDip = Math.Clamp((float)saved.Height, minH, MathF.Max(minH, workHDip));
        int wPx = Math.Clamp((int)MathF.Round(widthDip * scale), 1, workWPx);
        int hPx = Math.Clamp((int)MathF.Round(heightDip * scale), 1, workHPx);

        int savedRight = saved.Left + wPx;
        int savedBottom = saved.Top + hPx;
        bool intersectsWorkArea = savedRight > workL && saved.Left < workR && savedBottom > workT && saved.Top < workB;
        if (intersectsWorkArea)
        {
            leftPx = Math.Clamp(saved.Left, workL, Math.Max(workL, workR - wPx));
            topPx = Math.Clamp(saved.Top, workT, Math.Max(workT, workB - hPx));
        }
        else
        {
            leftPx = workL + Math.Max(0, (workWPx - wPx) / 2);
            topPx = workT + Math.Max(0, (workHPx - hPx) / 2);
        }
    }

    private static void ComputeCenteredBounds(
        int workL, int workT, int workR, int workB, uint dpi,
        float desiredWidthDip, float desiredHeightDip,
        out int leftPx, out int topPx, out float widthDip, out float heightDip)
    {
        float scale = dpi / 96f;
        int workWPx = Math.Max(1, workR - workL);
        int workHPx = Math.Max(1, workB - workT);
        float workWDip = workWPx / scale;
        float workHDip = workHPx / scale;
        float minW = MathF.Min(UiMetrics.MainMinWidth, workWDip);
        float minH = MathF.Min(UiMetrics.MainMinHeight, workHDip);
        widthDip = Math.Clamp(desiredWidthDip, minW, MathF.Max(minW, workWDip));
        heightDip = Math.Clamp(desiredHeightDip, minH, MathF.Max(minH, workHDip));
        int wPx = Math.Clamp((int)MathF.Round(widthDip * scale), 1, workWPx);
        int hPx = Math.Clamp((int)MathF.Round(heightDip * scale), 1, workHPx);
        leftPx = workL + Math.Max(0, (workWPx - wPx) / 2);
        topPx = workT + Math.Max(0, (workHPx - hPx) / 2);
    }

    protected override void OnMoved(int leftPx, int topPx)
    {
        if (_restoringPlacement || IsInSizeMove || !IsVisible) return;
        CapturePlacementState();
        SchedulePlacementSave();
    }

    protected override void OnResized(float widthDip, float heightDip)
    {
        if (_restoringPlacement || IsInSizeMove || !IsVisible) return;
        CapturePlacementState();
        SchedulePlacementSave();
    }

    protected override void OnDpiChanged(uint newDpi)
    {
        if (!_restoringPlacement && !IsInSizeMove && IsVisible)
        {
            CapturePlacementState();
            SchedulePlacementSave();
        }
        Invalidate();
    }

    protected override void OnExitSizeMove()
    {
        if (_restoringPlacement || Handle == 0) return;
        CapturePlacementState();
        FlushPlacementSave();
    }

    private void CapturePlacementState()
    {
        if (Handle == 0 || IsDisposed || _restoringPlacement) return;
        if (IsMinimized || IsWindowMinimized)
        {
            _rememberedMaximized = IsRestoredToMaximized;
            return;
        }

        bool maximized = IsMaximized;
        _rememberedMaximized = maximized;
        if (!maximized)
        {
            if (WidthDip >= MainWindowPlacement.MinDimension && HeightDip >= MainWindowPlacement.MinDimension)
            {
                _normalLeftPx = LeftPx;
                _normalTopPx = TopPx;
                _normalWidthDip = WidthDip;
                _normalHeightDip = HeightDip;
                _hasNormalBounds = true;
            }
            return;
        }

        EnsureNormalBoundsOnCurrentMonitor();
    }

    private void EnsureNormalBoundsOnCurrentMonitor()
    {
        nint currentMonitor = CurrentMonitor;
        if (currentMonitor == 0) return;
        if (_hasNormalBounds)
        {
            GetMonitorWorkAreaForPoint(_normalLeftPx, _normalTopPx, out _, out _, out _, out _, out uint normalDpi);
            float normalScale = normalDpi / 96f;
            int wPx = Math.Max(1, (int)MathF.Round(_normalWidthDip * normalScale));
            int hPx = Math.Max(1, (int)MathF.Round(_normalHeightDip * normalScale));
            if (GetMonitorForRect(_normalLeftPx, _normalTopPx, _normalLeftPx + wPx, _normalTopPx + hPx) == currentMonitor)
                return;
        }

        GetMonitorWorkAreaForWindow(Handle, out int ml, out int mt, out int mr, out int mb, out uint monDpi);
        float desiredW = _hasNormalBounds ? _normalWidthDip : UiMetrics.MainDefaultWidth;
        float desiredH = _hasNormalBounds ? _normalHeightDip : UiMetrics.MainDefaultHeight;
        ComputeCenteredBounds(ml, mt, mr, mb, monDpi, desiredW, desiredH,
            out _normalLeftPx, out _normalTopPx, out _normalWidthDip, out _normalHeightDip);
        _hasNormalBounds = true;
    }

    private MainWindowPlacement? BuildCurrentPlacement()
    {
        if (!_hasNormalBounds) return null;
        return new MainWindowPlacement(
            _normalLeftPx,
            _normalTopPx,
            (int)MathF.Round(_normalWidthDip),
            (int)MathF.Round(_normalHeightDip),
            _rememberedMaximized).Normalized();
    }

    private void SchedulePlacementSave()
    {
        if (_restoringPlacement || IsDisposed) return;
        _placementSaveTimer?.Dispose();
        _placementSaveTimer = _host.ScheduleOnce(TimeSpan.FromMilliseconds(PlacementSaveDebounceMs), FlushPlacementSave);
    }

    private void FlushPlacementSave()
    {
        _placementSaveTimer?.Dispose();
        _placementSaveTimer = null;
        if (_restoringPlacement || !_hasNormalBounds) return;
        if (BuildCurrentPlacement() is not { } current) return;
        if (_baselinePlacement == current) return;
        _baselinePlacement = current;
        if (_config.MainWindowPlacement == current) return;
        _config.MainWindowPlacement = current;
        ConfigService.QueueSave(_config);
    }
}
