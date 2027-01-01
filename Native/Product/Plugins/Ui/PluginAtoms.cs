using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter
{
    private void Atom(UiElement n, UiRect r, string value, UiColor fg, bool selected, bool focused)
    {
        var d = n.Data;
        var ink = Color(n.Style.Str("accent"), t.Accent);
        var (min, max, _, log) = PluginInput.SliderRange(d);
        float ratio = PluginInput.ValueToRatio(UiData.Number(value, min), min, max, log);
        if (n.Type is "knob" or "slider")
            ratio = n.MotionFor(context).Position(ratio, input.Press?.Element == n ? 0 : input.Duration(n), input);
        var inner = r.Deflate(Math.Min(6, r.Width / 4), Math.Min(3, r.Height / 4));
        switch (n.Type)
        {
            case "divider": g.FillRect(r, Color(n.Style.Str("color"), t.Border)); break;
            case "toggle":
                var track = new UiRect(r.Right - 38, r.CenterY - 9, 32, 18);
                float position = n.MotionFor(context).Position(selected ? 1 : 0, input.Duration(n), input);
                g.FillRoundedRect(track, 9, UiColor.Blend(t.Border, ink, position));
                g.FillEllipse(track.X + 9 + 14 * position, track.CenterY, 6, 6, t.SurfaceBg);
                g.DrawText(n.Text, r.Deflate(8, 0, 42, 0), fg, 12);
                break;
            case "slider":
            case "meter":
                bool slider = n.Type == "slider", vertical = d.Flag("vertical");
                if (!slider && d.Flag("stereo"))
                {
                    var trackInfo = PluginUi.Analysis(n.AudioSource);
                    float lvlL = Math.Max(0, trackInfo?.LevelL ?? 0);
                    float lvlR = Math.Max(0, trackInfo?.LevelR ?? 0);
                    if (vertical)
                    {
                        float bw = Math.Max(1, (inner.Width - 2) * 0.5f);
                        var leftBar = new UiRect(inner.X, inner.Y, bw, inner.Height);
                        var rightBar = new UiRect(inner.X + bw + 2, inner.Y, bw, inner.Height);
                        g.FillRoundedRect(leftBar, 2, t.SliderBg);
                        g.FillRoundedRect(rightBar, 2, t.SliderBg);
                        if (lvlL > 0) g.FillRoundedRect(leftBar with { Y = leftBar.Bottom - leftBar.Height * lvlL, Height = leftBar.Height * lvlL }, 2, ink);
                        if (lvlR > 0) g.FillRoundedRect(rightBar with { Y = rightBar.Bottom - rightBar.Height * lvlR, Height = rightBar.Height * lvlR }, 2, ink);
                    }
                    else
                    {
                        float bh = Math.Max(1, (inner.Height - 2) * 0.5f);
                        var topBar = new UiRect(inner.X, inner.Y, inner.Width, bh);
                        var botBar = new UiRect(inner.X, inner.Y + bh + 2, inner.Width, bh);
                        g.FillRoundedRect(topBar, 2, t.SliderBg);
                        g.FillRoundedRect(botBar, 2, t.SliderBg);
                        if (lvlL > 0) g.FillRoundedRect(topBar with { Width = topBar.Width * lvlL }, 2, ink);
                        if (lvlR > 0) g.FillRoundedRect(botBar with { Width = botBar.Width * lvlR }, 2, ink);
                    }
                    break;
                }
                if (!slider) ratio = Math.Max(0, PluginUi.Analysis(n.AudioSource)?.Level ?? 0);
                var bar = slider ? vertical ? new(r.CenterX - 2, inner.Y, 4, inner.Height) : new(inner.X, r.CenterY - 2, inner.Width, 4) : inner;
                g.FillRoundedRect(bar, 2, t.SliderBg);
                var fill = vertical ? bar with { Y = bar.Bottom - bar.Height * ratio, Height = bar.Height * ratio } : bar with { Width = bar.Width * ratio };
                if (!fill.IsEmpty) g.FillRoundedRect(fill, 2, ink);
                if (slider) g.FillEllipse(vertical ? bar.CenterX : fill.Right, vertical ? fill.Y : bar.CenterY, 5, 5, ink);
                break;
            case "range_slider":
            {
                var (lo, hi) = PluginInput.ParseRange(value, min, max);
                float r0 = PluginInput.ValueToRatio(lo, min, max, log), r1 = PluginInput.ValueToRatio(hi, min, max, log);
                var trackR = new UiRect(r.X + 10, r.CenterY - 2, Math.Max(1, r.Width - 20), 4);
                g.FillRoundedRect(trackR, 2, t.SliderBg);
                float x0 = trackR.X + trackR.Width * r0, x1 = trackR.X + trackR.Width * r1;
                if (x1 > x0) g.FillRoundedRect(new(x0, trackR.Y, x1 - x0, trackR.Height), 2, ink);
                g.FillEllipse(x0, trackR.CenterY, 6, 6, t.SurfaceBg);
                g.DrawEllipse(x0, trackR.CenterY, 6, 6, ink, 2);
                g.FillEllipse(x1, trackR.CenterY, 6, 6, t.SurfaceBg);
                g.DrawEllipse(x1, trackR.CenterY, 6, 6, ink, 2);
                break;
            }
            case "spectrum":
                ReadOnlySpan<float> bins = PluginUi.Analysis(n.AudioSource)?.Bins;
                for (int i = 0; i < bins.Length; i++)
                {
                    float width = inner.Width / bins.Length, height = inner.Height * MathF.Sqrt(bins[i]);
                    g.FillRect(new(inner.X + i * width, inner.Bottom - height, Math.Max(width * .75f, width - 2), Math.Max(1, height)), ink);
                }
                break;
            case "chart":
                DrawCurve(g, inner, PluginInput.Curve(value), ink, handles: false);
                break;
            case "timeline":
                g.FillRoundedRect(new(inner.X, inner.CenterY - 2, inner.Width, 4), 2, t.SliderBg);
                float elapsed = ratio * inner.Width;
                if (elapsed > 0) g.FillRoundedRect(new(inner.X, inner.CenterY - 2, elapsed, 4), 2, ink);
                for (int i = 0; i <= 10; i++)
                    g.FillRect(new(inner.X + inner.Width * i / 10, inner.CenterY + 4, 1, i % 5 == 0 ? 5 : 3), t.Border);
                g.FillEllipse(inner.X + elapsed, inner.CenterY, 5, 5, ink);
                break;
            case "equalizer":
            {
                var bands = PluginInput.Curve(value);
                float step = inner.Width / bands.Length;
                for (int i = 0; i < bands.Length; i++)
                {
                    float x = inner.X + (i + .5f) * step, y = inner.Bottom - bands[i] * inner.Height;
                    g.FillRect(new(x - 1, inner.Y, 2, inner.Height), t.SliderBg);
                    g.FillRect(new(x - 1, y, 2, inner.Bottom - y), ink);
                    float radius = Math.Min(5, step * .38f);
                    g.FillEllipse(x, y, radius, radius, ink);
                }
                break;
            }
            case "curve":
                DrawCurve(g, r, PluginInput.Curve(value), ink, handles: true);
                break;
            case "knob":
                float rad = Math.Min(inner.Width, inner.Height) / 2, angle = (ratio * 1.5f - .75f) * MathF.PI;
                g.FillEllipse(r.CenterX, r.CenterY, rad, rad, t.Border);
                g.DrawLine(r.CenterX, r.CenterY, r.CenterX + MathF.Sin(angle) * rad, r.CenterY - MathF.Cos(angle) * rad, ink, 3);
                break;
            case "segmented":
                var segs = n.ResolveSegments(view.Tree);
                if (segs is { Length: > 0 and <= 512 })
                {
                    float width = r.Width / segs.Length;
                    int active = Array.FindIndex(segs, s => s.Label == value);
                    float at = n.MotionFor(context).Position(active, input.Duration(n), input);
                    if (active >= 0) g.FillRoundedRect(new(r.X + Math.Max(0, at) * width, r.Y, width, r.Height), UiMetrics.ControlRadius(6), t.NavSelected);
                    for (int i = 0; i < segs.Length; i++)
                    {
                        var cell = new UiRect(r.X + i * width, r.Y, width, r.Height);
                        g.DrawText(segs[i].Label, cell, fg, 12, 500, UiTextAlign.Center);
                    }
                }
                break;
            case "icon":
                if (d.Int("pid") > 0) AppIcon(d.Int("pid"), r);
                else if (d.Str("path") is { Length: > 0 } path) Path(path, r, fg, 1.8f);
                else if (Enum.TryParse<UiIcon>(d.Str("icon"), true, out var icon) && Enum.IsDefined(icon)) g.DrawIcon(icon, r, fg);
                break;
            case "image": Image(n, r); break;
            case "text":
            case "button":
            case "select":
            case "text_input":
            case "color_picker":
            case "app_picker":
            case "file_picker":
            case "device_picker":
            case "hotkey_recorder":
                if (n.Type == "color_picker") g.FillRoundedRect(inner, 4, Color(value, ink));
                if (focused && n.Type == "hotkey_recorder") value = "…";
                g.DrawText(value, n.Type == "text" ? r : inner, fg, n.Style.Num("fontSize", 13, 6, 128),
                    (int)n.Style.Num("fontWeight", 400, 100, 900), n.Type == "button" ? UiTextAlign.Center : Align(d), Vertical(d), ellipsis: d.Get("ellipsis").ValueKind != JsonValueKind.False,
                    wrap: d.Flag("multiline") || d.Flag("wrap"), fontFamily: FontFamily(d, n.Style), italic: IsItalic(d, n.Style));
                break;
            default: return;
        }
        _painted = true;
    }
    internal static void DrawCurve(D2dTarget target, UiRect r, ReadOnlySpan<float> points, UiColor ink, bool handles)
    {
        float x = 0, y = 0;
        for (int i = 0; i < points.Length; i++)
        {
            float nx = r.X + i * r.Width / (points.Length - 1), ny = r.Bottom - r.Height * points[i];
            if (i > 0) target.DrawLine(x, y, nx, ny, ink, 2);
            if (handles) target.FillEllipse(nx, ny, 4, 4, ink);
            (x, y) = (nx, ny);
        }
    }
    private void AppIcon(int pid, UiRect r)
    {
        var pluginHost = view.Client.Slot.Host;
        if (PluginDisplay.GetAppIcon(pid, pluginHost.Config, pluginHost.Audio, view.IconReady) is { } icon)
            g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, r);
    }
    private static UiTextAlign Align(JsonElement d) => d.Str("align") switch
    {
        "center" => UiTextAlign.Center, "right" or "end" => UiTextAlign.Trailing, _ => UiTextAlign.Leading
    };
    private static UiVertAlign Vertical(JsonElement d) => d.Str("valign") switch
    {
        "top" => UiVertAlign.Top, "bottom" => UiVertAlign.Bottom, _ => UiVertAlign.Center
    };

    private static string FontFamily(JsonElement d, JsonElement style)
    {
        if (d.Flag("tabular-nums") || style.Flag("tabular-nums")) return UiMetrics.MonoFontFamily;
        string f = style.Str("fontFamily", d.Str("fontFamily"));
        return f.Length is > 0 and <= 64 && !f.Any(char.IsControl) ? f : UiMetrics.FontFamily;
    }
    private static bool IsItalic(JsonElement d, JsonElement style) =>
        d.Flag("italic") || style.Flag("italic") || style.Str("fontStyle") == "italic";

    private void Image(UiElement n, UiRect r, string? fitOverride = null)
    {
        if (n.Image is { } icon) { DrawFittedBitmap(g, icon, r, fitOverride ?? n.Data.Str("fit", n.Style.Str("fit"))); return; }
        if (n.Loading || !view.TryLoadImage()) return;
        int revision = n.Revision;
        n.Loading = true;
        _ = Task.Run(() =>
        {
            NativeAppIconService.IconBitmap? bitmap = null;
            try { bitmap = view.Client.ReadImage(n.Data.Str("src"), 512); }
            catch (Exception e) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Image", e); }
            view.Client.Host.TryPost(() =>
            {
                if (view.Disposed || n.Revision != revision) return;
                if (bitmap != null) { n.Image = bitmap; view.Invalidate(); }
                else { n.Loading = false; view.ReleaseImage(); }
            });
        });
    }

    private static void DrawFittedBitmap(D2dTarget g, NativeAppIconService.IconBitmap icon, UiRect r, string fit)
    {
        if (icon.Width <= 0 || icon.Height <= 0 || r.IsEmpty) return;
        if (fit == "contain")
        {
            float scale = MathF.Min(r.Width / icon.Width, r.Height / icon.Height);
            float w = icon.Width * scale, h = icon.Height * scale;
            var dst = new UiRect(r.X + (r.Width - w) * 0.5f, r.Y + (r.Height - h) * 0.5f, w, h);
            g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, dst);
            return;
        }
        if (fit == "cover")
        {
            float dstAspect = r.Width / r.Height;
            float srcAspect = (float)icon.Width / icon.Height;
            UiRect src = srcAspect > dstAspect
                ? new((icon.Width - icon.Height * dstAspect) * 0.5f, 0, icon.Height * dstAspect, icon.Height)
                : new(0, (icon.Height - icon.Width / dstAspect) * 0.5f, icon.Width, icon.Width / dstAspect);
            g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, r, srcRect: src);
            return;
        }
        g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, r);
    }
}
