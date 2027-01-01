using System.Globalization;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

// The dynamic portion of the v1 frame is a source-generated JsonElement.
// Resolve templates only on structural changes, never while painting.
internal static class UiData
{
    internal static JsonElement Get(this JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;
    internal static string Str(this JsonElement e, string key, string fallback = "") =>
        e.Get(key) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : fallback;
    internal static bool Flag(this JsonElement e, string key) => e.Get(key).ValueKind == JsonValueKind.True;
    internal static float Num(this JsonElement e, string key, float fallback = 0, float min = 0, float max = 16384) =>
        e.Get(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetSingle(out float v) && float.IsFinite(v)
            ? Math.Clamp(v, min, max) : fallback;
    internal static int Int(this JsonElement e, string key, int fallback = -1) =>
        e.Get(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out int v) ? v : fallback;
    internal static string Substitute(string text, string context)
    {
        int pos = text.IndexOf("$context", StringComparison.Ordinal);
        if (pos < 0) return text;
        return string.Concat(text.AsSpan(0, pos), context, text.AsSpan(pos + 8));
    }
    internal static string F(float n) => n.ToString("0.####", CultureInfo.InvariantCulture);
    internal static float Number(string s, float fallback = 0) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float n) && float.IsFinite(n) ? n : fallback;
    internal static UiRect Intersect(UiRect a, UiRect b)
    {
        float x = Math.Max(a.X, b.X), y = Math.Max(a.Y, b.Y);
        return new(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }
}

internal sealed class PluginUiTree
{
    internal const int MaxNodes = 4096;
    private readonly JsonElement _view;
    internal Dictionary<string, string> State { get; private set; } = [];
    private int _totalStateChars;
    internal UiElement Root { get; private set; } = null!;
    private readonly string _title;
    private readonly Dictionary<string, string>? _titles;
    internal string PageTitle => PluginManifest.Localize(_title, _titles);
    internal bool Audio { get; private set; }
    internal bool Spectrum { get; private set; }
    internal Dictionary<AnalysisTarget, bool> AudioTargets { get; private set; } = [];
    private readonly HashSet<string> _structural = [];
    private readonly bool _analysis, _capture;

    internal PluginUiTree(JsonElement view, bool analysis, bool capture = false, bool allowMenuOnly = false)
    {
        _view = view;
        _analysis = analysis;
        _capture = capture;
        _allowMenuOnly = allowMenuOnly;
        _title = view.Str("title");
        PluginManifest.Check(view.Get("title").ValueKind == JsonValueKind.Undefined || PluginManifest.Label(_title));
        if (view.Get("titles") is { ValueKind: not JsonValueKind.Undefined } names)
        {
            _titles = names.Deserialize(PluginJson.Default.DictionaryStringString);
            PluginManifest.Check(_titles is { Count: <= 32 } && _titles.All(p =>
                p.Key.Length is > 0 and <= 32 && PluginManifest.Label(p.Value)));
        }
        Patch(view.Get("state"));
    }
    private readonly bool _allowMenuOnly;

    internal bool Patch(JsonElement patch)
    {
        var next = new Dictionary<string, string>(State);
        if (patch.ValueKind != JsonValueKind.Undefined)
        {
            PluginManifest.Check(patch.ValueKind == JsonValueKind.Object);
            foreach (var pair in patch.EnumerateObject())
            {
                PluginManifest.Check(PluginManifest.Identifier(pair.Name) &&
                    pair.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array));
                if (pair.Value.ValueKind == JsonValueKind.Null) next.Remove(pair.Name);
                else next[pair.Name] = pair.Value.ToString();
            }
        }
        if (Root != null && next.Count == State.Count && next.All(p => State.GetValueOrDefault(p.Key) == p.Value)) return false;
        Commit(next);
        return true;
    }

    internal void Set(string key, string value)
    {
        if (Root != null && !_structural.Contains(key))
        {
            PluginManifest.Check(PluginManifest.Identifier(key) && value.Length <= 32768);
            int prevLen = State.TryGetValue(key, out var existing) ? existing.Length : -1;
            if (prevLen >= 0 && existing == value) return;
            int nextCount = prevLen >= 0 ? State.Count : State.Count + 1;
            long nextChars = (long)_totalStateChars - (prevLen >= 0 ? prevLen : 0) + value.Length;
            PluginManifest.Check(nextCount <= 4096 && nextChars <= 524288);
            State[key] = value;
            _totalStateChars = (int)nextChars;
            return;
        }
        Commit(new(State) { [key] = value });
    }

    private void Commit(Dictionary<string, string> next)
    {
        long totalChars = 0;
        foreach (var v in next.Values)
        {
            PluginManifest.Check(v.Length <= 32768);
            totalChars += v.Length;
        }
        PluginManifest.Check(next.Count <= 4096 && totalChars <= 524288);
        if (Root == null || _structural.Any(k => next.GetValueOrDefault(k) != State.GetValueOrDefault(k)))
        {
            int budget = MaxNodes;
            bool audio = false, spectrum = false;
            Dictionary<AnalysisTarget, bool> sources = [];
            HashSet<string> keys = [], dependencies = [];
            var root = new List<UiElement>();
            var rootData = _view.Get("root");
            if (rootData.ValueKind == JsonValueKind.Undefined && _allowMenuOnly && _view.Get("menu").ValueKind == JsonValueKind.Array)
                root.Add(new(default, default, "box", "root", "", ""));
            else
                Expand(rootData, root, 0, -1, "");
            PluginManifest.Check(root.Count == 1);
            Root = root[0];
            if (audio || Audio) PluginUi.AnalysisDirty = true;
            Audio = audio;
            Spectrum = spectrum;
            AudioTargets = sources;
            _structural.Clear();
            _structural.UnionWith(dependencies);

            void Expand(JsonElement e, List<UiElement> into, int depth, int index, string prefix,
                Dictionary<string, string>? args = null)
            {
                PluginManifest.Check(--budget >= 0 && depth <= 32 && e.ValueKind == JsonValueKind.Object);
                string Resolve(string s)
                {
                    if (s.StartsWith("$arg.", StringComparison.Ordinal))
                    {
                        s = args?.GetValueOrDefault(s[5..]) ?? throw new InvalidDataException();
                    }
                    return index < 0 ? s : s.Replace("$index", index.ToString(CultureInfo.InvariantCulture));
                }
                string when = Resolve(e.Str("when"));
                if (when.Length > 0)
                {
                    dependencies.Add(when);
                    if (next.GetValueOrDefault(when) is not ("1" or "true" or "True")) return;
                }
                string repeat = Resolve(e.Str("for"));
                if (repeat != "")
                {
                    dependencies.Add(repeat);
                    string loopId = Resolve(e.Str("id"));
                    string loopPrefix = loopId.Length > 0 ? prefix + loopId + "." : prefix;
                    int count = (int)Math.Clamp(UiData.Number(next.GetValueOrDefault(repeat, "0")), 0, 1024);
                    for (int i = 0; i < count; i++)
                        Expand(e.Get("template"), into, depth + 1, i, loopPrefix + i + ".", args);
                    return;
                }
                string id = Resolve(e.Str("id", "n" + budget));
                if (e.Str("use") is { Length: > 0 } use)
                {
                    Dictionary<string, string>? parameters = null;
                    if (e.Get("args") is { ValueKind: not JsonValueKind.Undefined } supplied)
                    {
                        PluginManifest.Check(supplied.ValueKind == JsonValueKind.Object);
                        parameters = [];
                        foreach (var p in supplied.EnumerateObject())
                            PluginManifest.Check(parameters.Count < 128 && PluginManifest.Identifier(p.Name) &&
                                p.Value.ValueKind == JsonValueKind.String && parameters.TryAdd(p.Name, Resolve(p.Value.GetString()!)));
                    }
                    Expand(_view.Get("components").Get(use), into, depth + 1, index, prefix + id + ".", parameters);
                    return;
                }
                string type = e.Str("type");
                PluginManifest.Check(PluginCapabilities.AllowsWidget(type, _analysis));
                if (type is "meter" or "spectrum") { audio = true; spectrum |= type == "spectrum"; }
                string key = prefix + id, bind = Resolve(e.Str("$bind"));
                string optionsBind = Resolve(e.Str("optionsBind"));
                PluginManifest.Check(key.Length <= 128 && keys.Add(key) && (bind == "" || PluginManifest.Identifier(bind)) &&
                    (optionsBind == "" || PluginManifest.Identifier(optionsBind)));
                var style = e.Get("style");
                if (style.ValueKind == JsonValueKind.String)
                {
                    style = _view.Get("styles").Get(Resolve(style.GetString()!));
                    PluginManifest.Check(style.ValueKind == JsonValueKind.Object);
                }
                var item = new UiElement(e, style, type, key, bind, Resolve(e.Str("text")), optionsBind);
                if (type is "meter" or "spectrum")
                {
                    var source = Resolve(e.Str("source", "system"));
                    if (source.StartsWith('$'))
                    {
                        dependencies.Add(source[1..]);
                        source = next.GetValueOrDefault(source[1..], "");
                        if (source.Length > 0 && e.Str("scope") is "device" or "capture" or "group")
                            source = e.Str("scope") + ":" + source;
                    }
                    if (source.Length > 0) source = PluginCapture.Key(source);
                    PluginManifest.Check(_capture || !source.StartsWith("capture:", StringComparison.Ordinal));
                    item.AudioSource = type == "spectrum" ? AnalysisTarget.Parse(source, e) : new(source);
                    if (source.Length > 0) sources[item.AudioSource] = type == "spectrum" || sources.GetValueOrDefault(item.AudioSource);
                }
                if (type is "segmented" or "tabs" or "dock_rail" or "reorder_list" && e.Get("options") is { ValueKind: JsonValueKind.Array } options &&
                    options.GetArrayLength() is > 0 and <= 512)
                    item.Segments = options.EnumerateArray().Select((o, i) => new UiTextSegment(key + "." + i, o.ToString())).ToArray();
                into.Add(item);
                if (e.Get("children") is { ValueKind: JsonValueKind.Array } children)
                    foreach (var child in children.EnumerateArray()) Expand(child, item.Children, depth + 1, index, prefix, args);
            }
        }
        State = next;
        _totalStateChars = (int)totalChars;
    }
}

internal sealed class UiElement(JsonElement data, JsonElement style, string type, string id, string bind, string text, string optionsBind = "")
{
    internal readonly JsonElement Data = data, Style = style;
    internal readonly string Type = type, Id = id, Bind = bind, Text = text, OptionsBind = optionsBind;
    private string? _cachedOptionsRaw;
    private string[]? _cachedOptions;
    private UiTextSegment[]? _cachedSegments;
    internal string? MeasuredText;
    internal float MeasuredWidth;
    internal float MeasuredFontSize;
    internal string? MeasuredFontFamily;

    internal string[]? ResolveDynamicOptions(PluginUiTree tree)
    {
        if (OptionsBind.Length == 0) return null;
        string raw = tree.State.GetValueOrDefault(OptionsBind, "");
        if (ReferenceEquals(raw, _cachedOptionsRaw) && _cachedOptions != null) return _cachedOptions;
        _cachedOptionsRaw = raw;
        string[] parsed = [];
        if (raw.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int len = Math.Min(512, doc.RootElement.GetArrayLength());
                    var list = new List<string>(len);
                    for (int i = 0; i < len; i++)
                    {
                        var el = doc.RootElement[i];
                        if (el.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null) continue;
                        string s = el.ValueKind == JsonValueKind.String ? el.GetString()! : el.ToString();
                        if (PluginManifest.Label(s)) list.Add(s);
                    }
                    parsed = list.ToArray();
                }
            }
            catch (JsonException) { }
        }
        _cachedOptions = parsed;
        _cachedSegments = parsed.Length == 0 ? [] : parsed.Select((o, i) => new UiTextSegment(Id + "." + i, o)).ToArray();
        return _cachedOptions;
    }

    internal UiTextSegment[]? ResolveSegments(PluginUiTree tree)
    {
        if (OptionsBind.Length == 0) return Segments;
        ResolveDynamicOptions(tree);
        return _cachedSegments;
    }
    internal bool IsInteractive => Type is "timeline" or "equalizer" or "button" or "toggle" or "slider" or "range_slider" or "knob" or "segmented" or "select" or
        "text_input" or "hotkey_recorder" or "color_picker" or "device_picker" or "app_picker" or "file_picker" or
        "accent_button" or "secondary_button" or "icon_button" or "checkbox" or "radio" or "settings_switch" or
        "volume_slider" or "value_slider" or "numeric" or "search" or "folder_picker" or "group_picker" or "menu_button" or "tabs";
    internal readonly List<UiElement> Children = [];
    internal UiTextSegment[]? Segments;
    internal AnalysisTarget AudioSource;
    internal PluginMotion? Motion;
    private Dictionary<string, PluginMotion>? _instances;

    internal PluginMotion MotionFor(string context)
    {
        if (context.Length == 0) return Motion ??= new();
        _instances ??= [];
        if (_instances.TryGetValue(context, out var motion)) return motion;
        if (_instances.Count >= 64) _instances.Remove(_instances.Keys.First());
        return _instances[context] = new();
    }
    internal NativeAppIconService.IconBitmap? Image;
    internal bool Loading;
    internal int Revision;
    internal float Measured;
    internal UiElement? Find(string id)
    {
        if (Id == id) return this;
        foreach (var child in Children) if (child.Find(id) is { } found) return found;
        return null;
    }
    internal bool Expanded = data.Flag("expanded");
    internal bool IsExpanded(PluginUiTree tree, string context) =>
        Bind != "" ? Value(tree, context) is "true" or "True" or "1" : Expanded;
    internal float Scroll, Overflow;
    internal float Size(string name, float fallback = 0) => Style.Num(name, Data.Num(name, fallback));
    internal float Margin => Size("margin");
    internal float Weight => Size("weight", Type == "spacer" ? 1 : 0);
    internal float Natural => Type is "canvas" or "spectrum" or "curve" or "chart" or "equalizer" ? 110 : Type is "dock_rail" or "reorder_list" ? 160 : Type == "divider" ? 1 : Type == "collapsible" ? 34 : 32;
    internal float Height => Size("height", Measured > 0 ? Measured : Natural) + 2 * Margin;
    internal string Value(PluginUiTree tree, string context) => Bind != "" && tree.State.TryGetValue(Bind, out var value)
        ? value : Text.Length > 0 ? UiData.Substitute(Text, context) : Data.Str("value");
}
