using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed class BackgroundCropWindow : OwnedEditorWindow
{
    private const string Ok = "crop.ok", Cancel = "crop.cancel", Close = "crop.close", Reset = "crop.reset";
    private readonly record struct CropDrag(UiPoint Start, BackgroundCropGeometry Geometry, UiRect Frame,
        UiPoint Corner, BackgroundCrops Before);
    private readonly UiHitMap _hit = new();
    private readonly SharedPanelBackgroundLayout _layout;
    private readonly bool _shared;
    private readonly bool _sidebarCollapsed;
    private readonly Func<float, float, WicBackgroundImage?> _getImage;
    private readonly Action<BackgroundCrops> _onAccepted;
    private UiThemePalette _theme;
    private BackgroundCrops _draft;
    private BackgroundCropGeometry _geometry;
    private UiRect _canvas;
    private BackgroundPanel _selected;
    private CropDrag? _drag;
    private bool _moved, _imageAvailable, _finished;

    private BackgroundCropWindow(LayeredWindow owner, UiThemePalette theme, SharedPanelBackgroundLayout layout, bool shared,
        BackgroundCrops crops, Func<float, float, WicBackgroundImage?> getImage, Action<BackgroundCrops> onAccepted, bool sidebarCollapsed)
        : base(owner, 720f, 494f, 360f, 260f)
    {
        _theme = theme;
        _layout = layout;
        _shared = shared;
        _sidebarCollapsed = sidebarCollapsed;
        _draft = crops;
        _getImage = getImage;
        _onAccepted = onAccepted;
        _selected = shared ? BackgroundPanel.Quick : BackgroundPanel.Main;
    }

    internal static BackgroundCropWindow? Open(LayeredWindow owner, UiThemePalette theme, SharedPanelBackgroundLayout layout,
        bool shared, BackgroundCrops crops, Func<float, float, WicBackgroundImage?> getImage, Action<BackgroundCrops> onAccepted, bool sidebarCollapsed = true)
    {
        var window = new BackgroundCropWindow(owner, theme, layout, shared, crops, getImage, onAccepted, sidebarCollapsed);
        var canvas = CanvasBounds(window.WidthDip, window.HeightDip);
        if (getImage(canvas.Width * owner.DpiScale, canvas.Height * owner.DpiScale) == null)
        {
            window.Dispose();
            return null;
        }
        window.ShowEditor();
        return window;
    }

    protected override UiHitMap InputMap => _hit;
    protected override string GetWindowTitle() => L10n.T("Th.BgEditCrop");
    protected override float TitleBarActionsWidth => 88f;

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        Invalidate();
    }

    private static UiRect CanvasBounds(float width, float height) => new(27f, 42f, width - 54f, height - 108f);

    protected override void OnRender(D2dTarget g, float width, float height)
    {
        _hit.Clear();
        DrawEditorChrome(g, _theme, _hit, Close, width, height);
        _canvas = CanvasBounds(width, height);
        var image = _getImage(_canvas.Width * DpiScale, _canvas.Height * DpiScale);
        _imageAvailable = image != null;
        UiPrimitives.DrawGhostIconButton(g, _theme, _hit, Reset, new UiRect(width - 86f, 1f, 38f, 32f),
            UiIcon.Reset, enabled: _imageAvailable, tooltip: L10n.T("Th.BgResetCrop"));
        _geometry = BackgroundCropCanvas.Draw(g, _theme, _hit, _canvas, _layout, _shared, image, _draft, _selected, _sidebarCollapsed);
        DrawEditorButtons(g, _theme, _hit, Ok, Cancel, width, height, enabled: _imageAvailable);
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        var hit = _hit.HitTest(e.X, e.Y);
        string? id = hit?.Id;
        _hit.ActiveId = id;
        var corner = BackgroundCropCanvas.ResizeDirection(id);
        if (BackgroundCropCanvas.TryGetPanel(id, out var panel)) _selected = panel;
        else if (corner == default) return;
        _moved = false;
        _drag = new(new UiPoint(e.X, e.Y), _geometry, CurrentFrame(), corner, _draft);
        SetCursorKind(hit!.Value.Cursor);
        Invalidate();
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        if (_drag.HasValue && leftDown) MoveDrag(xDip, yDip);
        else if (_hit.UpdateHover(xDip, yDip))
        {
            SetCursorKind(_hit.Hovered?.Cursor ?? UiCursorKind.Arrow);
            Invalidate();
        }
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button == UiMouseButton.Right)
        {
            if (!_imageAvailable || _drag.HasValue || !_canvas.Contains(e.X, e.Y)) return;
            if (BackgroundCropCanvas.TryGetPanel(_hit.HitTest(e.X, e.Y)?.Id, out var panel)) _selected = panel;
            if (_draft.For(_selected) is { Scale: not 0f }) ResizeAroundCenter(1f, reset: true);
            Invalidate();
            return;
        }
        if (e.Button != UiMouseButton.Left) return;
        string? pressed = _hit.ActiveId;
        _hit.ActiveId = null;
        if (_drag.HasValue)
        {
            MoveDrag(e.X, e.Y);
            _drag = null;
            Invalidate();
            return;
        }
        if (pressed != null && _hit.HitTest(e.X, e.Y)?.Id == pressed) Activate(pressed);
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (!_imageAvailable || _drag.HasValue || horizontal) return;
        var id = _hit.HitTest(xDip, yDip)?.Id;
        if (BackgroundCropCanvas.TryGetPanel(id, out var panel)) _selected = panel;
        else if (BackgroundCropCanvas.ResizeDirection(id) == default) return;
        ZoomBy(delta);
    }

    protected override void OnCaptureLost()
    {
        CancelDrag();
        _hit.ActiveId = null;
        Invalidate();
    }

    protected override bool ActivateFocused(UiHitItem item, UiPointerEventArgs e) => Activate(item.Id);

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x1B)
        {
            if (!CancelDrag()) CloseWindow();
            return true;
        }
        if (vk == 0x0D && !_hit.ShowFocus) return Activate(Ok);
        bool zoomIn = vk is 0x6B or 0xBB;
        bool zoomOut = vk is 0x6D or 0xBD;
        if (!_imageAvailable || _drag.HasValue || ((vk is < 37 or > 40) && !zoomIn && !zoomOut)) return false;
        if (_hit.ShowFocus && _hit.TryGetFocus(out var focus, out _))
        {
            if (!BackgroundCropCanvas.TryGetPanel(focus.Id, out var panel)) return false;
            _selected = panel;
        }
        if (zoomIn || zoomOut)
        {
            ZoomBy(zoomIn ? 1f : -1f);
            return true;
        }
        var frame = CurrentFrame();
        float step = 4f / _geometry.Scale;
        var moved = vk switch
        {
            37 => frame.Offset(-step, 0f),
            38 => frame.Offset(0f, -step),
            39 => frame.Offset(step, 0f),
            _ => frame.Offset(0f, step),
        };
        float scale = _draft.For(_selected)?.GetScale() ?? 1f;
        var next = BackgroundPainter.CropPosition(_geometry.Source, moved, scale);
        if (next != BackgroundPainter.CropPosition(_geometry.Source, frame, scale)) _draft = _draft.With(_selected, next);
        Invalidate();
        return true;
    }

    private bool Activate(string id)
    {
        switch (id)
        {
            case Ok:
                if (!_imageAvailable || _finished) return false;
                _finished = true;
                CloseWindow();
                _onAccepted(_draft);
                return true;
            case Close:
            case Cancel:
                CloseWindow();
                return true;
            case Reset:
                _draft = _shared ? _draft with { Shared = default, Panels = default } : _draft with { Main = default };
                Invalidate();
                return true;
        }
        if (!BackgroundCropCanvas.TryGetPanel(id, out var panel)) return false;
        _selected = panel;
        Invalidate();
        return true;
    }

    private UiRect CurrentFrame() => BackgroundPainter.Crop(_geometry.Source, _layout.GetPanel(_selected), _draft.For(_selected));

    private void ZoomBy(float steps)
    {
        var panel = _layout.GetPanel(_selected);
        float scale = CurrentFrame().Width / panel.Width;
        ResizeAroundCenter(scale * MathF.Pow(1.12f, -steps));
        Invalidate();
    }

    private void ResizeAroundCenter(float scale, bool reset = false)
    {
        var panel = _layout.GetPanel(_selected);
        var frame = CurrentFrame();
        var source = _geometry.Source;
        float fitted = BackgroundPainter.FitCropScale(source, panel, scale);
        if (!reset && MathF.Abs(fitted - frame.Width / panel.Width) < .0001f) return;
        float width = fitted * panel.Width, height = fitted * panel.Height;
        var crop = new UiRect(frame.CenterX - width / 2f, frame.CenterY - height / 2f, width, height);
        _draft = _draft.With(_selected, BackgroundPainter.CropPosition(source, crop, fitted));
    }

    private void MoveDrag(float x, float y)
    {
        if (_drag is not { } drag || !CanvasViewport.TryDrag(x, y, drag.Start, ref _moved, out var delta)) return;
        var source = drag.Geometry.Source;
        var frame = drag.Frame;
        float scale = drag.Before.For(_selected)?.GetScale() ?? 1f;
        float dx = delta.X / drag.Geometry.Scale, dy = delta.Y / drag.Geometry.Scale;
        var moved = frame.Offset(dx, dy);
        if (drag.Corner != default)
            moved = ResizeFromCorner(source, frame, _layout.GetPanel(_selected), drag.Corner, dx, dy, out scale);
        var next = BackgroundPainter.CropPosition(source, moved, scale);
        var original = BackgroundPainter.CropPosition(source, frame, scale);
        var draft = next == original && moved.Width == frame.Width && moved.Height == frame.Height
            ? drag.Before : drag.Before.With(_selected, next);
        if (_draft == draft) return;
        _draft = draft;
        Invalidate();
    }

    private bool CancelDrag()
    {
        if (_drag is not { } drag) return false;
        _draft = drag.Before;
        _drag = null;
        _hit.ActiveId = null;
        Invalidate();
        return true;
    }

    private static UiRect ResizeFromCorner(UiRect source, UiRect frame, UiRect panel, UiPoint corner,
        float dx, float dy, out float scale)
    {
        float anchorX = corner.X > 0f ? frame.X : frame.Right;
        float anchorY = corner.Y > 0f ? frame.Y : frame.Bottom;
        float maxWidth = corner.X > 0f ? source.Right - anchorX : anchorX - source.X;
        float maxHeight = corner.Y > 0f ? source.Bottom - anchorY : anchorY - source.Y;
        float maxScale = MathF.Min(maxWidth / panel.Width, maxHeight / panel.Height);
        // Project the pointer movement onto the crop diagonal to keep its aspect ratio.
        float startScale = frame.Width / panel.Width;
        float change = (corner.X * dx * panel.Width + corner.Y * dy * panel.Height) /
            (panel.Width * panel.Width + panel.Height * panel.Height);
        scale = MathF.Min(BackgroundPainter.FitCropScale(source, panel, startScale + change), MathF.Max(maxScale, startScale));
        if (MathF.Abs(scale - startScale) < .0001f) return frame;
        float width = panel.Width * scale, height = panel.Height * scale;
        return new UiRect(corner.X > 0f ? anchorX : anchorX - width, corner.Y > 0f ? anchorY : anchorY - height, width, height);
    }
}
