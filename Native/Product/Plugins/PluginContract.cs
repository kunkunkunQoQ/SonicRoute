using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

// Keep v1 settings and the DLL ABI string-valued. Manifests may also use JSON
// boolean and integer literals for defaults.
internal sealed class PluginDefaultConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString()!,
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Number when reader.TryGetInt32(out int n) => n.ToString(CultureInfo.InvariantCulture),
            _ => throw new JsonException()
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

internal sealed record PluginField(string Key, string Name, string[] Choices,
    [property: JsonConverter(typeof(PluginDefaultConverter))] string Default,
    string Type = "enum", int? Min = null, int? Max = null, int? MaxLength = null,
    Dictionary<string, string>? Names = null, int Scale = 1, string? Unit = null, string? Picker = null)
{
    public string[] Choices { get; init; } = Choices ?? [];
    internal string Label => PluginManifest.Localize(Name, Names);

    internal bool Accepts(string? value) => value != null && Type switch
    {
        "enum" => Choices.Contains(value),
        "bool" => value is "true" or "false",
        "int" => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) &&
            n >= (Min ?? 0) && n <= (Max ?? 100) && value == n.ToString(CultureInfo.InvariantCulture),
        "string" => value.Length <= (MaxLength ?? 128) && !value.Any(char.IsControl),
        _ => false
    };

    internal void Validate()
    {
        PluginManifest.Check(Picker == null || Type == "string" && Picker is "app" or "device" or "capture" or "group" or "file" or "folder");
        PluginManifest.Check(PluginManifest.Identifier(Key) && PluginManifest.Label(Name) &&
            (Names == null || Names.Values.All(PluginManifest.Label)) &&
            (Type == "enum" ? Choices.Length is >= 2 and <= 512 && Choices.All(PluginManifest.Label) &&
                Choices.Distinct().Count() == Choices.Length : Choices.Length == 0) &&
            (Type == "int" ? (Min ?? 0) >= -1_000_000_000 && (Max ?? 100) <= 1_000_000_000 &&
                (Min ?? 0) < (Max ?? 100) : Min == null && Max == null) &&
            (Type == "string" ? (MaxLength ?? 128) is >= 1 and <= 4096 : MaxLength == null) &&
            (Type == "int" ? Scale is >= 1 and <= 10000 && (Unit == null || Unit.Length <= 16 && PluginManifest.Label(Unit))
                : Scale == 1 && Unit == null) && Accepts(Default));
    }

    internal Ui.UiNumericRange Range => new(Min ?? 0, Max ?? 100, Scale, 1, Unit ?? "",
        [Min ?? 0, ((Min ?? 0) + (Max ?? 100)) / 2, Max ?? 100]);
}

internal sealed record PluginNode(string Id, string Kind, string Name, PluginField? Parameter = null,
    Dictionary<string, string>? Names = null, PluginField[]? Parameters = null, bool PreFader = false, bool Public = false,
    PluginEnvelope[]? Automation = null, bool Internal = false)
{
    internal string Label => PluginManifest.Localize(Name, Names);
    internal PluginField[] Fields => Parameters ?? (Parameter == null ? [] : [Parameter]);

    // A pre-upgrade single value maps to the first field. Use defaults only
    // for absent keys, never silently replace an invalid stored value.
    internal Dictionary<string, string> Arguments(string? legacy, Dictionary<string, string>? saved)
    {
        var values = new Dictionary<string, string>();
        foreach (var field in Parameters ?? [])
            values[field.Key] = saved != null && saved.TryGetValue(field.Key, out var value) ? value :
                saved == null && values.Count == 0 && legacy != null && (legacy.Length != 0 || field.Accepts("")) ? legacy : field.Default;
        return values;
    }
}

internal sealed record PluginManifest(int Api, string Id, string Name, string Version, string Runtime, string Entry,
    string[] Permissions, PluginNode[] Nodes, PluginField[]? SettingsSchema = null, string? Installer = null,
    Dictionary<string, string>? Names = null, string? Driver = null, string? DspEntry = null, PluginDeclaration? Ui = null,
    string? Interpreter = null, string? Description = null, Dictionary<string, string>? Descriptions = null,
    string? Author = null, string? Homepage = null, string? MinHostVersion = null, string[]? Editions = null, string? Arch = null)
{
    public PluginNode[] Nodes { get; init; } = Nodes ?? (Runtime == "declarative" ? [] : null!);
    internal bool HasProcess => Runtime is "process" or "hybrid";
    internal bool HasDsp => Runtime is "native_dsp" or "hybrid";
    internal string? DriverInstaller => Driver ?? Installer;
    internal string[] Grants => Permissions.Contains("control")
        ? [.. Permissions.Where(p => p != "control"), "control.read", "control.write"] : Permissions;
    internal bool NeedsConsent(PluginManifest old) => Runtime != old.Runtime || Interpreter != old.Interpreter || Grants.Except(old.Grants).Any();
    internal string Title => Localize(Name, Names);
    internal string? Summary => Description != null || Descriptions != null ? Localize(Description ?? "", Descriptions) is { Length: > 0 } s ? s : null : null;
    internal static string Localize(string fallback, Dictionary<string, string>? names) =>
        names?.GetValueOrDefault(L10n.CurrentLanguage) ?? names?.GetValueOrDefault("en-US") ?? fallback;

    internal static void Check([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool valid)
    {
        if (!valid) throw new InvalidDataException(L10n.T("Plugin.Invalid"));
    }

    internal static bool Label(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 96 &&
        !s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    internal static bool Text(string? s, int max = 512) => !string.IsNullOrWhiteSpace(s) && s.Length <= max &&
        !s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    internal static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32) return false;
        string core = text.Split('-', '+')[0].Trim();
        if (!core.Contains('.')) core += ".0";
        if (!System.Version.TryParse(core, out var parsed) || parsed.Major < 0 || parsed.Minor < 0) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        return true;
    }
    internal static string CurrentArch => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        _ => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
    };
    internal void CheckCompatibility()
    {
        if (Editions is { Length: > 0 } && !Editions.Any(e => e.Equals(BuildIdentity.Edition, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(string.Format(L10n.T("Plugin.EditionMismatch"), string.Join(" / ", Editions), BuildIdentity.Edition));
        if (Arch is { Length: > 0 } && !Arch.Equals("any", StringComparison.OrdinalIgnoreCase) &&
            !Arch.Equals(CurrentArch, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(string.Format(L10n.T("Plugin.ArchMismatch"), Arch, CurrentArch));
        if (MinHostVersion is { Length: > 0 } && TryParseVersion(MinHostVersion, out var required) &&
            TryParseVersion(BuildIdentity.ProductVersion, out var actual) && actual < required)
            throw new InvalidDataException(string.Format(L10n.T("Plugin.HostVersionMismatch"), MinHostVersion, BuildIdentity.ProductVersion));
    }
    internal static bool Identifier(string? s) => s is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterLower(s[0]) && s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.')
        && !s.EndsWith('.') && !s.Contains("..") && PluginFiles.SafeSegment(s);

    internal void Validate()
    {
        Check(Api == 1 && Identifier(Id) && Label(Name) && Label(Version)
            && (Names == null || Names.Count <= 32 && Names.Values.All(Label))
            && (Description == null || Text(Description))
            && (Descriptions == null || Descriptions.Count <= 32 && Descriptions.Values.All(v => Text(v)))
            && (Author == null || Label(Author))
            && (Homepage == null || Homepage.Length <= 512 && !Homepage.Contains('\\') && !Homepage.Any(char.IsControl) &&
                Uri.TryCreate(Homepage, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo == "" && uri.Host != "")
            && (MinHostVersion == null || TryParseVersion(MinHostVersion, out _))
            && (Editions == null || Editions.Length is >= 1 and <= 2 &&
                Editions.All(e => e is "Full" or "Lite") && Editions.Distinct(StringComparer.Ordinal).Count() == Editions.Length)
            && (Arch == null || Arch is "any" or "x64" or "arm64")
            && (Runtime == "declarative" ? string.IsNullOrEmpty(Entry) && Ui != null :
                (HasProcess || HasDsp) && Ui == null && Entry != null &&
                (HasProcess ? Path.GetExtension(Entry).ToLowerInvariant() is ".exe" or ".ps1" or ".py" or ".js" or ".mjs" :
                    Entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            && (Interpreter == null || HasProcess && Entry!.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) &&
                Interpreter is "powershell" or "pwsh")
            && (Runtime == "hybrid" ? DspEntry?.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) == true : DspEntry == null)
            && Permissions is { Length: > 0 and <= 64 } && Nodes is { Length: <= 256 });
        var expected = new HashSet<string>();
        var keys = new HashSet<string>();
        foreach (var n in Nodes)
        {
            Check(n != null && Identifier(n.Id) && keys.Add(n.Id) && Label(n.Name) && (n.Names == null || n.Names.Values.All(Label)));
            Check(n.Kind == "audio_dsp" ? HasDsp && !expected.Contains(n.Kind) :
                HasProcess && n.Kind is "audio_sink" or "audio_source" or "automation_trigger" or "automation_action" or "automation_condition");
            Check(n.Automation == null || n.Kind == "audio_dsp" && n.Automation.Length <= 256 && n.Automation.All(a => a != null && a.Valid()));
            Check((!n.Public || n.Kind == "automation_action" && Permissions.Contains("plugins.connect")) &&
                (!n.PreFader || n.Kind == "audio_sink") &&
                (!n.Internal || n.Kind == "audio_sink"));
            if (n.Parameter != null || n.Parameters != null)
            {
                Check(n.Kind is "automation_action" or "automation_trigger" &&
                    (n.Parameters == null || n.Kind == "automation_action" && n.Parameter == null && n.Parameters.Length is >= 1 and <= 128));
                var names = new HashSet<string>();
                foreach (var field in n.Fields)
                {
                    Check(field != null && names.Add(field.Key));
                    field.Validate();
                }
            }
            expected.Add(n.Kind);
        }
        Check(HasDsp == expected.Contains("audio_dsp"));
        if (HasDsp && Permissions.Contains("audio.capture")) expected.Add("audio.capture");
        if (HasProcess || Ui != null)
            foreach (string p in Permissions)
                if (p is "control" or "audio.capture" or "control.read" or "control.write" or "ui.page" or "ui.modify_existing" or "ui.visuals" or "audio.analysis" or "osd.show" or "events.subscribe" ||
                    HasProcess && p is "audio.apps" or "audio.background" or "plugins.connect" or "ui.shell")
                    expected.Add(p);
        Check(!expected.Contains("audio.apps") || expected.Contains("audio_sink") && expected.Contains("audio.analysis"));
        Check(!expected.Contains("control") || !expected.Overlaps(["control.read", "control.write"]));
        if (DriverInstaller is { } installer)
        {
            Check((Driver == null || Installer == null) && expected.Contains("audio_sink") && installer.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !installer.Equals(Entry, StringComparison.OrdinalIgnoreCase));
            expected.Add("driver_installer");
        }
        Check(Permissions.Length == expected.Count && expected.SetEquals(Permissions));
        Ui?.Validate(this);
        keys.Clear();
        Check(SettingsSchema == null || SettingsSchema.Length <= 256);
        foreach (var field in SettingsSchema ?? [])
        {
            Check(field != null && keys.Add(field.Key));
            field.Validate();
        }
    }
}

internal sealed record PluginRoute(string[] Outputs, int Volume, bool Muted, Dictionary<string, MirrorGainState> Gains);
internal sealed record PluginState
{
    public string? Approval { get; set; }
    public string? SourceDirectory { get; set; }
    public bool WatchSource { get; set; }
    [JsonIgnore] // A separate marker keeps v1 state readable by older hosts.
    public bool VersionLocked { get; set; }
    public bool Tripped { get; set; }
    public string? LastError { get; set; }
    public Dictionary<string, string> Settings { get; init; } = [];
    public Dictionary<string, string>? Parameters { get; set; }
    public Dictionary<string, PluginNavPreference>? Navigation { get; set; }
    public Dictionary<string, PluginRoute> Sources { get; init; } = [];
    public Dictionary<string, MirrorGainState> Outputs { get; init; } = [];
    public string? Target { get; set; }
    public string? Edge { get; set; }
    public int DspOrder { get; set; }
    public PluginEffect[]? Instances { get; set; }
    public bool DspBypass { get; set; }
    public Dictionary<string, Dictionary<string,string>>? ViewState { get; set; }
}

internal sealed record PluginFrame(string Type, string? Token = null, int Api = 1, string? Node = null,
    string? Stream = null, string? Map = null, string? Signal = null, string? Value = null,
    string? Id = null, bool Ok = false, string? Text = null, string? Verb = null, string[]? Args = null,
    Dictionary<string, string>? Settings = null, string? Data = null, string[]? Nodes = null, JsonElement? Ui = null,
    PluginCapabilities? Capabilities = null, string? Format = null, JsonElement? Payload = null,
    Dictionary<string, string>? Parameters = null, string? Language = null, string? Edition = null, string? Version = null, string? Theme = null, string? Accent = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginField[]))]
[JsonSerializable(typeof(PluginNavPatch))]
[JsonSerializable(typeof(PluginFrame))]
[JsonSerializable(typeof(PluginState))]
[JsonSerializable(typeof(PluginPreferences[]))]
[JsonSerializable(typeof(PluginEvent))]
[JsonSerializable(typeof(PluginWrite))]
[JsonSerializable(typeof(PluginStatus))]
[JsonSerializable(typeof(PluginRule[]))]
[JsonSerializable(typeof(PluginApp[]))]
[JsonSerializable(typeof(GroupResult))]
[JsonSerializable(typeof(PluginGroupResult))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(PluginEnvelope[]))]
[JsonSerializable(typeof(PluginEffect[]))]
[JsonSerializable(typeof(PluginDspInfo))]
[JsonSerializable(typeof(PluginTarget[]))]
[JsonSerializable(typeof(PluginPreset[]))]
[JsonSerializable(typeof(float[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(MirrorGainState))]
[JsonSerializable(typeof(PluginMicMute))]
[JsonSerializable(typeof(PluginRuleDetail))]
[JsonSerializable(typeof(SonicRoute.Core.ExecutionHistoryEntry[]))]
[JsonSerializable(typeof(PluginAutoRestoreEntry[]))]
[JsonSerializable(typeof(AudioDiagnostics.DiagnosticsSnapshot))]
[JsonSerializable(typeof(PluginHotkeyInfo[]))]
[JsonSerializable(typeof(PluginStreamMeta))]
[JsonSerializable(typeof(PluginPeerInfo[]))]
[JsonSerializable(typeof(PluginPeerDetail))]
[JsonSerializable(typeof(PluginViewport))]
#if SONICROUTE_PHONE
[JsonSerializable(typeof(PluginBluetoothStatus))]
[JsonSerializable(typeof(PluginAirPlayStatus))]
[JsonSerializable(typeof(PluginWindowsLinkStatus))]
[JsonSerializable(typeof(PluginPhoneOutput[]))]
#endif
internal sealed partial class PluginJson : JsonSerializerContext;
