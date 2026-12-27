using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal readonly record struct SharedPanelBackgroundLayout(UiRect Canvas, UiRect Panels, UiRect Quick, UiRect Extra, UiRect Device,
    UiRect PlannedExtra = default, UiRect PlannedDevice = default)
{
    internal SharedPanelBackgroundLayout ForEditing() => this with { Extra = PlannedExtra, Device = PlannedDevice };

    internal UiRect GetPanel(BackgroundPanel panel) => panel switch
    {
        BackgroundPanel.Quick => Quick,
        BackgroundPanel.Extra => Extra,
        BackgroundPanel.Device => Device,
        _ => Canvas,
    };
}

internal sealed partial class QuickPanelWindow
{
    private readonly record struct ConfiguredPanelPlacement(int Left, int Top, float Height, float Scale, UiRect Work);
    private SharedPanelBackgroundLayout _sharedBackgroundLayout;
    private bool _backgroundDpiRefreshPending;

    internal bool UsesSharedBackground => IsVisible && _config.SharedBackgroundImage != null;

    internal void ApplyBackgroundSettings()
    {
        UpdateSharedBackgroundLayout();
        InvalidateBackgroundPanels();
    }

    internal void InvalidateBackgroundPanels()
    {
        if (IsVisible) Invalidate();
        if (_outputVolumesPopup is { IsVisible: true } extra) extra.Invalidate();
#if SONICROUTE_PHONE
        if (_phoneCompanion is { IsVisible: true } device) device.Invalidate();
#endif
    }

    internal bool PaintSharedBackground(D2dTarget g, LayeredWindow panel, UiRect viewport, UiThemePalette theme, bool alreadyClipped = false)
    {
        var layout = _sharedBackgroundLayout;
        WicBackgroundImage? image = null;
        UiRect destination = default;
        if (_config.SharedBackgroundImage != null && !layout.Canvas.IsEmpty)
        {
            var positions = _config.SharedBackgroundPanelPositions;
            float scale = MathF.Min(1f, positions.Quick?.GetScale() ?? 1f);
            if (!layout.Extra.IsEmpty) scale = MathF.Min(scale, positions.Extra?.GetScale() ?? 1f);
            if (!layout.Device.IsEmpty) scale = MathF.Min(scale, positions.Device?.GetScale() ?? 1f);
            image = _host.Backgrounds.Get(shared: true, layout.Canvas.Width / scale, layout.Canvas.Height / scale);
            if (image != null)
            {
                var physical = LocalSurface(panel, viewport.Width, viewport.Height);
                var panelPosition = panel switch
                {
                    QuickPanelWindow => positions.Quick,
                    OutputVolumesPopupWindow => positions.Extra,
#if SONICROUTE_PHONE
                    PhoneAudioWindowView => positions.Device,
#endif
                    _ => null,
                };
                destination = BackgroundPainter.ImageDestination(layout.Canvas, physical, viewport, image.AspectRatio,
                    _config.SharedBackgroundPosition, panelPosition);
            }
        }
        if (image == null) g.ReleaseBackgroundBindings();
        float baseRadius = UiMetrics.QuickPanelCornerRadius;
        bool acrylic = panel.ApplyAcrylic(theme, baseRadius);
        float radius = LayeredWindow.AlignAcrylicRadius(baseRadius, acrylic);
        return BackgroundPainter.Paint(g, theme, image, viewport, destination, radius, alreadyClipped, acrylic);
    }

    private UiRect LocalSurface(LayeredWindow window, float width, float height) =>
        new(window.LeftPx - LeftPx, window.TopPx - TopPx, width * window.DpiScale, height * window.DpiScale);

    private void UpdateSharedBackgroundLayout()
    {
        if (_config.SharedBackgroundImage == null)
        {
            _sharedBackgroundLayout = default;
            return;
        }

        var layout = MeasureSharedBackgroundLayout();
        if (layout == _sharedBackgroundLayout) return;
        _sharedBackgroundLayout = layout;
        InvalidateBackgroundPanels();
    }

    private SharedPanelBackgroundLayout MeasureSharedBackgroundLayout()
    {
        GetMonitorWorkAreaForWindow(Handle, out int left, out int top, out int right, out int bottom, out uint dpi);
        float scale = dpi / 96f;
        var work = new UiRect((left - LeftPx) / scale, (top - TopPx) / scale, (right - left) / scale, (bottom - top) / scale);
        var quick = new UiRect(0, 0, MathF.Min(UiMetrics.QuickPanelSurfaceWidth, WidthDip) * DpiScale, HeightPx);
        UiRect extra = _outputVolumesPopup is { IsPanelOpen: true } output
            ? LocalSurface(output, output.WidthDip, output.HeightDip) : default;
        UiRect device = default;
#if SONICROUTE_PHONE
        if (_phoneCompanion is { IsPanelOpen: true } phone)
            device = LocalSurface(phone, phone.WidthDip, phone.HeightDip);
#endif
        return BuildBackgroundLayout(quick, work, scale,
            _outputVolumesPopup?.BackgroundContentHeight ?? OutputVolumesPopupWindow.MeasureContentHeight(0),
            extra, device, extraOpen: !extra.IsEmpty, deviceOpen: !device.IsEmpty);
    }

    protected override void OnDpiChanged(uint newDpi) => ScheduleSharedBackgroundDpiRefresh();

    internal void ScheduleSharedBackgroundDpiRefresh()
    {
        if (_backgroundDpiRefreshPending || _config.SharedBackgroundImage == null) return;
        _backgroundDpiRefreshPending = _host.TryPost(() =>
        {
            _backgroundDpiRefreshPending = false;
            if (IsPanelOpen) RefreshCompanionBounds();
        });
    }

    internal static SharedPanelBackgroundLayout PreviewBackgroundLayout(AppConfig config, float extraHeight)
    {
        var placement = GetConfiguredPlacement(config);
        float scale = placement.Scale;
        var quick = new UiRect(0, 0, UiMetrics.QuickPanelSurfaceWidth * scale, MathF.Round(placement.Height * scale));
        return BuildBackgroundLayout(quick, placement.Work, scale, extraHeight, default, default,
            config.QuickPanelShowAllOutputVolumes, config.QuickPanelShowPhoneAudio);
    }

    private static ConfiguredPanelPlacement GetConfiguredPlacement(AppConfig config)
    {
        int px = 0, py = 0;
        bool custom = string.Equals(config.QuickPanelPosMode, "custom", StringComparison.OrdinalIgnoreCase) &&
            config.QuickPanelCustomX >= 0 && config.QuickPanelCustomY >= 0;
        if (custom)
        {
            float primaryScale = PrimaryCoordinateScale();
            px = (int)MathF.Round(config.QuickPanelCustomX * primaryScale);
            py = (int)MathF.Round(config.QuickPanelCustomY * primaryScale);
        }
        GetMonitorWorkAreaForPoint(px, py, out int left, out int top, out int right, out int bottom, out uint dpi);
        float scale = dpi / 96f;
        float height = Math.Clamp(config.QuickPanelHeight, UiMetrics.QuickPanelMinHeight, UiMetrics.QuickPanelMaxHeight);
        height = MathF.Min(height, MathF.Max(240f, (bottom - top) / scale - 16f));
        float panelWidth = UiThemePalette.Resolve(config).Acrylic
            ? UiMetrics.QuickPanelSurfaceWidth : UiMetrics.QuickPanelWindowWidth;
        int w = (int)MathF.Round(panelWidth * scale), h = (int)MathF.Round(height * scale);
        if (!custom)
        {
            px = right - w - (int)MathF.Round(12f * scale);
            py = Math.Max(top + (int)MathF.Round(6f * scale), bottom - h - (int)MathF.Round(10f * scale));
        }
        px = Math.Clamp(px, left, Math.Max(left, right - w));
        py = Math.Clamp(py, top, Math.Max(top, bottom - h));
        var work = new UiRect((left - px) / scale, (top - py) / scale, (right - left) / scale, (bottom - top) / scale);
        return new(px, py, height, scale, work);
    }

    private static SharedPanelBackgroundLayout BuildBackgroundLayout(UiRect quick, UiRect work, float scale,
        float extraHeight, UiRect actualExtra, UiRect actualDevice, bool extraOpen, bool deviceOpen)
    {
        var owner = new UiRect(0, 0, quick.Width / scale, quick.Height / scale);
        var canvas = quick;
        UiRect? occupied = null;
        UiRect device = default;
#if SONICROUTE_PHONE
        var plannedDevice = PhoneAudioWindowView.ArrangeLayout(owner, work);
        device = actualDevice.IsEmpty ? ToPixels(plannedDevice, scale) : actualDevice;
        occupied = plannedDevice;
        canvas = Union(canvas, device);
#endif
        var extraSolo = ToPixels(OutputVolumesPopupWindow.ArrangeLayout(owner, work, extraHeight, null), scale);
        var extraOccupied = ToPixels(OutputVolumesPopupWindow.ArrangeLayout(owner, work, extraHeight, occupied), scale);
        var extra = actualExtra.IsEmpty ? (deviceOpen ? extraOccupied : extraSolo) : actualExtra;
        // Reserve room for the expanded output list before the audio endpoints arrive.
        // Also keep both docking positions so closing either companion retains the crop.
        var expandedSolo = ToPixels(OutputVolumesPopupWindow.ArrangeLayout(owner, work, owner.Height, null), scale);
        var expandedOccupied = occupied.HasValue
            ? ToPixels(OutputVolumesPopupWindow.ArrangeLayout(owner, work, owner.Height, occupied), scale) : expandedSolo;
        canvas = Union(Union(Union(canvas, extra), expandedSolo), expandedOccupied);
        canvas = Union(Union(canvas, extraSolo), extraOccupied);
        var panels = extraOpen ? Union(quick, extra) : quick;
        if (deviceOpen && !device.IsEmpty) panels = Union(panels, device);
        return new SharedPanelBackgroundLayout(canvas, panels, quick, extraOpen ? extra : default,
            deviceOpen ? device : default, extraOpen ? extra : extraOccupied, device);
    }

    private static UiRect ToPixels(UiRect rect, float scale) =>
        new(MathF.Round(rect.X * scale), MathF.Round(rect.Y * scale),
            MathF.Round(rect.Width * scale), MathF.Round(rect.Height * scale));

    private static UiRect Union(UiRect a, UiRect b)
    {
        float x = MathF.Min(a.X, b.X), y = MathF.Min(a.Y, b.Y);
        return new UiRect(x, y, MathF.Max(a.Right, b.Right) - x, MathF.Max(a.Bottom, b.Bottom) - y);
    }
}
