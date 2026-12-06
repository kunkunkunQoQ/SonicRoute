namespace SonicRoute.Native.Ui;

internal static class CanvasViewport
{
    internal static UiRect WorldToScreen(UiRect rect, float originX, float originY, float zoom) =>
        new(originX + rect.X * zoom, originY + rect.Y * zoom, rect.Width * zoom, rect.Height * zoom);

    internal static bool TryDrag(float x, float y, UiPoint start, ref bool moved, out UiPoint delta)
    {
        delta = new(x - start.X, y - start.Y);
        moved |= MathF.Abs(delta.X) >= 3f || MathF.Abs(delta.Y) >= 3f;
        return moved;
    }

    internal static void DrawDotGrid(D2dTarget g, UiThemePalette t, UiRect clip, float zoom = 1f, float panX = 0f, float panY = 0f)
    {
        float worldStep = zoom < 0.72f ? 48f : 24f;
        float step = worldStep * zoom;
        if (step < 10f) return;

        UiColor dotColor = t.Border.WithAlphaFraction(t.IsDark ? 0.55f : 0.75f);
        float startX = clip.X + ((panX % step) + step) % step;
        float startY = clip.Y + ((panY % step) + step) % step;
        float dotSize = zoom >= 0.85f ? 1.5f : 1.25f;
        for (float y = startY; y < clip.Bottom; y += step)
        {
            for (float x = startX; x < clip.Right; x += step)
                g.FillRect(new UiRect(x, y, dotSize, dotSize), dotColor);
        }
    }
}
