using SonicRoute.Core;

namespace SonicRoute.Native.Ui;

internal static class BackgroundPainter
{
    internal static UiRect Cover(UiRect canvas, float aspect, BackgroundImagePosition position = default)
    {
        float width = MathF.Max(canvas.Width, canvas.Height * aspect);
        float height = MathF.Max(canvas.Height, canvas.Width / aspect);
        position = position.Clamped();
        return new UiRect(canvas.X - (width - canvas.Width) * (position.X + 1f) / 2f,
            canvas.Y - (height - canvas.Height) * (position.Y + 1f) / 2f, width, height);
    }

    // Canvas and panel use one coordinate space. Map that canvas to the local viewport
    // without rounding the crop at panel edges or changing the image's aspect ratio.
    internal static UiRect ImageDestination(UiRect canvas, UiRect panel, UiRect viewport, float aspect,
        BackgroundImagePosition position = default, BackgroundImagePosition? panelPosition = null)
    {
        var image = Cover(canvas, aspect, position);
        return ImageDestination(image, Crop(image, panel, panelPosition), viewport);
    }

    internal static UiRect ImageDestination(UiRect image, UiRect panel, UiRect viewport)
    {
        float sx = viewport.Width / panel.Width, sy = viewport.Height / panel.Height;
        return new UiRect(viewport.X + (image.X - panel.X) * sx, viewport.Y + (image.Y - panel.Y) * sy,
            image.Width * sx, image.Height * sy);
    }

    internal static UiRect Crop(UiRect image, UiRect panel, BackgroundImagePosition? position)
    {
        if (position is not { } custom) return panel;
        custom = custom.Clamped();
        float scale = FitCropScale(image, panel, custom.GetScale());
        float width = panel.Width * scale, height = panel.Height * scale;
        return new UiRect(image.X + MathF.Max(0f, image.Width - width) * (custom.X + 1f) / 2f,
            image.Y + MathF.Max(0f, image.Height - height) * (custom.Y + 1f) / 2f, width, height);
    }

    internal static float FitCropScale(UiRect image, UiRect panel, float scale) =>
        MathF.Min(MathF.Max(BackgroundImagePosition.MinScale, scale),
            MathF.Min(image.Width / panel.Width, image.Height / panel.Height));

    internal static BackgroundImagePosition CropPosition(UiRect image, UiRect crop, float scale) =>
        new(AxisPosition(crop.X - image.X, image.Width - crop.Width),
            AxisPosition(crop.Y - image.Y, image.Height - crop.Height))
        { Scale = BackgroundImagePosition.ToStoredScale(scale) };

    private static float AxisPosition(float offset, float travel) => travel > 0.01f
        ? Math.Clamp(2f * offset / travel - 1f, -1f, 1f) : 0f;

    internal static void PaintWindow(D2dTarget g, UiThemePalette theme, WicBackgroundImage? image,
        UiRect viewport, UiRect imageDestination, float radius, bool alreadyClipped, bool acrylic)
    {
        bool drewImage = Paint(g, theme, image, viewport, imageDestination, radius, alreadyClipped, acrylic);
        g.SetBackdrop(acrylic, theme, drewImage);
    }

    // Only report a successfully painted image. A miniature preview must not
    // override the containing window's material.
    internal static bool Paint(D2dTarget g, UiThemePalette theme, WicBackgroundImage? image,
        UiRect viewport, UiRect imageDestination, float radius, bool alreadyClipped = false, bool acrylic = false)
    {
        if (viewport.IsEmpty) return false;
        if (image == null || theme.OpacityPercent == 0)
        {
            // A zero-alpha pixel in a layered HWND passes mouse input to the window
            // underneath. Keep just the interior interactive even at 0% opacity.
            var tint = acrylic ? theme.AcrylicTint : theme.WindowBgAlpha;
            if (alreadyClipped) radius = 0f;
            g.FillRoundedRect(viewport, radius, tint.A == 0 ? tint.WithAlpha(1) : tint);
            return false;
        }

        float opacity = theme.OpacityPercent / 100f;
        if (acrylic)
        {
            // Keep the original WIC bitmap sharp above the glass. Apply opacity once
            // to the image and its base, including at rounded edges and PNG holes.
            opacity = MathF.Max(1f / 255f, opacity * opacity);
        }
        // Compose image-over-opaque-theme first. Apply the configured alpha to that group,
        // so an image pixel of alpha a contributes a * opacity, including through rounded edges.
        nint mask = radius > 0 && !alreadyClipped ? g.PushRoundedLayer(viewport, radius, opacity, allocateLayer: true) : 0;
        bool blend = mask == 0 && opacity < 1f;
        if (blend) g.PushOpacityLayer(viewport, opacity);
        g.PushClip(viewport);
        g.FillRect(viewport, theme.WindowBg);
        bool drew = g.DrawBackgroundImage(image, imageDestination, viewport);
        g.PopClip();
        if (blend) g.PopOpacityLayer();
        if (mask != 0) g.PopRoundedLayer(mask);
        return drew;
    }

    // A lighter fill preserves image detail in large cards while leaving individual
    // interactive controls on their normal surfaces.
    internal static UiColor CardSurface(D2dTarget g, UiColor color) =>
        g.HasCustomBackdrop ? color.WithAlphaFraction(.68f) : color;
}
