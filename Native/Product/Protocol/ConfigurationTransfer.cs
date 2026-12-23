using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product.Views;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product;

internal sealed class ConfigurationFormatException : Exception { }

internal static partial class ConfigurationTransfer
{
    internal const string Extension = "srconfig";
    internal const string Filter = "SonicRoute (*.srconfig)|*.srconfig|JSON (*.json)|*.json";
    private const string Format = "SonicRoute.Configuration";
    private const int Version = 2;
    private const long MaxBytes = 64L * 1024 * 1024;
    private const long MaxArchiveBytes = MaxBytes + 2L * (4L * ((ThemeBackgroundResources.MaxFileBytes + 2) / 3));
    private const string PlaybackFile = "playback-outputs.json";

    internal sealed record Prepared(byte[] Source, AppConfig Settings, List<AutoRule>? Rules, int ScriptRules,
        Dictionary<string, SavedPlaybackSelection>? Playback, Dictionary<string, byte[]>? Languages,
        Dictionary<string, byte[]> Icons, Dictionary<Guid, byte[]> Backgrounds, bool HasUnsupportedSection)
    {
#if SONICROUTE_PLUGINS
        internal PluginPreferences[]? Plugins { get; init; }
#endif
#if SONICROUTE_PHONE
        internal byte[]? AndroidAudio { get; init; }
        internal AndroidPhoneStore.TransferLibrary? AndroidPhones { get; init; }
#endif
    }

    internal static void Export(string path, AppConfig settings, Dictionary<string, byte[]> sections)
    {
        string full = Path.GetFullPath(path);
        string root = Path.TrimEndingDirectorySeparator(AppDataRoot.DirectoryPath) + Path.DirectorySeparatorChar;
        ConfigurationFiles.RejectLinks(full);
        if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select an export destination outside the active configuration folder.");

        settings.NormalizeCollections();
        settings.AdditionalFields?.Remove("AutoRules");
        settings.LastUpdateCheckUtc = default;
        settings.AutoStart = settings.AutoStartStore = false;
        settings.AirPlayRequireCode = true;
        var icons = AppIconFiles.ExportAssets(settings);
        var backgrounds = new Dictionary<Guid, byte[]>();
        foreach (bool shared in new[] { false, true })
        {
            if (BackgroundId(settings, shared) is { } id)
            {
                if (backgrounds.ContainsKey(id)) continue;
                if (ReadBackground(id) is { } image) { backgrounds.Add(id, image); continue; }
            }
            SetBackground(settings, shared, null);
        }

        sections.Add("Settings", ConfigService.SerializeTransferConfig(settings));
        sections.Add("Automation", AutoRuleStore.CaptureTransfer());
        sections.Add("Playback", SavedPlaybackStore.CaptureTransfer());
        ConfigurationFiles.WriteAtomic(full, stream =>
        {
            using var writer = new Utf8JsonWriter(stream, new() { Indented = true });
            writer.WriteStartObject();
            writer.WriteString("Format", Format);
            writer.WriteNumber("Version", Version);
            foreach (var (key, value) in sections)
            {
                writer.WritePropertyName(key);
                writer.WriteRawValue(value);
            }
            writer.WriteStartObject("Languages");
            foreach (var (key, value) in ReadLanguages())
            {
                writer.WritePropertyName(key);
                writer.WriteRawValue(value);
            }
            writer.WriteEndObject();
            writer.WriteStartObject("AppIconAssets");
            foreach (var (key, value) in icons) writer.WriteString(key, value);
            writer.WriteEndObject();
            writer.WriteStartObject("ThemeBackgroundAssets");
            foreach (var (key, value) in backgrounds) writer.WriteBase64String(key.ToString("N"), value);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            if (stream.Length > MaxArchiveBytes) throw new InvalidDataException("Configuration backup is too large.");
        });
    }

    internal static Prepared Read(string path) => Parse(ReadBytes(path, MaxArchiveBytes));

    private static byte[] ReadBytes(string path, long limit = MaxBytes)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length <= 0 || input.Length > limit) throw new InvalidDataException("Invalid configuration file size.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Configuration file changed while reading.");
        return bytes;
    }

    private static Prepared Parse(byte[] bytes)
    {
        using var document = JsonDocument.Parse(WithoutBom(bytes));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a configuration object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in root.EnumerateObject())
            if (!names.Add(field.Name)) throw new JsonException("Duplicate configuration section.");

        bool portable = root.TryGetProperty("Format", out var format);
        int number = 0;
        if (portable && (format.ValueKind != JsonValueKind.String || format.GetString() != Format ||
            !root.TryGetProperty("Version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out number) || number is not (1 or Version))) throw new ConfigurationFormatException();
        if (number < Version && bytes.LongLength > MaxBytes) throw new InvalidDataException("Configuration backup is too large.");

        AppConfig settings = ConfigService.ReadTransferConfig(portable ? root.GetProperty("Settings") : root);
        if (!portable && names.Count == (settings.AdditionalFields?.Count ?? 0))
            throw new JsonException("No SonicRoute settings were found.");
        // Reject values that cannot be written back by the actual settings contract.
        _ = ConfigService.SerializeTransferConfig(settings);
        List<AutoRule>? rules = root.TryGetProperty(portable ? "Automation" : "AutoRules", out var ruleData)
            ? AutoRuleStore.ReadTransfer(ruleData) : null;
        var playback = portable && root.TryGetProperty("Playback", out var outputs)
            ? SavedPlaybackStore.ReadTransfer(outputs) : null;
        var languages = portable && root.TryGetProperty("Languages", out var translations)
            ? ValidateLanguages(translations) : null;

        var icons = AppIconFiles.ReadImportAssets(root, settings).ToDictionary(StringComparer.Ordinal);
        if (portable && settings.AppIcons.Values.Any(name => !icons.ContainsKey(name)))
            throw new JsonException("A required application icon is missing.");
        var backgrounds = number == Version ? ReadBackgrounds(root, settings) : [];
        int executableRules = rules == null ? 0 : ScriptRuleIds(rules).Count;
        var result = new Prepared(bytes, settings, rules, executableRules, playback, languages, icons, backgrounds,
            portable && HasUnsupportedSections(root));
#if SONICROUTE_PHONE
        if (portable && root.TryGetProperty("AndroidAudio", out var androidAudio))
            result = result with { AndroidAudio = AndroidAudioSettingsStore.ValidateTransfer(androidAudio, AndroidAudioPath) };
        if (portable && root.TryGetProperty("AndroidPhones", out var androidPhones))
            result = result with { AndroidPhones = AndroidPhoneStore.ReadTransfer(androidPhones) };
#endif
#if SONICROUTE_PLUGINS
        if (portable && root.TryGetProperty("Plugins", out var plugins))
            result = result with { Plugins = plugins.Deserialize(PluginJson.Default.PluginPreferencesArray) ?? throw new JsonException() };
#endif
        if (portable) ValidateEditionSections(root);
        return result;
    }

    private static bool HasUnsupportedSections(JsonElement root)
    {
#if !SONICROUTE_PHONE
        if (root.TryGetProperty("AndroidAudio", out _) || root.TryGetProperty("AndroidPhones", out _)) return true;
#endif
#if !SONICROUTE_PHONE
        if (root.TryGetProperty("WindowsLink", out _)) return true;
#endif
#if !SONICROUTE_PLUGINS
        if (root.TryGetProperty("Plugins", out _)) return true;
#endif
        return false;
    }

    static partial void ValidateEditionSections(JsonElement root);
    static partial void AddEditionChanges(JsonElement root, Dictionary<string, byte[]?> replacements);

    internal static void Stage(Prepared source, string id)
    {
        string path = StagedPath(id);
        Directory.CreateDirectory(ConfigurationFiles.BackupDirectory);
        ConfigurationFiles.WriteAtomic(path, output =>
        {
#if SONICROUTE_PLUGINS
            if (source.Plugins != null) { output.Write(source.Source); return; }
#endif
            using var json = JsonDocument.Parse(WithoutBom(source.Source));
            if (!json.RootElement.TryGetProperty("Plugins", out _)) { output.Write(source.Source); return; }
            using var writer = new Utf8JsonWriter(output);
            writer.WriteStartObject();
            foreach (var field in json.RootElement.EnumerateObject()) if (field.Name != "Plugins") field.WriteTo(writer);
            writer.WriteEndObject();
        });
    }

    internal static void Discard(string id)
    {
        try { File.Delete(StagedPath(id)); }
        catch (Exception error) { ExceptionDiagnostics.Record("Config.Transfer.StageCleanup", error); }
    }

    private static string StagedPath(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid configuration restore ID.");
        string path = Path.Combine(ConfigurationFiles.BackupDirectory, "import-" + id + ".json");
        ConfigurationFiles.RejectLinks(path);
        return path;
    }

    internal static string Apply(string id, bool allowScriptRules)
    {
        try { return ApplyPrepared(Read(StagedPath(id)), allowScriptRules); }
        finally { Discard(id); }
    }

    internal static string ApplyPrepared(Prepared source, bool allowScriptRules)
    {
        var replacements = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        var settings = source.Settings.Snapshot();
        if (File.Exists(ConfigService.ConfigPath) || File.Exists(ConfigService.BackupPath))
        {
            AppConfig local = ReadLocalSettings();
            settings.AutoStart = local.AutoStart;
            settings.AutoStartStore = local.AutoStartStore;
            settings.AirPlayRequireCode = local.AirPlayRequireCode;
            settings.LastUpdateCheckUtc = local.LastUpdateCheckUtc;
        }
        else
        {
            settings.AutoStart = settings.AutoStartStore = false;
            settings.AirPlayRequireCode = true;
            settings.LastUpdateCheckUtc = default;
        }

        // A historical raw config can reference an icon in this profile without embedding it.
        foreach (var (app, name) in settings.AppIcons.ToArray())
        {
            if (source.Icons.ContainsKey(name)) continue;
            try { AppIconFiles.ReadPng(name); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { settings.AppIcons.Remove(app); }
        }
        foreach (var (name, icon) in source.Icons) replacements.Add("Icons/" + name, icon);
        var restoredImages = new Dictionary<Guid, Guid>();
        foreach (bool shared in new[] { false, true })
        {
            if (BackgroundId(settings, shared) is not { } original)
            {
                SetBackground(settings, shared, null);
                continue;
            }
            if (source.Backgrounds.TryGetValue(original, out byte[]? image))
            {
                // A local settings backup may still use the original GUID.
                if (!restoredImages.TryGetValue(original, out var restored))
                {
                    restoredImages.Add(original, restored = Guid.NewGuid());
                    replacements.Add(ThemeBackgroundResources.FolderName + "/" + ThemeBackgroundResources.FileName(restored), image);
                }
                SetBackground(settings, shared, restored);
            }
            else if (ReadBackground(original) == null) SetBackground(settings, shared, null);
        }

        if (source.Rules is { } rules)
        {
            var restored = rules.Select(rule => rule.Clone()).ToList();
            var unsafeIds = allowScriptRules ? null : ScriptRuleIds(restored);
            foreach (var rule in restored)
                if (unsafeIds?.Contains(rule.Id) == true) rule.Enabled = false;
            ReplaceJsonDirectory(replacements, "Automation", AutoRuleStore.SerializeTransfer(restored));
        }
#if SONICROUTE_PLUGINS
        if (source.Plugins != null) PluginPreferences.Restore(source.Plugins, replacements);
#endif
        if (source.Playback != null) replacements.Add(PlaybackFile, SavedPlaybackStore.SerializeTransfer(source.Playback));
        if (source.Languages != null) ReplaceJsonDirectory(replacements, "Lang", source.Languages);
#if SONICROUTE_PHONE
        if (source.AndroidAudio != null)
        {
            using var audio = JsonDocument.Parse(source.AndroidAudio);
            replacements.Add("android-audio.json", AndroidAudioSettingsStore.ApplyTransfer(audio.RootElement, AndroidAudioPath));
        }
        if (source.AndroidPhones != null)
            replacements.Add("android-phone.json", AndroidPhoneStore.ApplyTransfer(source.AndroidPhones, AndroidPhonePath));
#endif
        using (var json = JsonDocument.Parse(WithoutBom(source.Source)))
            if (json.RootElement.TryGetProperty("Format", out _))
                AddEditionChanges(json.RootElement, replacements);
        replacements.Add("config.json", ConfigService.SerializeTransferConfig(settings));
        return ConfigurationFiles.Apply(replacements);
    }

    private static ReadOnlyMemory<byte> WithoutBom(byte[] bytes) =>
        bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? bytes.AsMemory(3) : bytes;

    internal static AppConfig ReadLocalSettings()
    {
        foreach (string path in new[] { ConfigService.ConfigPath, ConfigService.BackupPath })
        {
            if (!File.Exists(path)) continue;
            ConfigurationFiles.RejectLinks(path);
            try
            {
                using var json = JsonDocument.Parse(WithoutBom(ReadBytes(path)));
                return ConfigService.ReadTransferConfig(json.RootElement);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            { ExceptionDiagnostics.Record("Config.Transfer.LocalSettings", error); }
        }
        return new AppConfig();
    }

    // The editions share a profile but use different instance mutexes. Reserve the
    // siblings during cold replacement so no owner can retain and resave old state.
    internal sealed class ProfileLease : IDisposable
    {
        private readonly List<Mutex> _siblings = [];

        internal static ProfileLease? TryAcquire()
        {
            var lease = new ProfileLease();
            bool acquired = false;
            try
            {
                AppRuntimeIdentity[] identities =
                [
                    new(false, false, "Full"), new(false, false, "Lite"), new(false, true, "Legacy"),
                    new(true, false, "Full"), new(true, false, "Lite")
                ];
                foreach (var identity in identities)
                {
                    if (identity.MutexName == AppRuntimeIdentity.Current.MutexName) continue;
                    // The product's normal entry point tests whether the named object exists.
                    var mutex = new Mutex(initiallyOwned: false, identity.MutexName, out bool created);
                    if (!created) { mutex.Dispose(); return null; }
                    lease._siblings.Add(mutex);
                }
                acquired = true;
                return lease;
            }
            finally { if (!acquired) lease.Dispose(); }
        }

        public void Dispose()
        {
            foreach (var mutex in _siblings) mutex.Dispose();
        }
    }

    private static HashSet<string> ScriptRuleIds(IReadOnlyList<AutoRule> rules)
    {
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unsafeIds = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        foreach (var rule in rules)
        {
            foreach (var step in rule.CloneSteps())
            {
                if ((step.Action is AutoRuleAction.LaunchProgram or AutoRuleAction.RunPowerShell or AutoRuleAction.Plugin) && unsafeIds.Add(rule.Id))
                    queue.Enqueue(rule.Id);
                if (step.Action != AutoRuleAction.ExecuteRule) continue;
                if (!dependents.TryGetValue(step.TargetRuleId, out var parents)) dependents.Add(step.TargetRuleId, parents = []);
                parents.Add(rule.Id);
            }
        }
        while (queue.TryDequeue(out var id))
        {
            if (!dependents.TryGetValue(id, out var parents)) continue;
            foreach (string parent in parents)
                if (unsafeIds.Add(parent)) queue.Enqueue(parent);
        }
        return unsafeIds;
    }

    private static IEnumerable<string> JsonFiles(string section)
    {
        string path = Path.Combine(AppDataRoot.DirectoryPath, section);
        ConfigurationFiles.RejectLinks(path);
        if (!Directory.Exists(path)) return [];
        return Directory.EnumerateFiles(path, "*.json").OrderBy(file => file, StringComparer.OrdinalIgnoreCase);
    }

    private static void ReplaceJsonDirectory(Dictionary<string, byte[]?> changes, string section, Dictionary<string, byte[]> next)
    {
        foreach (string path in JsonFiles(section)) changes.Add(section + "/" + Path.GetFileName(path), null);
        foreach (var (filename, bytes) in next) changes[section + "/" + filename] = bytes;
    }

    private static Dictionary<string, byte[]> ReadLanguages()
    {
        var languages = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in JsonFiles("Lang"))
        {
            string code = Path.GetFileNameWithoutExtension(path);
            ConfigurationFiles.RejectLinks(path);
            using var json = JsonDocument.Parse(WithoutBom(ReadBytes(path)));
            languages.Add(code, ValidateLanguage(code, json.RootElement));
        }
        return languages;
    }

    private static Dictionary<string, byte[]> ValidateLanguages(JsonElement translations)
    {
        if (translations.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid language overrides.");
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in translations.EnumerateObject())
            if (!result.TryAdd(language.Name + ".json", ValidateLanguage(language.Name, language.Value)))
                throw new JsonException("Duplicate language override.");
        return result;
    }

    private static Guid? BackgroundId(AppConfig settings, bool shared) =>
        Guid.TryParseExact(shared ? settings.SharedBackgroundImage : settings.MainBackgroundImage, "N", out var id) ? id : null;

    private static void SetBackground(AppConfig settings, bool shared, Guid? id)
    {
        if (shared)
        {
            settings.SharedBackgroundImage = id?.ToString("N");
            if (id == null)
            {
                settings.SharedBackgroundPosition = default;
                settings.SharedBackgroundPanelPositions = default;
            }
        }
        else
        {
            settings.MainBackgroundImage = id?.ToString("N");
            if (id == null) settings.MainBackgroundPosition = default;
        }
    }

    private static byte[]? ReadBackground(Guid id)
    {
        string path = ThemeBackgroundResources.PathFor(id);
        ConfigurationFiles.RejectLinks(path);
        try
        {
            byte[] image = ReadBytes(path, ThemeBackgroundResources.MaxFileBytes);
            return WicBackgroundImage.IsValid(image) ? image : null;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        { return null; }
    }

    private static Dictionary<Guid, byte[]> ReadBackgrounds(JsonElement root, AppConfig settings)
    {
        if (!root.TryGetProperty("ThemeBackgroundAssets", out var assets) || assets.ValueKind != JsonValueKind.Object)
            throw new JsonException("Invalid theme background archive.");
        var expected = new HashSet<Guid>();
        if (BackgroundId(settings, false) is { } main) expected.Add(main);
        if (BackgroundId(settings, true) is { } shared) expected.Add(shared);
        var result = new Dictionary<Guid, byte[]>();
        foreach (var entry in assets.EnumerateObject())
        {
            if (!Guid.TryParseExact(entry.Name, "N", out var id) || !expected.Remove(id) ||
                entry.Value.ValueKind != JsonValueKind.String || !entry.Value.TryGetBytesFromBase64(out var image) ||
                image.Length is 0 or > ThemeBackgroundResources.MaxFileBytes || !WicBackgroundImage.IsValid(image))
                throw new JsonException("Invalid theme background image.");
            result.Add(id, image);
        }
        if (expected.Count != 0) throw new JsonException("A required theme background image is missing.");
        return result;
    }

    private static byte[] ValidateLanguage(string code, JsonElement json)
    {
        if (!LanguageFiles.IsValidCode(code) || json.ValueKind != JsonValueKind.Object)
            throw new JsonException("Invalid language override.");
        var phrases = LanguageFiles.Read(json.GetRawText());
        if (phrases == null || phrases.Values.Any(value => value == null)) throw new JsonException("Invalid language override.");
        return System.Text.Encoding.UTF8.GetBytes(LanguageFiles.Serialize(phrases));
    }

#if SONICROUTE_PHONE
    internal static string AndroidAudioPath => Path.Combine(AppDataRoot.DirectoryPath, "android-audio.json");
    internal static string AndroidPhonePath => Path.Combine(AppDataRoot.DirectoryPath, "android-phone.json");
#endif
}
