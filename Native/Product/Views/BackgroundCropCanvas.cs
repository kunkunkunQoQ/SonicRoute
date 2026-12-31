using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal enum BackgroundPanel { Main, Quick, Extra, Device }

internal readonly record struct BackgroundCrops(BackgroundImagePosition Main, BackgroundImagePosition Shared,
    BackgroundPanelPositions Panels)
{
    internal static BackgroundCrops From(AppConfig config) =>
        new(config.MainBackgroundPosition, config.SharedBackgroundPosition, config.SharedBackgroundPanelPositions);

    internal BackgroundImagePosition? For(BackgroundPanel panel) => panel switch
    {
        BackgroundPanel.Quick => Panels.Quick,
        BackgroundPanel.Extra => Panels.Extra,
        BackgroundPanel.Device => Panels.Device,
        _ => Main,
    };

    internal BackgroundCrops With(BackgroundPanel panel, BackgroundImagePosition position) => panel switch
    {
        BackgroundPanel.Quick => this with { Panels = Panels with { Quick = position } },
        BackgroundPanel.Extra => this with { Panels = Panels with { Extra = position } },
        BackgroundPanel.Device => this with { Panels = Panels with { Device = position } },
        _ => this with { Main = position },
    };
}

internal readonly record struct BackgroundCropGeometry(UiRect Source, float Scale);

internal static class BackgroundCropCanvas
{
    private static readonly string[] FrameIds = ["crop.main", "crop.quick", "crop.extra", "crop.device"];
    private static readonly string[] LabelKeys = ["Th.PreviewMain", "Qp.Panel", "Th.BgExtraFrame", "Th.BgDeviceFrame"];
    private static readonly (string Id, UiPoint Direction)[] Corners =
    [
        ("crop.nw", new(-1f, -1f)), ("crop.ne", new(1f, -1f)),
        ("crop.sw", new(-1f, 1f)), ("crop.se", new(1f, 1f)),
    ];

    internal static bool TryGetPanel(string? id, out BackgroundPanel panel)
    {
        int index = Array.IndexOf(FrameIds, id);
        panel = (BackgroundPanel)index;
        return index >= 0;
    }

    internal static UiPoint ResizeDirection(string? id)
    {
        foreach (var corner in Corners)
            if (corner.Id == id) return corner.Direction;
        return default;
    }

    internal static BackgroundCropGeometry Draw(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect bounds,
        SharedPanelBackgroundLayout layout, bool shared, WicBackgroundImage? image, BackgroundCrops crops,
        BackgroundPanel? editPanel = null, bool sidebarCollapsed = true)
    {
        if (bounds.IsEmpty) return default;
        bool floating = g.Surfaces != null && image == null && !editPanel.HasValue;
        g.FillRoundedRect(bounds, 8f, floating ? t.Field(g) : t.WindowBg);
        g.DrawRoundedRect(bounds, 8f, floating ? t.Edge(g) : t.Border);
        var clip = bounds.Deflate(1f);
        g.PushClip(clip);
        hit.PushClip(clip);
        CanvasViewport.DrawDotGrid(g, t, clip.Deflate(4f));

        var area = clip.Deflate(8f);
        bool editing = editPanel.HasValue && image != null;
        var source = image == null ? default : BackgroundPainter.Cover(layout.Canvas, image.AspectRatio,
            shared ? crops.Shared : default);
        var reference = editing ? source : layout.Panels;
        var target = FitPreview(area, reference.Width, reference.Height);
        float scale = target.Width / reference.Width;
        float x = target.X - reference.X * scale;
        float y = target.Y - reference.Y * scale;
        if (editing)
        {
            DrawPreviewUnderlay(g, t, target, 0f);
            g.DrawBackgroundImage(image!, target, target);
            g.DrawRect(target, t.Border);
        }

        ReadOnlySpan<BackgroundPanel> panels = shared
            ? [BackgroundPanel.Device, BackgroundPanel.Quick, BackgroundPanel.Extra] : [BackgroundPanel.Main];
        Span<UiRect> frames = stackalloc UiRect[FrameIds.Length];
        frames.Clear();
        var selectedCrop = default(UiRect);
        foreach (var panel in panels)
        {
            var real = layout.GetPanel(panel);
            if (real.IsEmpty) continue;
            var crop = image == null ? real : BackgroundPainter.Crop(source, real, crops.For(panel));
            int index = (int)panel;
            frames[index] = CanvasViewport.WorldToScreen(editing ? crop : real, x, y, scale);
            if (panel == editPanel) selectedCrop = crop;
            else DrawPanel(panel, frames[index], crop);
        }
        if (editPanel is { } selected) DrawPanel(selected, frames[(int)selected], selectedCrop);
        if (editing && editPanel is { } activePanel)
        {
            DrawEditorLabels(g, t, hit, area, panels, frames, activePanel);
            DrawResizeHandles(g, t, hit, frames[(int)activePanel]);
        }
        hit.PopClip();
        g.PopClip();
        return new(source, scale);

        void DrawPanel(BackgroundPanel panel, UiRect frame, UiRect crop)
        {
            if (frame.IsEmpty) return;
            const float radius = 4f;
            bool active = panel == editPanel;
            // At 0% keep the source drawn above visible inside the selected crop.
            if (!editing || (active && t.OpacityPercent > 0))
            {
                if (!floating && t.OpacityPercent < 100) DrawPreviewUnderlay(g, t, frame, radius);
                var destination = image == null ? default : BackgroundPainter.ImageDestination(source, crop, frame);
                BackgroundPainter.Paint(g, t, image, frame, destination, radius, acrylic: t.Acrylic);
            }
            if (panel == BackgroundPanel.Main) ThemePageView.DrawMainPreviewControls(g, t, frame, sidebarCollapsed);

            string id = FrameIds[(int)panel];
            if (editing)
            {
                hit.Add(id, frame, UiCursorKind.Hand, L10n.T(LabelKeys[(int)panel]) + "\n" + L10n.T("Th.BgDragFrame"));
                g.DrawRoundedRect(frame.Deflate(1.2f), radius, t.TextPrimary.WithAlphaFraction(.75f), 2.5f);
            }
            g.DrawRoundedRect(frame.Deflate(1.2f), radius, editing ? t.Accent : floating ? t.Edge(g) : t.Border,
                editing && (active || hit.IsHover(id)) ? 2f : 1f);
        }
    }

    private static void DrawResizeHandles(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect frame)
    {
        if (frame.IsEmpty) return;
        float halfHitHeight = MathF.Min(7f, frame.Height * .4f);
        float halfHitWidth = MathF.Min(7f, frame.Width * .4f);
        float radius = MathF.Min(3.5f, MathF.Min(halfHitHeight, halfHitWidth));
        string tooltip = L10n.T("Th.BgDragFrame");
        foreach (var (id, direction) in Corners)
        {
            float x = direction.X < 0f ? frame.X : frame.Right;
            float y = direction.Y < 0f ? frame.Y : frame.Bottom;
            var marker = new UiRect(x - radius, y - radius, 2f * radius, 2f * radius);
            g.FillRoundedRect(marker, 1.5f, hit.IsHoverOrActive(id) ? t.Accent : t.SurfaceBg);
            g.DrawRoundedRect(marker, 1.5f, t.TextPrimary.WithAlphaFraction(.75f));
            hit.Add(id, new UiRect(x - halfHitWidth, y - halfHitHeight, 2f * halfHitWidth, 2f * halfHitHeight),
                direction.X == direction.Y ? UiCursorKind.SizeNWSE : UiCursorKind.SizeNESW, tooltip);
        }
    }

    private static void DrawEditorLabels(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect area,
        ReadOnlySpan<BackgroundPanel> panels, ReadOnlySpan<UiRect> frames, BackgroundPanel? active)
    {
        const float fontSize = 10.5f;
        const float badgeHeight = 18f;
        Span<UiRect> placed = stackalloc UiRect[FrameIds.Length];
        int count = 0;
        foreach (var panel in panels)
        {
            int index = (int)panel;
            var frame = frames[index];
            if (frame.IsEmpty) continue;
            string label = L10n.T(LabelKeys[index]);
            float textWidth = g.Shared.MeasureText(label, UiMetrics.FontFamily, fontSize, 600,
                area.Width, badgeHeight, false).Width;
            float width = MathF.Min(area.Width, MathF.Ceiling(textWidth) + 12f);
            var preferred = new UiRect(Math.Clamp(frame.X + 4f, area.X, area.X + (area.Width - width)),
                Math.Clamp(frame.Y + 4f, area.Y, area.Y + (area.Height - badgeHeight)), width, badgeHeight);
            var badge = PlaceLabel(preferred, area, placed[..count]);
            placed[count++] = badge;
            if (!frame.Contains(badge.CenterX, badge.CenterY))
            {
                g.DrawLine(Math.Clamp(badge.CenterX, frame.X, frame.Right), Math.Clamp(badge.CenterY, frame.Y, frame.Bottom),
                    badge.CenterX, badge.CenterY, t.Accent, 1f);
            }
            string id = FrameIds[index];
            g.FillRoundedRect(badge, 4f, t.SurfaceBg);
            g.DrawRoundedRect(badge, 4f, panel == active || hit.IsHover(id) ? t.Accent : t.Border);
            g.DrawText(label, badge.Deflate(6f, 0f), t.TextPrimary, fontSize, 600, UiTextAlign.Leading, UiVertAlign.Center);
            hit.Add(id, badge, UiCursorKind.Hand, label + "\n" + L10n.T("Th.BgDragFrame"));
            hit.Describe(id, label);
        }
    }

    private static UiRect PlaceLabel(UiRect preferred, UiRect area, ReadOnlySpan<UiRect> placed)
    {
        if (!Overlaps(preferred, placed)) return preferred;
        var best = preferred;
        float bestDistance = float.PositiveInfinity;
        foreach (var previous in placed)
        {
            ReadOnlySpan<float> candidates = [previous.Y - preferred.Height - 3f, previous.Bottom + 3f];
            foreach (float y in candidates)
            {
                var option = preferred with { Y = y };
                float distance = MathF.Abs(y - preferred.Y);
                if (y < area.Y || option.Bottom > area.Bottom || distance >= bestDistance || Overlaps(option, placed)) continue;
                best = option;
                bestDistance = distance;
            }
        }
        return best;
    }

    private static bool Overlaps(UiRect rect, ReadOnlySpan<UiRect> placed)
    {
        foreach (var other in placed)
            if (!UiHitMap.Intersect(rect, other).IsEmpty) return true;
        return false;
    }

    private static UiRect FitPreview(UiRect bounds, float width, float height)
    {
        float scale = MathF.Min(bounds.Width / width, bounds.Height / height);
        return new UiRect(bounds.CenterX - width * scale / 2f, bounds.CenterY - height * scale / 2f, width * scale, height * scale);
    }

    private static void DrawPreviewUnderlay(D2dTarget g, UiThemePalette t, UiRect bounds, float radius)
    {
        nint mask = radius > 0f ? g.PushRoundedLayer(bounds, radius, allocateLayer: true) : 0;
        if (t.Acrylic)
        {
            // The miniature sits inside the window. Use a smooth underlay instead of
            // sharp transparency checks, without a second backdrop or desktop capture.
            g.FillLinearGradientRect(bounds, 0, UiColor.Blend(t.WindowBg, t.Accent, .5),
                UiColor.Blend(t.WindowBg, t.TextPrimary, .22), horizontal: true);
            if (mask != 0) g.PopRoundedLayer(mask);
            return;
        }
        g.FillRect(bounds, t.WindowBg);
        const float tile = 7f;
        var checker = UiColor.Blend(t.WindowBg, t.TextPrimary, .14);
        for (int row = 0; row * tile < bounds.Height; row++)
        {
            for (float x = (row & 1) * tile; x < bounds.Width; x += tile * 2)
                g.FillRect(new UiRect(bounds.X + x, bounds.Y + row * tile, MathF.Min(tile, bounds.Width - x),
                    MathF.Min(tile, bounds.Height - row * tile)), checker);
        }
        if (mask != 0) g.PopRoundedLayer(mask);
    }
}
