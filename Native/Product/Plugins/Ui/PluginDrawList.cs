using System.Numerics;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal enum DrawOp : byte
{
    Clip, Transform, Pop, Hit, Rect, Gradient, Ellipse, Bezier, Polyline, Path, Image, AppIcon, Text
}

internal readonly record struct BoundMetric(bool HasBinding, float StaticValue, string? BindKey, float Scale, float Offset, bool HasStatic)
{
    internal static BoundMetric Parse(JsonElement cmd, string key, float min = 0, float max = 16384)
    {
        var expr = cmd.Get(key);
        if (expr.ValueKind == JsonValueKind.Object)
        {
            string bind = expr.Str("$bind");
            return new(true, 0, bind, expr.Num("scale", 1, -16384, 16384), expr.Num("offset", 0, -16384, 16384), false);
        }
        if (expr.ValueKind == JsonValueKind.Number && expr.TryGetSingle(out float n) && float.IsFinite(n))
            return new(false, Math.Clamp(n, min, max), null, 1, 0, true);
        return new(false, 0, null, 1, 0, false);
    }

    internal float Evaluate(PluginUiTree tree, float fallback, float min = 0, float max = 16384)
    {
        if (!HasBinding) return HasStatic ? StaticValue : fallback;
        if (BindKey == null || !tree.State.TryGetValue(BindKey, out var raw)) return fallback;
        float n = UiData.Number(raw, float.NaN);
        return float.IsFinite(n) ? Math.Clamp(n * Scale + Offset, min, max) : fallback;
    }
}

internal sealed class CompiledDrawCommand
{
    internal DrawOp Op;
    internal JsonElement Raw;
    internal BoundMetric X, Y, W, H, Radius, Stroke, Size, Weight;
    internal string Color = "";
    internal string EndColor = "";
    internal string[]? Stops;
    internal bool Horizontal, Fill, Dashed, Wrap, Ellipsis = true, Italic;
    internal float[]? Numbers;
    internal D2dMatrix3x2 Matrix;
    internal string Text = "";
    internal string BindKey = "";
    internal string Id = "";
    internal string Cursor = "";
    internal string PathData = "";
    internal string Src = "";
    internal string? Fit;
    internal int Pid;
    internal UiTextAlign Align;
    internal UiVertAlign VAlign;
    internal string? CustomFont;
    internal bool TabularNums;
}

internal static class PluginDrawList
{
    // A retained draw list can follow scalar state without any resubmission.
    internal static float Metric(JsonElement command, string key, PluginUiTree tree,
        float fallback = 0, float min = 0, float max = 16384) =>
        BoundMetric.Parse(command, key, min, max).Evaluate(tree, fallback, min, max);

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
                    var p = Numbers(cmd.Get("p"), 16384);
                    PluginManifest.Check(p.Length >= 4 && p.Length % 2 == 0 && (points += p.Length) <= 65536);
                    break;
                case "hit": PluginManifest.Check(PluginManifest.Identifier(cmd.Str("id"))); break;
                case "rect": case "ellipse": case "gradient": case "text": case "app_icon": case "image": break;
                case "path": PluginManifest.Check(ValidPath(cmd.Str("path"))); break;
                default: throw new InvalidDataException();
            }
            PluginManifest.Check(stack.Count <= 8);
        }
        PluginManifest.Check(stack.Count == 0);
        return commands;
    }

    internal static CompiledDrawCommand[] Compile(JsonElement[] commands)
    {
        var compiled = new CompiledDrawCommand[commands.Length];
        for (int i = 0; i < commands.Length; i++)
        {
            var cmd = commands[i];
            var c = new CompiledDrawCommand
            {
                Raw = cmd,
                X = BoundMetric.Parse(cmd, "x", -16384, 16384),
                Y = BoundMetric.Parse(cmd, "y", -16384, 16384),
                W = BoundMetric.Parse(cmd, "w", 0, 16384),
                H = BoundMetric.Parse(cmd, "h", 0, 16384),
                Radius = BoundMetric.Parse(cmd, "radius", 0, 256),
                Stroke = BoundMetric.Parse(cmd, "stroke", 0, 64),
                Color = cmd.Str("color")
            };
            switch (cmd.Str("op"))
            {
                case "clip": c.Op = DrawOp.Clip; break;
                case "transform":
                {
                    c.Op = DrawOp.Transform;
                    var m = Numbers(cmd.Get("m"), 6);
                    c.Matrix = new D2dMatrix3x2(m[0], m[1], m[2], m[3], m[4], m[5]);
                    break;
                }
                case "pop": c.Op = DrawOp.Pop; break;
                case "hit":
                    c.Op = DrawOp.Hit;
                    c.Id = cmd.Str("id");
                    c.Cursor = cmd.Str("cursor");
                    break;
                case "rect": c.Op = DrawOp.Rect; break;
                case "gradient":
                    c.Op = DrawOp.Gradient;
                    c.Horizontal = cmd.Flag("horizontal");
                    c.EndColor = cmd.Str("end");
                    if (cmd.Get("colors") is { ValueKind: JsonValueKind.Array } stops && stops.GetArrayLength() is >= 2 and <= 32)
                    {
                        var arr = new string[stops.GetArrayLength()];
                        for (int s = 0; s < arr.Length; s++) arr[s] = stops[s].ToString();
                        c.Stops = arr;
                    }
                    break;
                case "ellipse": c.Op = DrawOp.Ellipse; break;
                case "bezier":
                    c.Op = DrawOp.Bezier;
                    c.Numbers = Numbers(cmd.Get("p"), 8);
                    c.Dashed = cmd.Flag("dashed");
                    break;
                case "polyline":
                    c.Op = DrawOp.Polyline;
                    c.Numbers = Numbers(cmd.Get("p"), 16384);
                    break;
                case "path":
                    c.Op = DrawOp.Path;
                    c.PathData = cmd.Str("path");
                    c.Fill = cmd.Flag("fill");
                    c.Dashed = cmd.Flag("dashed");
                    break;
                case "image":
                    c.Op = DrawOp.Image;
                    c.Src = cmd.Str("src");
                    c.Fit = cmd.Str("fit") is { Length: > 0 } fit ? fit : null;
                    break;
                case "app_icon":
                    c.Op = DrawOp.AppIcon;
                    c.Pid = cmd.Int("pid");
                    break;
                case "text":
                    c.Op = DrawOp.Text;
                    c.Text = cmd.Str("text");
                    c.BindKey = cmd.Str("$bind");
                    c.Size = BoundMetric.Parse(cmd, "size", 6, 128);
                    c.Weight = BoundMetric.Parse(cmd, "weight", 100, 900);
                    c.Wrap = cmd.Flag("wrap");
                    c.Ellipsis = cmd.Get("ellipsis").ValueKind != JsonValueKind.False;
                    c.Align = cmd.Str("align") switch { "center" => UiTextAlign.Center, "right" or "end" => UiTextAlign.Trailing, _ => UiTextAlign.Leading };
                    c.VAlign = cmd.Str("valign") switch { "top" => UiVertAlign.Top, "bottom" => UiVertAlign.Bottom, _ => UiVertAlign.Center };
                    c.TabularNums = cmd.Flag("tabular-nums");
                    string fam = cmd.Str("fontFamily");
                    c.CustomFont = fam.Length is > 0 and <= 64 && !fam.Any(char.IsControl) ? fam : null;
                    c.Italic = cmd.Flag("italic") || cmd.Str("fontStyle") == "italic";
                    break;
            }
            compiled[i] = c;
        }
        return compiled;
    }

    internal static bool ValidPath(string path)
    {
        if (path.Length is 0 or > 65536) return false;
        var tokens = path.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is 0 or > 16384 || tokens[0] != "M") return false;
        bool open = false;
        for (int i = 0; i < tokens.Length;)
        {
            string op = tokens[i++];
            int n = op switch { "M" or "L" => 2, "H" or "V" => 1, "Q" => 4, "A" => 7, "C" => 6, "Z" => 0, _ => -1 };
            if (n < 0 || i + n > tokens.Length || !open && op != "M") return false;
            open = op != "Z";
            for (int j = 0; j < n; j++)
            {
                var s = tokens[i++];
                if (op == "A" && j is 3 or 4 && s is not ("0" or "1")) return false;
                if (!float.TryParse(s, System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out var x) || !float.IsFinite(x) || Math.Abs(x) > 16384) return false;
            }
        }
        return true;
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
        if (!view.Lists.TryGetValue(key, out var rawCommands)) return false;
        if (!view.CompiledLists.TryGetValue(key, out var commands) || commands.Length != rawCommands.Length)
            view.CompiledLists[key] = commands = PluginDrawList.Compile(rawCommands);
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
            var tree = view.Tree;
            foreach (var cmd in commands)
            {
                if (--input.Budget < 0) break;
                if (cmd.Op == DrawOp.Pop) { Pop(); continue; }
                if (cmd.Op == DrawOp.Transform)
                {
                    var combined = Matrix(cmd.Matrix) * Matrix(g.Transform);
                    if (combined.GetDeterminant() is < -1024 or > 1024 || Math.Abs(combined.M11) + Math.Abs(combined.M12) +
                        Math.Abs(combined.M21) + Math.Abs(combined.M22) > 128) return region;
                    g.PushTransform(cmd.Matrix);
                    stack.Push((true, clip));
                    continue;
                }
                var rect = new UiRect(
                    cmd.X.Evaluate(tree, 0, -16384),
                    cmd.Y.Evaluate(tree, 0, -16384),
                    cmd.W.Evaluate(tree, r.Width),
                    cmd.H.Evaluate(tree, r.Height));
                if (cmd.Op == DrawOp.Clip)
                {
                    stack.Push((false, clip));
                    clip = UiData.Intersect(clip, Screen(rect, Matrix(g.Transform)));
                    g.PushClip(rect);
                    continue;
                }
                if (cmd.Op == DrawOp.Hit)
                {
                    if (enabled && Hit(n, rect, clip, cmd.Id,
                        cmd.Cursor.Length > 0 ? cmd.Cursor : null, cmd.Raw) is { } hit) input.Add(hit);
                    region = true;
                    continue;
                }
                var color = Color(cmd.Color, t.Accent);
                float radius = cmd.Radius.Evaluate(tree, 0, 0, 256);
                float stroke = cmd.Stroke.Evaluate(tree, 0, 0, 64);
                switch (cmd.Op)
                {
                    case DrawOp.Rect:
                        if (stroke > 0) g.DrawRoundedRect(rect, radius, color, stroke);
                        else g.FillRoundedRect(rect, radius, color);
                        break;
                    case DrawOp.Gradient:
                        if (cmd.Stops is { Length: >= 2 } stops)
                        {
                            int segments = stops.Length - 1;
                            nint mask = radius > 0 ? g.PushRoundedLayer(rect, radius, allocateLayer: true) : 0;
                            try
                            {
                                for (int i = 0; i < segments; i++)
                                {
                                    var band = cmd.Horizontal ? rect with { X = rect.X + i * rect.Width / segments, Width = rect.Width / segments } :
                                        rect with { Y = rect.Y + i * rect.Height / segments, Height = rect.Height / segments };
                                    g.FillLinearGradientRect(band, 0, Color(stops[i], color), Color(stops[i + 1], color), cmd.Horizontal);
                                }
                            }
                            finally { if (mask != 0) g.PopRoundedLayer(mask); }
                        }
                        else g.FillLinearGradientRect(rect, radius, color, Color(cmd.EndColor, t.SurfaceBg), cmd.Horizontal);
                        break;
                    case DrawOp.Ellipse:
                        if (stroke > 0) g.DrawEllipse(rect.CenterX, rect.CenterY, rect.Width / 2, rect.Height / 2, color, stroke);
                        else g.FillEllipse(rect.CenterX, rect.CenterY, rect.Width / 2, rect.Height / 2, color);
                        break;
                    case DrawOp.Bezier:
                    {
                        var b = cmd.Numbers!;
                        g.DrawCubicBezier(b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7], color, Math.Max(1, stroke), cmd.Dashed);
                        break;
                    }
                    case DrawOp.Polyline:
                    {
                        var p = cmd.Numbers!;
                        float w = Math.Max(1, stroke);
                        for (int i = 2; i < p.Length; i += 2) g.DrawLine(p[i - 2], p[i - 1], p[i], p[i + 1], color, w);
                        break;
                    }
                    case DrawOp.Path:
                        g.DrawVector(cmd.PathData, rect, color, Math.Max(1, stroke), cmd.Fill, cmd.Dashed);
                        break;
                    case DrawOp.Image:
                        if (!view.Textures.TryGetValue(cmd.Src, out var texture) && view.Textures.Count < 64)
                            view.Textures[cmd.Src] = texture = new(cmd.Raw, default, "image", cmd.Src, "", "");
                        if (texture != null) Image(texture, rect, cmd.Fit);
                        break;
                    case DrawOp.AppIcon:
                        AppIcon(cmd.Pid, rect);
                        break;
                    case DrawOp.Text:
                    {
                        string text = UiData.Substitute(cmd.BindKey.Length > 0 && tree.State.TryGetValue(cmd.BindKey, out var bound) ? bound : cmd.Text, context);
                        string font = cmd.TabularNums ? UiMetrics.MonoFontFamily : (cmd.CustomFont ?? UiMetrics.FontFamily);
                        g.DrawText(text, rect, color, cmd.Size.Evaluate(tree, 13, 6, 128), (int)cmd.Weight.Evaluate(tree, 400, 100, 900),
                            cmd.Align, cmd.VAlign, cmd.Wrap, cmd.Ellipsis, fontFamily: font, italic: cmd.Italic);
                        break;
                    }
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
        if (PluginDrawList.ValidPath(path)) g.DrawVector(path, r, color, stroke, false, false);
    }

    internal static void DrawVector(D2dTarget target, string[] tokens, UiRect r, UiColor color, float stroke)
    {
        string path = string.Join(' ', tokens);
        if (PluginDrawList.ValidPath(path)) target.DrawVector(path, r, color, stroke, false, false);
    }
}
