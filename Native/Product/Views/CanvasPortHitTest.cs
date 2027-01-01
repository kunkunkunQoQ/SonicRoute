using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

// All sources use the same app card, port geometry, wire layer and hit map.
// Only rows in the currently selected neighborhood are projected.
internal sealed class CardPorts
{
    internal UiRect Rename, More, AddBounds, MasterZone, ForwardZone, MicZone;
    internal UiPoint Add, Native, Mic, Inlet, MicOut;
    internal readonly Dictionary<string, UiPoint> Forwards = new(StringComparer.OrdinalIgnoreCase);
}

internal enum RenderDeviceDropKind { None, Native, ForwardRow, AddOutput }

internal static class CanvasPortHitTest
{
    internal static float GetOuterPortHitReach(float zoom) =>
        Math.Clamp(16f / MathF.Max(0.25f, zoom), AppsCanvasMetrics.PortHitRadius, 26f);

    internal static float GetAppPortHitHalfY(float zoom) =>
        // Keep vertical hit radius <= 16.5 world units so adjacent Native / Forward / '+' ports (34u apart) never overlap
        Math.Clamp(13f / MathF.Max(0.25f, zoom), AppsCanvasMetrics.PortHitRadius, 16.5f);

    internal static RenderDeviceDropKind Render(CardPorts p, UiRect bounds, float zoom, float wx, float wy,
        bool selected, bool fromGroup, bool appTarget, out string? forwardDeviceId)
    {
        forwardDeviceId = null;
        if (!selected) return RenderDeviceDropKind.None;

        float outerX = GetOuterPortHitReach(zoom) + 4f;
        float snapY = GetAppPortHitHalfY(zoom) + 1f;
        bool HitsAppPort(UiPoint p) =>
            wx >= p.X - 16f && wx <= p.X + outerX && MathF.Abs(wy - p.Y) <= snapY;

        // 1. Direct hits on specific App Node right-edge ports take highest priority
        if (p.MicZone.Contains(wx, wy)) return RenderDeviceDropKind.None;
        if (fromGroup)
            return appTarget && (HitsAppPort(p.Native) || p.MasterZone.Contains(wx, wy))
                ? RenderDeviceDropKind.Native : RenderDeviceDropKind.None;
        if (HitsAppPort(p.Native))
            return RenderDeviceDropKind.Native;

        foreach (var pair in p.Forwards)
        {
            if (HitsAppPort(pair.Value))
            {
                forwardDeviceId = pair.Key;
                return RenderDeviceDropKind.ForwardRow;
            }
        }

        if (HitsAppPort(p.Add))
            return RenderDeviceDropKind.AddOutput;

        // 2. Fallback to broad drop zones across the App Node card + right-edge port band
        if (p.MasterZone.Contains(wx, wy))
            return RenderDeviceDropKind.Native;

        if (p.ForwardZone.Contains(wx, wy) || bounds.Contains(wx, wy))
            return RenderDeviceDropKind.AddOutput;

        return RenderDeviceDropKind.None;
    }

    internal static bool Capture(CardPorts p, UiRect bounds, float zoom, float wx, float wy, bool fromGroup, bool ownGroup)
    {
        if (fromGroup && !ownGroup) return false;
        float outerX = GetOuterPortHitReach(zoom) + 4f;
        float snapY = GetAppPortHitHalfY(zoom) + 1f;
        if (wx >= p.Mic.X - 16f && wx <= p.Mic.X + outerX && MathF.Abs(wy - p.Mic.Y) <= snapY)
            return true;
        return p.MicZone.Contains(wx, wy) || !fromGroup &&
            !p.MasterZone.Contains(wx, wy) && !p.ForwardZone.Contains(wx, wy) && bounds.Contains(wx, wy);
    }
}
