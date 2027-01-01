using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal static class CanvasWirePainter
{
    internal static void Draw(D2dTarget g, UiThemePalette t, UiHitMap hit, List<CanvasWire> wires,
        List<UiRect> obstacles, CanvasWireGeometryCache cache, string? hoveredKey, LayeredWindow owner, UiRect clip)
    {
        int count = wires.Count;
        Span<nint> geometries = count <= 64 ? stackalloc nint[count] : new nint[count];
        cache.UpdateFrame(obstacles, wires, geometries);
        for (int i = 0; i < count; i++)
        {
            var wire = wires[i];
            bool hot = hoveredKey == wire.Key;
            float alpha = wire.Pending ? 0.48f : wire.Unavailable ? 0.36f : hot ? 1f : 0.88f;
            float width = (wire.Kind == CanvasWireKind.NativeOutput ? 2.4f : 2.15f) + (hot ? 0.8f : 0f);
            UiColor col = wire.Color.WithAlphaFraction(alpha);

            g.DrawGeometry(geometries[i], col, width, wire.Dashed);
            CanvasWireGeometryCache.DrawWireChevron(g, wire, col, strokeWidth: hot ? 2.2f : 1.85f);

            if (PluginUi.Active && PluginUi.Shared("canvas.wire.badge").Any())
            {
                var point = CanvasWireGeometryCache.GetWireMidpoint(wire);
                PluginPainter.Shared(owner, g, t, new(point.X - 32, point.Y - 28, 64, 20), "canvas.wire.badge", wire.Key, clip);
            }
            if (wire.Diagnostic != AudioDiagnosticFlags.None)
            {
                var mid = CanvasWireGeometryCache.GetWireMidpoint(wire);
                DrawDiagnosticPill(g, t, hit, "canvas.wire.diag:" + wire.Key, mid, wire.Diagnostic, wire.DiagnosticTooltip);
            }
        }
    }

    internal static UiColor DiagnosticTone(UiThemePalette t, AudioDiagnosticFlags flags) =>
        AudioDiagnostics.IsErrorSeverity(flags)
            ? t.Fail
            : (t.IsDark ? UiColor.FromRgb(0xF5, 0xB8, 0x41) : UiColor.FromRgb(0xD9, 0x77, 0x06));

    private static void DrawDiagnosticPill(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiPoint center, AudioDiagnosticFlags flags, string? tooltip)
    {
        string label = AudioDiagnostics.FormatShortBadge(flags);
        if (string.IsNullOrEmpty(label)) return;
        float textW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, 9.5f, 600, 96f, 16f, false).Width);
        float pillW = MathF.Min(78f, MathF.Max(34f, textW + 18f));
        const float pillH = 18f;
        var rect = new UiRect(center.X - pillW * 0.5f, center.Y - pillH * 0.5f, pillW, pillH);
        var tone = DiagnosticTone(t, flags);
        hit.Add(id, rect, UiCursorKind.Arrow, tooltip);
        g.FillRoundedRect(rect, 9f, t.SurfaceBg);
        g.FillRoundedRect(rect, 9f, tone.WithAlpha(t.IsDark ? (byte)42 : (byte)28));
        g.DrawRoundedRect(rect, 9f, tone.WithAlpha(200), 1f);
        g.FillEllipse(rect.X + 7f, rect.CenterY, 2.6f, 2.6f, tone);
        g.DrawText(label, new UiRect(rect.X + 12f, rect.Y, rect.Width - 15f, rect.Height), tone, 9.5f, 600,
            UiTextAlign.Center, UiVertAlign.Center);
    }
}
