using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SonicRoute.Core.Models;

namespace SonicRoute.Core
{
    /// <summary>
    /// 自动化规则独立存储（v1.17 起）：不再存于 config.json，改为
    /// <c>%LocalAppData%\SonicRoute\Automation\</c> 目录下每条规则一个 JSON 文件。
    /// - 文件名为规则名称（自动清洗 Windows 非法文件名字符）；同名规则追加 <c>(1)</c>、<c>(2)</c>… 后缀。
    /// - 列表顺序 = 文件名排序（即按规则名称排序，稳定）。
    /// - 旧版本以 <c>{Id}.json</c> 命名的文件仍可正常加载；规则下次保存时自动改为名称命名并清理旧文件。
    /// - 文件索引与修订号缓存，保存只处理目标规则；监听外部修改后按需重新加载。
    /// - 旧版本 config.json 中的 AutoRules 字段在首次加载时自动迁移到该目录（同样按名称命名）。
    /// </summary>
    public static class AutoRuleStore
    {
        public const string SingleRuleExtension = "srrule";
        public const int MaxSingleRuleShareBytes = 256 * 1024;
        public const int MaxCooldownMs = 600_000;

        public static string RulesDir => Path.Combine(
            AppDataRoot.DirectoryPath,
            "Automation");

#if NET10_0_OR_GREATER
        private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<SonicRoute.Core.Models.AutoRule> WriteContract => PersistenceJsonContext.Default.AutoRule;
        private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<SonicRoute.Core.Models.AutoRule> ReadContract => WriteContract;
#else
        private static readonly JsonSerializerOptions WriteContract = new() { WriteIndented = true };
        private static JsonSerializerOptions? ReadContract => WriteContract;
#endif

        private static List<AutoRule>? _cache;
        private static readonly object _lock = new();
        private sealed class MutationLease : IDisposable
        {
            private readonly Mutex mutex;
            internal MutationLease()
            {
                using var sha = System.Security.Cryptography.SHA256.Create();
                string key = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(
                    Path.GetFullPath(RulesDir).ToUpperInvariant()))).Replace("-", "");
                mutex = new Mutex(false, @"Global\SonicRoute.Automation." + key);
                try
                {
                    try { if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Automation profile is busy."); }
                    catch (AbandonedMutexException) { }
                }
                catch { mutex.Dispose(); throw; }
            }
            public void Dispose()
            {
                try { mutex.ReleaseMutex(); }
                finally { mutex.Dispose(); }
            }
        }

        private sealed class Entry
        {
            internal AutoRule? Rule;
            internal string? Fingerprint;
            internal long Length, Written;
        }
        private static readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _byId = new(StringComparer.Ordinal);
        private static FileSystemWatcher? _watcher;
        private static FileSystemWatcher? _directoryWatcher;
        private static bool _rulesDirectoryExists;
        private static long _revision;
        private static long _directoryWritten;
        private static int _notificationQueued;
        public static event Action? Changed;

        /// <summary>通知未能覆盖规则目录时才需要轮询；读取本属性不访问磁盘。</summary>
        public static bool NeedsExternalChangeProbe
        {
            get { lock (_lock) return _directoryWatcher == null || (_rulesDirectoryExists && _watcher == null); }
        }

        /// <summary>系统恢复后重新建立通知句柄，失败时由应用保留轮询兜底。</summary>
        public static void RecoverMonitoring()
        {
            lock (_lock)
            {
                StopWatcher();
                StopDirectoryWatcher();
                _cache = null;
                NotifyChanged();
            }
        }

        private static void NotifyChanged()
        {
            if (Interlocked.Exchange(ref _notificationQueued, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Interlocked.Exchange(ref _notificationQueued, 0);
                try { Changed?.Invoke(); } catch { }
            });
        }

        /// <summary>由应用低频后台检查调用；缓存读取本身不再查询目录元数据。</summary>
        public static void CheckForExternalChanges()
        {
            lock (_lock)
            {
                bool exists = Directory.Exists(RulesDir);
                _rulesDirectoryExists = exists;
                EnsureDirectoryWatcher();
                long written = exists ? Directory.GetLastWriteTimeUtc(RulesDir).Ticks : 0;
                if (written != _directoryWritten || (exists && _watcher == null))
                {
                    StopWatcher(); _cache = null;
                    _directoryWritten = written;
                    NotifyChanged();
                }
            }
        }

        public static void Shutdown()
        {
            FileSystemWatcher? watcher, directoryWatcher;
            lock (_lock)
            {
                watcher = _watcher; _watcher = null;
                directoryWatcher = _directoryWatcher; _directoryWatcher = null;
                Changed = null;
            }
            // Framework's watcher disposal can wait for a callback that needs _lock.
            // Detach under the store lock, then release the existing two watchers outside it.
            watcher?.Dispose();
            directoryWatcher?.Dispose();
        }

        /// <summary>相同修订号不复制列表，供 UI 跳过未变化的规则数据。</summary>
        public static (long Revision, List<AutoRule>? Rules) ReadSnapshot(long knownRevision = -1)
        {
            lock (_lock)
            {
                EnsureLoaded();
                return (_revision, knownRevision == _revision ? null : _cache!.Select(r => r.Clone()).ToList());
            }
        }

        /// <summary>Display metadata is produced once for each saved/file-loaded rule, not every running-state refresh.</summary>
        public static (long Revision, List<AutoRule>? Rules, Dictionary<string, string>? Fingerprints) ReadDisplaySnapshot(long knownRevision = -1)
        {
            lock (_lock)
            {
                EnsureLoaded();
                if (knownRevision == _revision) return (_revision, null, null);
                var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var rule in _cache!)
                {
                    var entry = _files[_byId[rule.Id]];
                    fingerprints[rule.Id] = entry.Fingerprint ??= JsonSerializer.Serialize(entry.Rule, WriteContract);
                }
                return (_revision, _cache!.Select(rule => rule.Clone()).ToList(), fingerprints);
            }
        }

        private static void EnsureLoaded()
        {
            EnsureDirectoryWatcher();
            if (_cache != null) return;
            bool exists = Directory.Exists(RulesDir);
            _rulesDirectoryExists = exists;
            long directoryWritten = exists ? Directory.GetLastWriteTimeUtc(RulesDir).Ticks : 0;
            // 目录删掉再创建会使旧监听句柄失效；目录元数据同时提供事件丢失的兜底。
            if (_watcher != null && directoryWritten != _directoryWritten)
            {
                StopWatcher();
                _cache = null;
            }
            if (_watcher == null && exists)
            {
                try
                {
                    var watcher = new FileSystemWatcher(RulesDir, "*.json")
                    { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    watcher.Changed += FileChanged;
                    watcher.Created += FileChanged;
                    watcher.Deleted += FileChanged;
                    watcher.Renamed += (sender, e) =>
                    {
                        lock (_lock)
                            if (ReferenceEquals(sender, _watcher)) { CheckExternalChange(e.OldFullPath); CheckExternalChange(e.FullPath); }
                    };
                    watcher.Error += (_, _) =>
                    {
                        lock (_lock)
                        {
                            if (ReferenceEquals(_watcher, watcher)) { StopWatcher(); _cache = null; NotifyChanged(); }
                        }
                    };
                    _watcher = watcher;
                    try { watcher.EnableRaisingEvents = true; }
                    catch { StopWatcher(); }
                    _cache = null;
                }
                catch { /* 目录不可监听时仍支持显式 Invalidate。 */ }
            }
            if (_cache != null) return;
            _files.Clear();
            if (Directory.Exists(RulesDir))
            {
                // 枚举失败不建立一个可被 Save 使用的空索引，避免覆盖未读到的规则。
                foreach (string file in Directory.GetFiles(RulesDir, "*.json"))
                {
                    var entry = new Entry();
                    try
                    {
                        var info = new FileInfo(file);
                        entry.Length = info.Length; entry.Written = info.LastWriteTimeUtc.Ticks;
                        entry.Rule = JsonSerializer.Deserialize<AutoRule>(File.ReadAllText(file), ReadContract);
                    }
                    catch { /* 损坏文件仍占用名称。 */ }
                    if (entry.Rule == null)
                    {
                        string backup = file + ".bak";
                        if (File.Exists(backup))
                        {
                            try { entry.Rule = JsonSerializer.Deserialize<AutoRule>(File.ReadAllText(backup), ReadContract); }
                            catch { }
                        }
                    }
                    _files[file] = entry;
                }
            }
            RebuildCache();
        }

        private static void StopWatcher()
        {
            var watcher = _watcher;
            _watcher = null;
            RetireWatcher(watcher);
        }

        private static void RetireWatcher(FileSystemWatcher? watcher)
        {
            if (watcher == null) return;
            // Rebuild/error paths run under _lock. Framework disposal may join a callback
            // waiting for that same lock, so release retired handles on a one-shot worker.
            // There is no resident cleanup loop; callbacks ignore detached watchers.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { watcher.Dispose(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Rule watcher cleanup: " + ex.Message); }
            });
        }

        private static void EnsureDirectoryWatcher()
        {
            if (_directoryWatcher != null) return;
            try
            {
                // Only watch our data directory. A missing root uses recovery polling without creating it.
                if (!Directory.Exists(AppDataRoot.DirectoryPath)) return;
                var watcher = new FileSystemWatcher(AppDataRoot.DirectoryPath)
                { NotifyFilter = NotifyFilters.DirectoryName };
                watcher.Created += RulesDirectoryChanged;
                watcher.Deleted += RulesDirectoryChanged;
                watcher.Renamed += RulesDirectoryChanged;
                watcher.Error += (_, _) =>
                {
                    lock (_lock)
                    {
                        if (!ReferenceEquals(_directoryWatcher, watcher)) return;
                        StopDirectoryWatcher();
                        _cache = null;
                        NotifyChanged();
                    }
                };
                _directoryWatcher = watcher;
                try { watcher.EnableRaisingEvents = true; }
                catch { StopDirectoryWatcher(); }
            }
            catch { /* Application keeps the existing recovery probe when notifications are unavailable. */ }
        }

        private static void RulesDirectoryChanged(object sender, FileSystemEventArgs args)
        {
            bool matches = string.Equals(args.FullPath, RulesDir, StringComparison.OrdinalIgnoreCase)
                || args is RenamedEventArgs renamed && string.Equals(renamed.OldFullPath, RulesDir, StringComparison.OrdinalIgnoreCase);
            if (!matches) return;
            lock (_lock)
            {
                if (!ReferenceEquals(sender, _directoryWatcher)) return;
                StopWatcher();
                _cache = null;
                NotifyChanged();
            }
        }

        private static void StopDirectoryWatcher()
        {
            var watcher = _directoryWatcher;
            _directoryWatcher = null;
            RetireWatcher(watcher);
        }

        private static void FileChanged(object sender, FileSystemEventArgs e)
        {
            lock (_lock) if (ReferenceEquals(sender, _watcher)) CheckExternalChange(e.FullPath);
        }

        private static void CheckExternalChange(string path)
        {
            lock (_lock)
            {
                if (_cache == null) return;
                try
                {
                    var info = new FileInfo(path);
                    bool known = _files.TryGetValue(path, out var entry);
                    // 自身原子保存的延后通知不会重复丢弃已更新的索引。
                    if (!info.Exists && !known) return;
                    if (info.Exists && known && entry!.Rule != null && entry.Length == info.Length && entry.Written == info.LastWriteTimeUtc.Ticks) return;
                }
                catch { }
                _cache = null;
                NotifyChanged();
            }
        }

        // Don't let a retired step fall through to the default enum member (a
        // system-device switch). Keep unrelated steps and never touch the old file.
        private static bool KeepSupportedSteps(AutoRule rule)
        {
            static bool Removed(AutoRuleAction action) => (int)action is 39 or 40;
            if (rule.Actions is not { Count: > 0 }) return !Removed(rule.Action);
            if (!Removed(rule.Action) && !rule.Actions.Any(s => s != null && Removed(s.Action))) return true;
            var steps = rule.CloneSteps().Where(s => !Removed(s.Action)).ToArray();
            if (steps.Length == 0) return false;
            rule.SetSteps(steps);
            return true;
        }

        private static void RebuildCache()
        {
            _byId.Clear();
            // 改名后旧文件删除失败时，按最新文件去重；较新时间相同则按路径稳定选择。
            foreach (var pair in _files.OrderBy(p => p.Value.Written).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                if (pair.Value.Rule is AutoRule rule && !string.IsNullOrWhiteSpace(rule.Id) && KeepSupportedSteps(rule)) _byId[rule.Id] = pair.Key;
            _cache = _byId.Values.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(path => _files[path].Rule!).ToList();
            _directoryWritten = Directory.Exists(RulesDir) ? Directory.GetLastWriteTimeUtc(RulesDir).Ticks : 0;
            ++_revision;
            NotifyChanged();
        }

        /// <summary>加载全部规则（带缓存；返回副本，外部修改不影响缓存）。</summary>
        public static List<AutoRule> LoadAll()
        {
            lock (_lock)
            {
                try { EnsureLoaded(); }
                catch { return new List<AutoRule>(); }
                return _cache!.Select(r => r.Clone()).ToList();
            }
        }

        public static void WriteTextAtomically(string path, string content)
            => AtomicFile.WriteAllText(path, content);

        public static string SerializeSingleRuleShare(AutoRule rule)
        {
            if (rule == null) throw new ArgumentNullException(nameof(rule));
            var sanitized = rule.Clone();
            sanitized.Hotkey = "";
            sanitized.LastRunKey = "";
            NormalizeRuleExtensions(sanitized);
            sanitized.SetSteps(sanitized.CloneSteps());
            var envelope = new SingleRuleTransferEnvelope
            {
                Format = SingleRuleTransferEnvelope.FormatName,
                Version = SingleRuleTransferEnvelope.CurrentVersion,
                Rule = sanitized
            };
#if NET10_0_OR_GREATER
            return JsonSerializer.Serialize(envelope, PersistenceJsonContext.Default.SingleRuleTransferEnvelope);
#else
            return JsonSerializer.Serialize(envelope, WriteContract);
#endif
        }

        public static AutoRule ParseSingleRuleShare(string json, out bool hasExecutableSteps)
        {
            hasExecutableSteps = false;
            if (string.IsNullOrWhiteSpace(json)) throw new JsonException("Rule share payload is empty.");
            string trimmed = json.Trim();
            if (trimmed.Length > 0 && trimmed[0] == '\uFEFF') trimmed = trimmed.Substring(1).Trim();
            if (System.Text.Encoding.UTF8.GetByteCount(trimmed) > MaxSingleRuleShareBytes)
                throw new InvalidDataException("Rule share payload exceeds size limit.");

            AutoRule? parsed;
            using (var doc = JsonDocument.Parse(trimmed))
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Expected a rule JSON object.");

                if (root.TryGetProperty("Format", out var formatEl))
                {
                    if (formatEl.ValueKind != JsonValueKind.String ||
                        !string.Equals(formatEl.GetString(), SingleRuleTransferEnvelope.FormatName, StringComparison.Ordinal))
                        throw new JsonException("Unsupported rule share format.");
                    if (!root.TryGetProperty("Version", out var verEl) ||
                        verEl.ValueKind != JsonValueKind.Number ||
                        !verEl.TryGetInt32(out int ver) ||
                        ver != SingleRuleTransferEnvelope.CurrentVersion)
                        throw new JsonException("Unsupported rule share version.");
                    if (!root.TryGetProperty("Rule", out var ruleEl) || ruleEl.ValueKind != JsonValueKind.Object)
                        throw new JsonException("Missing rule payload.");
#if NET10_0_OR_GREATER
                    parsed = ruleEl.Deserialize(PersistenceJsonContext.Default.AutoRule);
#else
                    parsed = ruleEl.Deserialize<AutoRule>(ReadContract);
#endif
                }
                else
                {
                    // Allow importing a standalone rule JSON directly if it has core rule fields.
                    if (!root.TryGetProperty("Trigger", out _) && !root.TryGetProperty("Actions", out _) && !root.TryGetProperty("Action", out _))
                        throw new JsonException("Not a valid SonicRoute automation rule.");
#if NET10_0_OR_GREATER
                    parsed = root.Deserialize(PersistenceJsonContext.Default.AutoRule);
#else
                    parsed = root.Deserialize<AutoRule>(ReadContract);
#endif
                }
            }

            if (parsed == null) throw new JsonException("Failed to deserialize automation rule.");
            if (!Enum.IsDefined(typeof(AutoRuleTrigger), parsed.Trigger))
                throw new JsonException("Invalid automation rule trigger.");
            if (!KeepSupportedSteps(parsed))
                throw new JsonException("Rule has no supported automation steps.");

            var steps = parsed.CloneSteps();
            if (steps.Count == 0 || steps.Count > 100)
                throw new JsonException("Rule must contain between 1 and 100 steps.");

            foreach (var step in steps)
            {
                if (!Enum.IsDefined(typeof(AutoRuleAction), step.Action))
                    throw new JsonException("Rule contains an unsupported action.");
                step.Volume = Math.Max(0, Math.Min(100, step.Volume));
                step.VolumeDelta = Math.Max(-100, Math.Min(100, step.VolumeDelta));
                step.DelayMs = Math.Max(0, Math.Min(300_000, step.DelayMs));
                if (step.Action is AutoRuleAction.LaunchProgram or AutoRuleAction.RunPowerShell or AutoRuleAction.Plugin)
                    hasExecutableSteps = true;
            }

            parsed.Id = Guid.NewGuid().ToString("N");
            parsed.Name = (parsed.Name ?? "").Trim();
            if (parsed.Name.Length > 120) parsed.Name = parsed.Name.Substring(0, 120).Trim();
            parsed.Hotkey = "";
            parsed.LastRunKey = "";
            parsed.TriggerApp ??= "";
            if (parsed.Trigger != AutoRuleTrigger.Plugin) parsed.TriggerApp = parsed.TriggerApp.Trim();
            parsed.ScheduleMode = parsed.ScheduleMode is >= 0 and <= 2 ? parsed.ScheduleMode : 0;
            parsed.ScheduleWeekdays = (parsed.ScheduleWeekdays ?? new List<int>())
                .Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d).ToList();
            NormalizeRuleExtensions(parsed);
            parsed.SetSteps(steps);
            if (hasExecutableSteps) parsed.Enabled = false;
            return parsed;
        }

        private static void NormalizeRuleExtensions(AutoRule rule)
        {
            rule.CooldownMs = Math.Max(0, Math.Min(MaxCooldownMs, rule.CooldownMs));
            if (rule.Trigger is not (AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.ExternalAudioConnected))
                rule.AutoRestoreOnEnd = false;
            if (rule.Conditions == null || rule.Conditions.Count == 0)
            {
                rule.Conditions = null;
                return;
            }
            var clean = new List<AutoRuleCondition>(Math.Min(rule.Conditions.Count, 16));
            foreach (var cond in rule.Conditions)
            {
                if (cond == null || !Enum.IsDefined(typeof(AutoRuleConditionKind), cond.Kind)) continue;
                var copy = cond.Clone();
                copy.Target = (copy.Target ?? "").Trim();
                copy.StartTime = (copy.StartTime ?? "").Trim();
                copy.EndTime = (copy.EndTime ?? "").Trim();
                clean.Add(copy);
                if (clean.Count >= 16) break;
            }
            rule.Conditions = clean.Count > 0 ? clean : null;
        }

#if NET10_0_OR_GREATER
        public static byte[] CaptureTransfer()
        {
            lock (_lock)
            {
                EnsureLoaded();
                var rules = _cache!.Select(rule => { var copy = rule.Clone(); copy.LastRunKey = ""; return copy; }).ToList();
                return JsonSerializer.SerializeToUtf8Bytes(rules, PersistenceJsonContext.Default.ListAutoRule);
            }
        }

        public static List<AutoRule> ReadTransfer(JsonElement source)
        {
            var rules = source.Deserialize(PersistenceJsonContext.Default.ListAutoRule) ?? throw new JsonException("Expected automation rules.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in rules)
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.Id) || !ids.Add(rule.Id))
                    throw new JsonException("Invalid or duplicate automation rule ID.");
                rule.LastRunKey = "";
                rule.SetSteps(rule.CloneSteps());
            }
            rules.RemoveAll(rule => !KeepSupportedSteps(rule));
            return rules;
        }

        public static Dictionary<string, byte[]> SerializeTransfer(List<AutoRule> rules)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
            {
                string stem = SanitizeFileName(rule.Name);
                if (stem.Length > 80) stem = stem[..80].TrimEnd('.', ' ');
                // Prefix also makes DOS device names safe without changing rule names or IDs.
                stem = "rule-" + stem;
                string file = stem + ".json";
                for (int suffix = 1; files.ContainsKey(file); suffix++) file = $"{stem}({suffix}).json";
                files.Add(file, JsonSerializer.SerializeToUtf8Bytes(rule, WriteContract));
            }
            return files;
        }
#endif

        /// <summary>按 Id 查规则。</summary>
        public static AutoRule? Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            lock (_lock)
            {
                try { EnsureLoaded(); } catch { return null; }
                return _byId.TryGetValue(id, out var path) ? _files[path].Rule?.Clone() : null;
            }
        }

        /// <summary>仅比较有效定时资格；名称/步骤等非计划修改由执行时读取的最新副本提供。</summary>
        public static bool SameSchedule(AutoRule left, AutoRule right) => left.Id == right.Id
            && left.Enabled && right.Enabled && left.Trigger == AutoRuleTrigger.Schedule && right.Trigger == AutoRuleTrigger.Schedule
            && left.ScheduleMode == right.ScheduleMode && left.ScheduleTime == right.ScheduleTime
            && (left.ScheduleMode != 2 || (left.ScheduleWeekdays ?? new List<int>()).Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d)
                .SequenceEqual((right.ScheduleWeekdays ?? new List<int>()).Where(d => d is >= 0 and <= 6).Distinct().OrderBy(d => d)));

        /// <summary>领取和原子保存处于同一存储锁，防止并发回调覆盖新计划或重复领取。保存失败不返回执行资格。</summary>
        public static AutoRule? ClaimScheduledRun(AutoRule expected, string dueKey)
        {
            lock (_lock)
            {
                using var lease = new MutationLease();
                _cache = null;
                EnsureLoaded();
                if (!_byId.TryGetValue(expected.Id, out var path) || _files[path].Rule is not AutoRule current
                    || !SameSchedule(expected, current) || string.Equals(current.LastRunKey, dueKey, StringComparison.Ordinal)) return null;
                var claimed = current.Clone();
                claimed.LastRunKey = dueKey;
                if (claimed.ScheduleMode == 0) claimed.Enabled = false;
                Save(claimed);
                return claimed;
            }
        }

#if NET10_0_OR_GREATER
        // The editor does not own enablement or the scheduler's claim metadata.
        public static void SaveEditedRule(AutoRule rule, string? defaultNamePrefix = null)
        {
            lock (_lock)
            {
                using var lease = new MutationLease();
                _cache = null;
                EnsureLoaded();
                if (!_byId.TryGetValue(rule.Id, out var path) || _files[path].Rule is not AutoRule current)
                    throw new IOException("The edited rule no longer exists.");
                var updated = rule.Clone();
                updated.Enabled = current.Enabled;
                updated.LastRunKey = current.LastRunKey;
                Save(updated, defaultNamePrefix);
            }
        }
#endif

        /// <summary>原子保存一条规则：以名称命名，重名追加 (1)(2)…，成功后更新索引与修订号。</summary>
        public static void Save(AutoRule rule, string? defaultNamePrefix = null)
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Id)) return;
            lock (_lock)
            {
                using var lease = new MutationLease();
                _cache = null;
                Directory.CreateDirectory(RulesDir);
                EnsureLoaded();
                var oldPaths = _files.Where(p => p.Value.Rule?.Id == rule.Id).Select(p => p.Key).ToList();
                if (string.IsNullOrWhiteSpace(rule.Name) && defaultNamePrefix != null)
                {
                    string prefix = SanitizeFileName(defaultNamePrefix.Trim());
                    prefix = BoundFileName(prefix, 80, 100);
                    var names = new HashSet<string>(_cache!.Where(r => r.Id != rule.Id).Select(r => (r.Name ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
                    for (int index = 1; ; index++)
                    {
                        string candidate = prefix + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string path = Path.Combine(RulesDir, SanitizeFileName(candidate) + ".json");
                        if (names.Contains(candidate) || (File.Exists(path) && !oldPaths.Contains(path, StringComparer.OrdinalIgnoreCase))) continue;
                        rule.Name = candidate;
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(rule.Id)) return;
                NormalizeRuleExtensions(rule);
                string baseName = SanitizeFileName(rule.Name);
                string target = Path.Combine(RulesDir, baseName + ".json");
                int suffix = 1;
                while ((_files.ContainsKey(target) || File.Exists(target)) && !oldPaths.Contains(target, StringComparer.OrdinalIgnoreCase))
                    target = Path.Combine(RulesDir, $"{baseName}({suffix++}).json");
                AtomicFile.BackupBeforeWrite(target);
                AtomicFile.WriteAllText(target, JsonSerializer.Serialize(rule, WriteContract));
                // 新文件完整提交后才清理旧名称；写入失败不会走到这里。
                foreach (string old in oldPaths)
                {
                    if (string.Equals(old, target, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(old); _files.Remove(old); } catch { }
                    try { if (File.Exists(old + ".bak")) File.Delete(old + ".bak"); } catch { }
                }
                var info = new FileInfo(target);
                _files[target] = new Entry { Rule = rule.Clone(), Length = info.Length, Written = info.LastWriteTimeUtc.Ticks };
                RebuildCache();
            }
        }

        public static AutoRule? ToggleEnabled(string id)
        {
            lock (_lock)
            {
                using var lease = new MutationLease();
                _cache = null;
                EnsureLoaded();
                if (!_byId.TryGetValue(id, out var path) || _files[path].Rule is not AutoRule current) return null;
                var updated = current.Clone();
                updated.Enabled = !updated.Enabled;
                Save(updated);
                return updated;
            }
        }

        /// <summary>删除一条规则：按 Id 定位文件删除并失效缓存。</summary>
        public static void Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            lock (_lock)
            {
                using var lease = new MutationLease();
                _cache = null;
                try
                {
                    EnsureLoaded();
                    foreach (string file in _files.Where(p => p.Value.Rule?.Id == id).Select(p => p.Key).ToList())
                    {
                        File.Delete(file);
                        _files.Remove(file);
                        try { if (File.Exists(file + ".bak")) File.Delete(file + ".bak"); } catch { }
                    }
                    RebuildCache();
                }
                finally { _cache = null; }
            }
        }

        public static bool SameContents(AutoRule left, AutoRule right) =>
            JsonSerializer.Serialize(left, WriteContract) == JsonSerializer.Serialize(right, WriteContract);

        /// <summary>失效缓存（导入 / 外部修改后调用）。</summary>
        public static void Invalidate()
        {
            lock (_lock) { _cache = null; NotifyChanged(); }
        }

        /// <summary>清洗规则名称中的 Windows 非法文件名字符；空结果回退 "rule"。</summary>
        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "rule";
            var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToArray();
            var s = new string(name.Where(c => !invalid.Contains(c)).ToArray()).TrimEnd('.', ' ');
            s = BoundFileName(s, 160, 180);
            if (string.IsNullOrWhiteSpace(s)) return "rule";
            string stem = s.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && "123456789¹²³".IndexOf(stem[3]) >= 0)) s = "_" + s;
            return s;
        }

        private static string BoundFileName(string value, int maxChars, int maxBytes)
        {
            int length = Math.Min(value.Length, maxChars);
            while (length > 0 && (char.IsHighSurrogate(value[length - 1])
                || System.Text.Encoding.UTF8.GetByteCount(value.Substring(0, length)) > maxBytes)) length--;
            return value.Substring(0, length).TrimEnd('.', ' ');
        }

        /// <summary>
        /// 旧版迁移（v1.17 起，由 ConfigService.Load 首次调用）：
        /// 将旧 config.json 中的 AutoRules 字段迁移到独立目录（按规则名称命名）；Automation 目录已有文件则跳过。
        /// 迁移后 config.json 中的 AutoRules 键在下次 Save（整体序列化，AppConfig 已无该字段）时自然清除。
        /// </summary>
        internal static bool MigrateLegacyIfNeeded()
        {
            lock (_lock)
            try
            {
                using var lease = new MutationLease();
                string marker = Path.Combine(RulesDir, ".legacy-import");
                bool resume = File.Exists(marker);
                if (!resume && Directory.Exists(RulesDir) && Directory.EnumerateFiles(RulesDir, "*.json").Any()) return true;
                var cfgPath = ConfigService.ConfigPath;
                if (!File.Exists(cfgPath)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (!doc.RootElement.TryGetProperty("AutoRules", out var arr)
                    || arr.ValueKind != JsonValueKind.Array) return false;

#if NET10_0_OR_GREATER
                var legacy = arr.Deserialize(PersistenceJsonContext.Default.ListAutoRule);
#else
                var legacy = arr.Deserialize<List<AutoRule>>(ReadContract);
#endif
                if (legacy == null || legacy.Count == 0) return true;
                Directory.CreateDirectory(RulesDir);
                string legacyCopy = cfgPath + ".pre-automation.bak";
                if (!File.Exists(legacyCopy))
                    AtomicFile.Write(legacyCopy, output => { using var source = File.OpenRead(cfgPath); source.CopyTo(output); });
                using (var guard = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in Directory.GetFiles(RulesDir, "*.json"))
                    {
                        occupied.Add(Path.GetFileNameWithoutExtension(f));
                        using var existing = JsonDocument.Parse(File.ReadAllText(f));
                        if (existing.RootElement.TryGetProperty("Id", out var id) && id.GetString() is { } value) imported.Add(value);
                    }
                    foreach (var r in legacy)
                    {
                        if (r == null || string.IsNullOrWhiteSpace(r.Id) || !imported.Add(r.Id) || !KeepSupportedSteps(r)) continue;
                        var baseName = SanitizeFileName(r.Name);
                        var fileName = baseName + ".json";
                        int n = 1;
                        while (occupied.Contains(Path.GetFileNameWithoutExtension(fileName)))
                            fileName = $"{baseName}({n++}).json";
                        occupied.Add(Path.GetFileNameWithoutExtension(fileName));
                        AtomicFile.WriteAllText(
                            Path.Combine(RulesDir, fileName),
                            JsonSerializer.Serialize(r, WriteContract));
                    }
                }
                File.Delete(marker);
                Invalidate();
                return true;
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Automation.LegacyConfig", error);
                return false;
            }
        }
    }
}
