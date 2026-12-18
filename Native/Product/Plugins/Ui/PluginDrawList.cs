using System.Numerics;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal static class PluginDrawList
{
    // A retained draw list can follow scalar state without any resubmission.
    internal static float Metric(JsonElement command, string key, PluginUiTree tree,
        float fallback = 0, float min = 0, float max = 4096)
    {
        var expression = command.Get(key);
        if (expression.ValueKind != JsonValueKind.Object)
            return expression.ValueKind == JsonValueKind.Number && expression.TryGetSingle(out float number) && float.IsFinite(number)
                ? Math.Clamp(number, min, max) : fallback;
        if (!tree.State.TryGetValue(expression.Str("$bind"), out var raw)) return fallback;
        float n = UiData.Number(raw, float.NaN);
        return float.IsFinite(n)
            ? Math.Clamp(n * expression.Num("scale", 1, -4096) + expression.Num("offset", 0, -4096), min, max)
            : fallback;
    }

    internal static JsonElement[] Validate(JsonElement array)
    {
        PluginManifest.Check(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() <= PluginCapabilities.CommandLimit);
        var commands = array.EnumerateArray().ToArray();
        var stack = new Stack<string>();
        int points = 0;
        foreach (var cmd in commands)
        {
            string op = cmd.Str("op");
            switch (op)
            {
                case "transform":
                    var m = Numbers(cmd.Get("m"), 6);
                    PluginManifest.Check(m.Length == 6 && m.Take(4).All(x => Math.Abs(x) <= 8) &&
                        Math.Abs(m[0] * m[3] - m[1] * m[2]) > .001f);
                    stack.Push(op);
                    break;
                case "clip": stack.Push(op); break;
                case "pop": PluginManifest.Check(stack.TryPop(out _)); break;
                case "bezier": PluginManifest.Check(Numbers(cmd.Get("p"), 8).Length == 8); break;
                case "polyline":
                    var p = Numbers(cmd.Get("p"), 512);
                    PluginManifest.Check(p.Length >= 4 && p.Length % 2 == 0 && (points += p.Length) <= 2048);
                    break;
                case "hit": PluginManifest.Check(PluginManifest.Identifier(cmd.Str("id"))); break;
                case "rect": case "ellipse": case "gradient": case "text": case "app_icon": case "path": break;
                default: throw new InvalidDataException();
            }
            PluginManifest.Check(stack.Count <= 8);
        }
        PluginManifest.Check(stack.Count == 0);
        return commands;
    }

    internal static float[] Numbers(JsonElement data, int max)
    {
        PluginManifest.Check(data.ValueKind == JsonValueKind.Array && data.GetArrayLength() <= max);
        var result = new float[data.GetArrayLength()];
        for (int i = 0; i < result.Length; i++)
        {
            var number = data[i];
            PluginManifest.Check(number.ValueKind == JsonValueKind.Number && number.TryGetSingle(out result[i]) && Math.Abs(result[i]) <= 16384);
        }
        return result;
    }
}

internal sealed partial class PluginPainter
{
    internal static Matrix3x2 Matrix(D2dMatrix3x2 m) => new(m.M11, m.M12, m.M21, m.M22, m.Dx, m.Dy);
    internal static UiRect Screen(UiRect box, Matrix3x2 m)
    {
        var a = Vector2.Transform(new(box.X, box.Y), m);
        var b = Vector2.Transform(new(box.Right, box.Y), m);
        var c = Vector2.Transform(new(box.X, box.Bottom), m);
        var d = Vector2.Transform(new(box.Right, box.Bottom), m);
        var low = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        var high = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
        return new(low.X, low.Y, high.X - low.X, high.Y - low.Y);
    }

    private bool Canvas(UiElement n, UiRect r, UiRect clip, bool enabled)
    {
        string key = n.Data.Str("canvas", n.Id);
        if (view.SurfaceId == key && view.Surface is { Ready: true } surface) { surface.Draw(g, r); _painted = true; }
        if (!view.Lists.TryGetValue(key, out var commands)) return false;
        var stack = new Stack<(bool Transform, UiRect Clip)>();
        bool region = false;
        void Pop()
        {
            var saved = stack.Pop();
            if (saved.Transform) g.PopTransform(); else g.PopClip();
            clip = saved.Clip;
        }
        g.PushTransform(D2dMatrix3x2.ScaleTranslate(1, r.X, r.Y));
        try
        {
            foreach (var cmd in commands)
            {
                if (--input.Budget < 0) break;
                string op = cmd.Str("op");
                float Metric(string key, float fallback = 0, float min = 0, float max = 4096) =>
                    PluginDrawList.Metric(cmd, key, view.Tree, fallback, min, max);
                var rect = new UiRect(Metric("x", 0, -4096), Metric("y", 0, -4096), Metric("w", r.Width), Metric("h", r.Height));
                var color = Color(cmd.Str("color"), t.Accent);
                float radius = Metric("radius", 0, 0, 256), stroke = Metric("stroke", 0, 0, 64);
                switch (op)
                {
                    case "clip":
                        stack.Push((false, clip));
                        clip = UiData.Intersect(clip, Screen(rect, Matrix(g.Transform)));
                        g.PushClip(rect);
                        continue;
                    case "transform":
                        var m = PluginDrawList.Numbers(cmd.Get("m"), 6);
                        var transform = new D2dMatrix3x2(m[0], m[1], m[2], m[3], m[4], m[5]);
                        var combined = Matrix(transform) * Matrix(g.Transform);
                        if (combined.GetDeterminant() is < -1024 or > 1024 || Math.Abs(combined.M11) + Math.Abs(combined.M12) +
                            Math.Abs(combined.M21) + Math.Abs(combined.M22) > 128) return region;
                        g.PushTransform(transform);
                        stack.Push((true, clip));
                        continue;
                    case "pop": Pop(); continue;
                    case "hit":
                        if (enabled && Hit(n, rect, clip, cmd.Str("id")) is { } hit) input.Add(hit);
                        region = true;
                        continue;
                    case "rect":
                        if (stroke > 0) g.DrawRoundedRect(rect, radius, color, stroke);
                        else g.FillRoundedRect(rect, radius, color);
                        break;
                    case "gradient": g.FillLinearGradientRect(rect, radius, color, Color(cmd.Str("end"), t.SurfaceBg), cmd.Flag("horizontal")); break;
                    case "ellipse":
                        if (stroke > 0) g.DrawEllipse(rect.CenterX, rect.CenterY, rect.Width / 2, rect.Height / 2, color, stroke);
                        else g.FillEllipse(rect.CenterX, rect.CenterY, rect.Width / 2, rect.Height / 2, color);
                        break;
                    case "bezier":
                        var b = PluginDrawList.Numbers(cmd.Get("p"), 8);
                        g.DrawCubicBezier(b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], color, Math.Max(1, stroke));
                        break;
                    case "polyline":
                        var p = PluginDrawList.Numbers(cmd.Get("p"), 512);
                        for (int i = 2; i < p.Length; i += 2) g.DrawLine(p[i - 2], p[i - 1], p[i], p[i + 1], color, Math.Max(1, stroke));
                        break;
                    case "path": Path(cmd.Str("path"), rect, color, Math.Max(1, stroke)); break;
                    case "app_icon": AppIcon(cmd.Int("pid"), rect); break;
                    case "text":
                        string text = UiData.Substitute(view.Tree.State.GetValueOrDefault(cmd.Str("$bind"), cmd.Str("text")), context);
                        g.DrawText(text, rect, color, Metric("size", 13, 6, 128), fontFamily: cmd.Flag("tabular-nums") ? UiMetrics.MonoFontFamily : UiMetrics.FontFamily);
                        break;
                }
                _painted = true;
            }
        }
        finally { while (stack.Count > 0) Pop(); g.PopTransform(); }
        return region;
    }

    // A deliberately bounded 24-unit path language. Never cache untrusted path strings as host icon keys.
    private void Path(string path, UiRect r, UiColor color, float stroke)
    {
        if (path.Length > 2048) return;
        DrawVector(g, path.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries), r, color, stroke);
    }

    internal static void DrawVector(D2dTarget target, string[] tokens, UiRect r, UiColor color, float stroke)
    {
        float x = 0, y = 0, startX = 0, startY = 0;
        int i = 0;
        float X() => r.X + Math.Clamp(UiData.Number(tokens[i++]), -256, 256) * r.Width / 24;
        float Y() => r.Y + Math.Clamp(UiData.Number(tokens[i++]), -256, 256) * r.Height / 24;
        while (i < tokens.Length && i < 384)
        {
            switch (tokens[i++])
            {
                case "M" when i + 2 <= tokens.Length: startX = x = X(); startY = y = Y(); break;
                case "L" when i + 2 <= tokens.Length: target.DrawLine(x, y, x = X(), y = Y(), color, stroke); break;
                case "C" when i + 6 <= tokens.Length: target.DrawCubicBezier(x, y, X(), Y(), X(), Y(), x = X(), y = Y(), color, stroke); break;
                case "Z": target.DrawLine(x, y, x = startX, y = startY, color, stroke); break;
                default: return;
            }
        }
    }
}
