using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace SonicRoute
{
    /// <summary>
    /// Multi-language localization.
    /// 语言数据按语言独立存放：嵌入资源 Resources/Lang/*.json（9 语言，内置）；
    /// 支持实验设置「导入语言」加载外置语言文件（%LocalAppData%\SonicRoute\Lang\{code}.json，优先于内置），
    /// 外置文件可含特殊键 Lang.Code / Lang.NativeName（自定义语言显示名）。
    /// XAML 用 {Binding [key], Source={x:Static local:L10n.Instance}}，代码用 L10n.T("key")。
    /// 只加载当前语言 + zh-CN 回退表；语言更改/导入即时生效。
    /// </summary>
    public sealed class L10n : INotifyPropertyChanged
    {
        public static L10n Instance { get; } = new();
        private static readonly object CacheGate = new();
        private static string _currentLanguage = "zh-CN";
        public static string CurrentLanguage => Volatile.Read(ref _currentLanguage);

        private static readonly (string Code, string NativeName)[] BuiltinLanguages =
        {
            ("zh-CN", "中文"), ("zh-TW", "繁體中文"), ("en-US", "English"), ("ja-JP", "日本語"),
            ("ko-KR", "한국어"), ("fr-FR", "Français"), ("de-DE", "Deutsch"), ("es-ES", "Español"),
            ("ru-RU", "Русский"),
        };

        /// <summary>支持的 语言代码 → 原生名称：内置 9 语言 + 外置语言目录中的自定义语言。</summary>
        private static (string Code, string NativeName)[]? _supported;
        public static (string Code, string NativeName)[] SupportedLanguages
        {
            get { lock (CacheGate) return _supported ??= BuildSupported(); }
        }

        public string this[string key]
        {
            get
            {
                var tables = GetTables();
                return tables.Active.TryGetValue(key, out var value) ? value
                    : tables.Fallback.TryGetValue(key, out var fallback) ? fallback : key;
            }
        }

        public void SetLanguage(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang)) lang = "zh-CN";
            // 未知 code（如附加语言文件被删 / 配置残留 / 换机器）回退 zh-CN
            lock (CacheGate)
            {
                lang = ResolveLanguage(lang);
                if (CurrentLanguage == lang) return;
                Volatile.Write(ref _currentLanguage, lang);
                Volatile.Write(ref _tables, null);
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public static string T(string key) => Instance[key];

        private sealed record LanguageTables(Dictionary<string, string> Active, Dictionary<string, string> Fallback);
        private static LanguageTables? _tables;

        private static LanguageTables GetTables()
        {
            if (Volatile.Read(ref _tables) is { } cached) return cached;
            lock (CacheGate)
            {
                if (_tables is { } current) return current;
                string code = CurrentLanguage;
                var active = LoadLang(code);
                var tables = new LanguageTables(active, code == "zh-CN" ? active : LoadLang("zh-CN"));
                Volatile.Write(ref _tables, tables);
                return tables;
            }
        }

        private static string ResolveLanguage(string code) => SupportedLanguages
            .FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)).Code ?? "zh-CN";

        private static void ResetLanguageCache()
        {
            _supported = null;
            _extIndexBuilt = false;
            Volatile.Write(ref _tables, null);
        }

        /// <summary>外置语言目录：%LocalAppData%\SonicRoute\Lang（导入语言文件存放处，优先于内置）。</summary>
        public static string ExternalLangDir => Path.Combine(
            SonicRoute.Core.AppDataRoot.DirectoryPath, "Lang");

        // 外置语言统一索引（v1.15 起）：一次扫描构建，BuildSupported / LoadLang / ListCustomLanguages /
        // RestoreBuiltinLanguages 共用，避免对同一目录重复 GetFiles + 反序列化。
        // 附加语言（带 Lang.Custom 非空）语义：Lang.Custom 存储自定义语言名称，有值 → 直接应用该名称
        // （优先级高于 Lang.NativeName）、不显示在自定义语言 UI、且不管文件名是什么都不替换原本的 9 个
        // 内置语言（作为独立附加语言加入下拉框，文件名撞内置 code 时用内部码 code# 区分）。
        private sealed class LangFileEntry
        {
            public required string FileCode { get; init; }   // 文件名 code（实际文件）
            public required string Native { get; init; }     // 显示名：NativeName（附加语言 = Lang.Custom 值）
            public string? CustomName { get; init; }         // 非 null = 附加语言（Lang.Custom 非空）
        }

        private static bool _extIndexBuilt;
        private static readonly List<LangFileEntry> _extEntries = new();              // 外置目录全部语言
        private static readonly Dictionary<string, string> _customLangFileMap = new(); // 附加语言：内部码 → 文件 code
        private static readonly HashSet<string> _customLangCodes = new();              // 附加语言：文件 code（含内置名）
        private static readonly HashSet<string> _builtinCodes = new(
            BuiltinLanguages.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);  // 内置 code（忽略大小写）

        /// <summary>惰性扫描外置目录一次，构建统一索引（附加语言 + 普通自定义/覆盖语言）。</summary>
        private static void EnsureExtIndex()
        {
            if (_extIndexBuilt) return;
            _extIndexBuilt = true;
            _extEntries.Clear();
            _customLangFileMap.Clear();
            _customLangCodes.Clear();
            try
            {
                if (!Directory.Exists(ExternalLangDir)) return;
                foreach (var f in Directory.GetFiles(ExternalLangDir, "*.json"))
                {
                    var code = Path.GetFileNameWithoutExtension(f);
                    if (!LanguageFiles.IsValidCode(code)) continue;
                    code = BuiltinLanguages.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)).Code ?? code;
                    try
                    {
                        using var fs = File.OpenRead(f);
                        var d = LanguageFiles.Read(fs);
                        if (d == null) continue;
                        string native = code;
                        if (d.TryGetValue("Lang.NativeName", out var nn) && !string.IsNullOrWhiteSpace(nn))
                            native = nn.Trim();
                        string? custom = null;
                        if (d.TryGetValue("Lang.Custom", out var ct) && !string.IsNullOrWhiteSpace(ct?.Trim()))
                            custom = ct.Trim();
                        _extEntries.Add(new LangFileEntry { FileCode = code, Native = native, CustomName = custom });
                        if (custom != null)
                        {
                            var addCode = _builtinCodes.Contains(code) ? code + "#" : code;
                            _customLangFileMap[addCode] = code;
                            _customLangCodes.Add(code);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>加载单个语言表：外置文件优先（带 Lang.Custom 的外置文件不覆盖内置语言，仅作附加语言），其次嵌入资源；失败返回空表（由索引器回退 zh-CN）。</summary>
        private static Dictionary<string, string> LoadLang(string lang)
        {
            try
            {
                EnsureExtIndex();
                // 附加语言（带 Lang.Custom 非空）：走内部码映射，加载其自身文件内容
                if (_customLangFileMap.TryGetValue(lang, out var fc))
                {
                    var p = Path.Combine(ExternalLangDir, fc + ".json");
                    if (File.Exists(p))
                        using (var fs = File.OpenRead(p))
                            return ParseLangJson(fs);
                    return new Dictionary<string, string>();
                }
                var table = TranslationEntries(ReadBuiltin(lang));
                var ext = Path.Combine(ExternalLangDir, lang + ".json");
                // 带 Lang.Custom 的同名外置文件不覆盖内置语言内容（仅作为附加语言存在于下拉框）
                if (File.Exists(ext) && !_customLangCodes.Contains(lang))
                {
                    try
                    {
                        using var fs = File.OpenRead(ext);
                        foreach (var entry in ParseLangJson(fs))
                            table[entry.Key] = entry.Value;
                    }
                    catch { /* 损坏的覆盖回退内置同语言。 */ }
                }
                return table;
            }
            catch { }
            return new Dictionary<string, string>();
        }

        private static Dictionary<string, string>? ReadBuiltin(string code)
        {
            var assembly = typeof(L10n).Assembly;
#if SONICROUTE_NATIVE_PC
            using var source = assembly.GetManifestResourceStream("SonicRoute.Resources.Lang.zip");
            if (source == null) return null;
            using var archive = new System.IO.Compression.ZipArchive(source);
            using var stream = archive.GetEntry(code + ".json")?.Open();
#else
            using var stream = assembly.GetManifestResourceStream("SonicRoute.Resources.Lang." + code + ".json");
#endif
            var entries = stream == null ? null : LanguageFiles.Read(stream);
#if SONICROUTE_NATIVE_PC && SONICROUTE_PHONE
            using var windows = assembly.GetManifestResourceStream("SonicRoute.Resources.WindowsLink." + code + ".json");
            if (windows != null && LanguageFiles.Read(windows) is { } windowsEntries)
            {
                entries ??= new Dictionary<string, string>();
                foreach (var entry in windowsEntries) entries[entry.Key] = entry.Value;
            }
            using var bluetooth = assembly.GetManifestResourceStream("SonicRoute.Resources.Bluetooth." + code + ".json");
            if (bluetooth != null && LanguageFiles.Read(bluetooth) is { } bluetoothEntries)
            {
                entries ??= new Dictionary<string, string>();
                foreach (var entry in bluetoothEntries) entries[entry.Key] = entry.Value;
            }
#endif
            return entries;
        }

        private static Dictionary<string, string> ParseLangJson(Stream s) => TranslationEntries(LanguageFiles.Read(s));

        private static Dictionary<string, string> TranslationEntries(Dictionary<string, string>? entries)
        {
            var dict = entries ?? new Dictionary<string, string>();
            dict.Remove("Lang.Code");
            dict.Remove("Lang.NativeName");
            dict.Remove("Lang.Custom");
            foreach (var key in dict.Where(pair => pair.Value == null).Select(pair => pair.Key).ToArray()) dict.Remove(key);
            return dict;
        }

        private static (string Code, string NativeName)[] BuildSupported()
        {
            EnsureExtIndex();
            var list = new List<(string Code, string NativeName)>(BuiltinLanguages);
            foreach (var e in _extEntries)
            {
                if (e.CustomName != null)
                {
                    // 附加语言：不替换内置 9 语言，显示名 = Lang.Custom（优先级高），文件名撞内置 code 用 code# 区分
                    var addCode = _builtinCodes.Contains(e.FileCode) ? e.FileCode + "#" : e.FileCode;
                    list.Add((addCode, e.CustomName));
                    continue;
                }
                if (_builtinCodes.Contains(e.FileCode)) continue; // 覆盖内置：列表保持内置项（内容加载时外置优先）
                list.Add((e.FileCode, e.Native));
            }
            return list.ToArray();
        }

        /// <summary>实验设置-导出语言：把内置 9 语言 json 写入目标文件夹（含 Lang.Code/Lang.NativeName 特殊键，可编辑后导入）。</summary>
        public static bool ExportBuiltinLanguages(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                foreach (var (code, native) in BuiltinLanguages)
                {
                    var d = ReadBuiltin(code);
                    if (d == null) return false;
                    d["Lang.Code"] = code;
                    d["Lang.NativeName"] = native;
                    LanguageFiles.WriteAtomic(Path.Combine(dir, code + ".json"),
                        LanguageFiles.Serialize(d));
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>内置 zh-CN 键集（用于导入语言时的键覆盖率校验，缓存一次）。</summary>
        private static HashSet<string>? _zhKeys;
        private static HashSet<string> ZhKeys => _zhKeys ??= LoadZhKeys();

        private static HashSet<string> LoadZhKeys()
        {
            try { return new HashSet<string>(TranslationEntries(ReadBuiltin("zh-CN")).Keys); }
            catch { return new HashSet<string>(); }
        }

        /// <summary>实验设置-导入语言：从 json 读取语言代码（Lang.Code，缺省用文件名）写入外置目录。
        /// 原子写入：先写唯一临时文件（不匹配 *.json 扫描）再 Replace/Move，目标要么旧要么新，不会出现半成品。
        /// 返回键覆盖率 CoveragePct（导入文件键数 / 内置 zh-CN 键数，用于缺失键警告）。</summary>
        public static (bool Ok, string Code, int CoveragePct) ImportLanguageFile(string file)
        {
            return LanguageFiles.Import(file, ExternalLangDir, ZhKeys, BuiltinLanguages.Select(x => x.Code));
        }

        /// <summary>导入语言后即时生效（无需重启）：重建外置语言索引、语言列表与语言表缓存并切到目标语言，触发全量绑定刷新。</summary>
        public void ApplyImportedLanguage(string code)
        {
            lock (CacheGate)
            {
                ResetLanguageCache();
                Volatile.Write(ref _currentLanguage, ResolveLanguage(code));
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        }

        /// <summary>外置目录中的自定义语言（非内置 9 语言，且不带 Lang.Custom）列表：(code, nativeName)。
        /// 带非空 Lang.Custom 的语言视为"附加语言"：直接出现在语言下拉框（显示名 = Lang.Custom），不显示在自定义语言 UI。</summary>
        public static (string Code, string NativeName)[] ListCustomLanguages()
        {
            lock (CacheGate)
            {
                EnsureExtIndex();
                return _extEntries.Where(e => !_builtinCodes.Contains(e.FileCode) && e.CustomName == null)
                    .Select(e => (e.FileCode, e.Native)).ToArray();
            }
        }

        /// <summary>重命名自定义语言显示名：写回 Lang.NativeName 并重建语言列表缓存。</summary>
        public static bool RenameCustomLanguage(string code, string newName)
        {
            try
            {
                if (!LanguageFiles.IsValidCode(code) || _builtinCodes.Contains(code) || string.IsNullOrWhiteSpace(newName)) return false;
                var path = Path.Combine(ExternalLangDir, code + ".json");
                if (!File.Exists(path)) return false;
                var d = LanguageFiles.Read(File.ReadAllText(path))
                        ?? new Dictionary<string, string>();
                d["Lang.NativeName"] = newName.Trim();
                LanguageFiles.WriteAtomic(path,
                    LanguageFiles.Serialize(d));
                lock (CacheGate) ResetLanguageCache();
                return true;
            }
            catch { return false; }
        }

        /// <summary>删除自定义语言文件（内置语言不允许删除）；若删除的是当前语言则切回 zh-CN 并刷新界面。</summary>
        public static bool DeleteCustomLanguage(string code)
        {
            try
            {
                if (!LanguageFiles.IsValidCode(code) || _builtinCodes.Contains(code)) return false;
                var path = Path.Combine(ExternalLangDir, code + ".json");
                if (!File.Exists(path)) return false;
                File.Delete(path);
                bool changed;
                lock (CacheGate)
                {
                    changed = string.Equals(CurrentLanguage, code, StringComparison.OrdinalIgnoreCase);
                    if (changed) Volatile.Write(ref _currentLanguage, "zh-CN");
                    ResetLanguageCache();
                }
                if (changed) Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs("Item[]"));
                return true;
            }
            catch { return false; }
        }

        /// <summary>打开外置语言目录（%LocalAppData%\SonicRoute\Lang，不存在则创建）。与自动化脚本文件夹共用 ShellOpen.Folder。</summary>
        public static bool OpenExternalLangDir() => Core.ShellOpen.Folder(ExternalLangDir);

        /// <summary>还原被覆盖的内置语言：删除外置目录中与内置 9 语言同名的文件（附加语言带 Lang.Custom 的除外）；自定义语言保留。返回还原数量。</summary>
        public static async Task<(bool Ok, int Restored)> RestoreBuiltinLanguagesAsync()
        {
            var result = await Task.Run(() => LanguageFiles.Restore(ExternalLangDir, BuiltinLanguages.Select(x => x.Code)));
            lock (CacheGate) ResetLanguageCache();
            return result;
        }
    }
}
