using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter
{
    private void Atom(UiElement n, UiRect r, string value, UiColor fg, bool selected, bool focused)
    {
        var d = n.Data;
        var ink = Color(n.Style.Str("accent"), t.Accent);
        float min = d.Num("min", 0, -10000, 10000), max = d.Num("max", 100, -10000, 10000);
        float ratio = Math.Clamp((UiData.Number(value) - min) / Math.Max(.001f, max - min), 0, 1);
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
                if (!slider) ratio = Math.Max(0, PluginUi.Analysis(n.AudioSource)?.Level ?? 0);
                var bar = slider ? vertical ? new(r.CenterX - 2, inner.Y, 4, inner.Height) : new(inner.X, r.CenterY - 2, inner.Width, 4) : inner;
                g.FillRoundedRect(bar, 2, t.SliderBg);
                var fill = vertical ? bar with { Y = bar.Bottom - bar.Height * ratio, Height = bar.Height * ratio } : bar with { Width = bar.Width * ratio };
                if (!fill.IsEmpty) g.FillRoundedRect(fill, 2, ink);
                if (slider) g.FillEllipse(vertical ? bar.CenterX : fill.Right, vertical ? fill.Y : bar.CenterY, 5, 5, ink);
                break;
            case "spectrum":
                ReadOnlySpan<float> bins = PluginUi.Analysis(n.AudioSource)?.Bins;
                for (int i = 0; i < bins.Length; i++)
                {
                    float width = inner.Width / bins.Length, height = inner.Height * MathF.Sqrt(bins[i]);
                    g.FillRect(new(inner.X + i * width, inner.Bottom - height, Math.Max(1, width - 2), Math.Max(1, height)), ink);
                }
                break;
            case "curve":
                DrawCurve(g, r, PluginInput.Curve(value), ink, handles: true);
                break;
            case "knob":
                float rad = Math.Min(inner.Width, inner.Height) / 2, angle = (ratio * 1.5f - .75f) * MathF.PI;
                g.FillEllipse(r.CenterX, r.CenterY, rad, rad, t.Border);
                g.DrawLine(r.CenterX, r.CenterY, r.CenterX + MathF.Sin(angle) * rad, r.CenterY - MathF.Cos(angle) * rad, ink, 3);
                break;
            case "segmented":
                if (d.Get("options") is { ValueKind: JsonValueKind.Array } options && options.GetArrayLength() is > 0 and <= 32)
                {
                    float width = r.Width / options.GetArrayLength();
                    int active = Array.FindIndex(n.Segments!, s => s.Label == value);
                    float at = n.MotionFor(context).Position(active, input.Duration(n), input);
                    if (active >= 0) g.FillRoundedRect(new(r.X + Math.Max(0, at) * width, r.Y, width, r.Height), UiMetrics.ControlRadius(6), t.NavSelected);
                    for (int i = 0; i < options.GetArrayLength(); i++)
                    {
                        var cell = new UiRect(r.X + i * width, r.Y, width, r.Height);
                        string option = options[i].ToString();
                        g.DrawText(option, cell, fg, 12, 500, UiTextAlign.Center);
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
                    (int)n.Style.Num("fontWeight", 400, 100, 900), n.Type == "button" ? UiTextAlign.Center : UiTextAlign.Leading,
                    wrap: d.Flag("wrap"), fontFamily: d.Flag("tabular-nums") ? UiMetrics.MonoFontFamily : UiMetrics.FontFamily);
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
        if (pid > 0 && NativeAppIconService.GetAppIcon(pid, null, null, view.IconReady) is { } icon)
            g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, r);
    }
    private void Image(UiElement n, UiRect r)
    {
        if (n.Image is { } icon) { g.DrawBgraBitmap(icon.BgraPixels, icon.BgraPixels, icon.Width, icon.Height, r); return; }
        if (n.Loading || !view.TryLoadImage()) return;
        n.Loading = true;
        _ = Task.Run(() =>
        {
            try
            {
                string path = PluginFiles.Resolve(view.Client.DirectoryPath, n.Data.Str("src"));
                if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return;
                using var file = File.OpenRead(path);
                if (file.Length is < 1 or > 1048576) return;
                var bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                if (UiBitmap.TryDecodePng(bytes, 256, out var bgra, out int w, out int h))
                    view.Client.Host.TryPost(() => { if (!view.Disposed) { n.Image = new(bgra, w, h); view.Invalidate(); } });
            }
            catch (Exception e) { Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Image", e); }
        });
    }
}
