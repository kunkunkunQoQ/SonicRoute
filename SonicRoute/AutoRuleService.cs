using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if SONICROUTE_NATIVE
using SonicRoute.Native.Product;
#else
using System.Windows.Threading;
#endif
using SonicRoute.Core;
using SonicRoute.Core.Compat;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;

namespace SonicRoute
{
    /// <summary>
    /// 极简自动化规则引擎（v1.16 新增）。
    /// - 快捷键触发：规则快捷键以 "Rule:{Id}" 动作并入 HotkeyService 注册 map（App 构建），
    ///   HotkeyPressed 分发给 ExecuteByHotkeyAsync；冲突时该动作不注册（RegistrationStatus 无记录 = 冲突）。
    /// - 前台切换复用 CurrentAppService 通知；应用启停由原生进程事件请求快照 diff。
    ///   仅进程通知不可用或用户开启兼容轮询时，应用启停规则使用原有低开销快照检测。
    /// - 执行全部复用 Core 现有静态服务（AudioService / SessionVolumeService / SystemVolumeService /
    ///   SystemDefaultDeviceService），不修改 OSD、主音量、设备枚举等无关功能。
    /// - 应用控制按进程名解析到当前有音频会话的 PID 执行（不误改其他应用或系统音量）。
    /// - 高级操作（启动程序 / PowerShell）不默认提权；是否执行外部程序在 UI 编辑规则时明确提示。
    /// - 启动程序（v1.18 起）：每个启动项独立保存路径 + 打开方式，打开方式为空 = Windows 默认方式，
    ///   非空 = 用指定 EXE 打开并把目标路径作为参数；启动模式支持「全部启动 / 随机启动一个」。
    /// </summary>
    public static partial class AutoRuleService
    {
        public const string HotkeyPrefix = "Rule:";
        private static readonly HashSet<string> _executingRules = new(StringComparer.Ordinal);
        private static readonly CancellationTokenSource _executionLifetime = new();
#if SONICROUTE_NATIVE
        private static readonly Dictionary<string, CancellationTokenSource> _nativeRuleCancellation = new(StringComparer.Ordinal);
        internal static bool CancelRule(string id)
        {
            CancellationTokenSource? source;
            lock (_executingRules) _nativeRuleCancellation.TryGetValue(id, out source);
            if (source == null) return false;
            try { source.Cancel(); return true; } catch (ObjectDisposedException) { return false; }
        }
#endif
        private static volatile bool _shuttingDown;
        private static int _startupExecuted;
        internal static event Action? ExecutionStateChanged;
        private static ExecutionHistoryStore? _historyStore;
        private static SemaphoreSlim? _historyIo;

        internal static ExecutionHistoryStore? GetHistoryStore()
        {
            var config = ConfigService.Load();
            if (!config.ExperimentalMode || !config.ExecutionHistoryEnabled) return null;
            lock (_executingRules)
            {
                if (!config.ExperimentalMode || !config.ExecutionHistoryEnabled) return null;
                return _historyStore ??= new ExecutionHistoryStore(Path.Combine(AppDataRoot.DirectoryPath,
                    "ExecutionHistory", AppRuntimeIdentity.Current.CommandEdition), config.ExecutionHistoryLimitMb,
                    _historyIo ??= new SemaphoreSlim(1, 1));
            }
        }

        internal static void StopExecutionHistory()
        {
            lock (_executingRules) { _historyStore?.Dispose(); _historyStore = null; }
        }

        internal static Task FlushExecutionHistoryAsync()
        {
            lock (_executingRules) return _historyStore?.WhenIdleAsync() ?? Task.CompletedTask;
        }

        private static ExecutionHistoryRun? BeginHistory(AutoRule rule, string source, string? parent)
        {
            try
            {
                var store = GetHistoryStore();
                return store == null ? null : new ExecutionHistoryRun(store, rule, source, parent);
            }
            catch { return null; } // Optional diagnostics must not prevent a rule from running.
        }

        internal static string[] RunningRuleIds()
        {
            lock (_executingRules) return _executingRules.ToArray();
        }

        private static void NotifyExecutionStateChanged()
        {
            try { ExecutionStateChanged?.Invoke(); }
            catch (Exception error) { AutoRuleScheduler.Log("执行状态通知失败: " + error.Message); }
        }

        internal readonly struct ExecutionResult
        {
            internal ExecutionResult(int succeeded, int failed, bool busy = false, bool canceled = false, bool stopped = false, int skipped = 0)
            { Succeeded = succeeded; Failed = failed; Busy = busy; Canceled = canceled; Stopped = stopped; Skipped = skipped; }
            internal readonly int Succeeded, Failed, Skipped;
            internal readonly bool Busy, Canceled, Stopped;
        }

        internal static string DescribeResult(ExecutionResult result) => result.Busy ? L10n.T("Auto.Running")
            : result.Canceled ? L10n.T("Auto.RunCanceled")
            : result.Stopped ? string.Format(L10n.T("Auto.RunStopped"), result.Succeeded, result.Failed, result.Skipped)
            : result.Succeeded == 0 ? L10n.T("Auto.RunFailed")
            : result.Failed > 0 ? string.Format(L10n.T("Auto.RunPartial"), result.Succeeded, result.Failed)
            : string.Format(L10n.T("Auto.RunDone"), result.Succeeded);

        internal static bool IsRunning(string id)
        {
            lock (_executingRules) return _executingRules.Contains(id);
        }

        /// <summary>启动触发只派发一次；保存/刷新规则不会重触发，没有新监听器。</summary>
        internal static async Task ExecuteStartupAsync(IReadOnlyList<string> ids)
        {
            if (_shuttingDown || Interlocked.Exchange(ref _startupExecuted, 1) != 0) return;
            foreach (var id in ids)
            {
                if (_shuttingDown) return;
                var rule = FindRule(id);
                if (rule is { Enabled: true, Trigger: AutoRuleTrigger.Startup }) await ExecuteAsync(rule);
            }
        }

        internal static void Shutdown()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            _executionLifetime.Cancel();
            StopWatcher();
        }

        /// <summary>随机启动用的随机源（net48 无 Random.Shared）。
        /// Random 实例非线程安全，而规则执行可能来自后台线程，故统一加锁访问。</summary>
        private static readonly Random _random = new();

        private static int NextRandom(int maxExclusive)
        {
            lock (_random) return _random.Next(maxExclusive);
        }

        /// <summary>按 Id 查规则。</summary>
        public static AutoRule? FindRule(string ruleId) =>
            AutoRuleStore.Find(ruleId);

        /// <summary>快捷键触发入口（App.ExecuteHotkeyAsync 分发）。</summary>
        public static async Task ExecuteByHotkeyAsync(string ruleId)
        {
            var r = FindRule(ruleId);
            if (r is { Enabled: true } && r.Trigger == AutoRuleTrigger.Hotkey)
                await ExecuteAsync(r);
        }

        // ---------- 触发监听（应用启动 / 前台切换） ----------

#if SONICROUTE_NATIVE
        internal static ProductAutomation? Product { get; set; }
        internal static bool WatchesForeground => _foregroundSubscribed;
        internal static void NotifyForeground(int pid, nint hwnd)
        {
            if (!_foregroundSubscribed) return;
#if SONICROUTE_PHONE
            _observedForegroundHwnd = pid == AppInfo.CurrentProcessId ? hwnd : 0;
#endif
            ForegroundChanged(pid);
        }
        internal static string ProcessDetection => _processSnapshot == null ? "off" : _processEvents?.IsAvailable == true ? "wmi" : "snapshot";
        private static IDisposable? _watchFallbackTimer;
#else
        private static DispatcherTimer? _watchFallbackTimer;
        private static Dispatcher? _watchDispatcher;
#endif
        private static ProcessChangeSource? _processEvents;
        private static long _processEventRetryAt;
        private static int _processEventRetryDelay = 2000;
        private static bool _processEventRecoveryPending;
        private static long ProcessEventMilliseconds => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
        private static HashSet<string>? _processEventTargets;
        private static bool _foregroundSubscribed;
        private static int _processNotificationQueued;
        private static HashSet<string>? _runningSnapshot;
        private static string? _snapshotTargetName;
        private static Task<ProcessSnapshotService.Snapshot>? _snapshotBaselineTask;
        private static HashSet<string> _snapshotUncertain = new(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _snapshotCertain = new(StringComparer.OrdinalIgnoreCase);
        private static bool _snapshotNeedsBaseline = true;
        private static bool _snapshotReadUncertain;
        private static ProcessSnapshotService? _processSnapshot;
        private static int _lastFgPid;
        private static int _observedForegroundPid;
#if SONICROUTE_PHONE
        private static nint _lastFgHwnd;
        private static nint _observedForegroundHwnd;
#endif
        private static long _foregroundSequence;
        private static bool _watchTickRunning;
        private static bool _watchReadFailed, _watchExecutionRunning;
        private sealed class WatchRequest
        {
            internal AutoRule Rule = null!;
            internal long Revision, ForegroundSequence;
            internal int ForegroundPid;
#if SONICROUTE_PHONE
            internal nint ForegroundHwnd;
#endif
#if SONICROUTE_PHONE && SONICROUTE_NATIVE
            internal string? ForegroundName;
#endif
        }
        private static readonly LinkedList<WatchRequest> _watchRequests = new();
        private static readonly Dictionary<string, LinkedListNode<WatchRequest>> _pendingWatchRules = new(StringComparer.Ordinal);
        private static bool _processCheckPending, _foregroundCheckPending;
        private static int _watchGeneration;
        private static long _watchRulesRevision = -1;
        private static List<AutoRule> _watchRules = new();
        private static bool _hasAppStart;
        private static bool _hasAppExit;
        private static bool _hasAppSwitch;
        private static string? _cachedSnapshotTarget;

        // Dispatcher 上复用只读规则快照；执行引擎另行 CloneSteps，不修改该快照。
        private static List<AutoRule> GetWatchRules()
        {
            var snapshot = AutoRuleStore.ReadSnapshot(_watchRulesRevision);
            if (snapshot.Rules != null)
            {
                _watchRules = snapshot.Rules.Where(r => r.Enabled
                    && (r.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit)).ToList();
                _watchRulesRevision = snapshot.Revision;
                _hasAppStart = _watchRules.Any(r => r.Trigger == AutoRuleTrigger.AppStart);
                _hasAppExit = _watchRules.Any(r => r.Trigger == AutoRuleTrigger.AppExit);
                _hasAppSwitch = _watchRules.Any(r => r.Trigger == AutoRuleTrigger.AppSwitch);
                _cachedSnapshotTarget = ComputeSnapshotTarget(_watchRules);
            }
            return _watchRules;
        }

        private static string NormalizeAppName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string target = name.Trim();
            if (target.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                try { target = Path.GetFileName(target); }
                catch { }
            }
            if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                target = target.Substring(0, target.Length - 4).Trim();
            return target;
        }

        private static bool MatchApp(string? ruleApp, string processName)
        {
            if (string.IsNullOrWhiteSpace(ruleApp)) return true;
            if (string.Equals(ruleApp, processName, StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(NormalizeAppName(ruleApp), NormalizeAppName(processName), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsExternalTrigger(string? name) =>
            name?.StartsWith("android:", StringComparison.OrdinalIgnoreCase) == true ||
#if SONICROUTE_NATIVE
            name?.StartsWith("bluetooth-source:", StringComparison.OrdinalIgnoreCase) == true ||
            name?.StartsWith("pc-link:", StringComparison.OrdinalIgnoreCase) == true ||
#endif
            string.Equals(name, "airplay:receiver", StringComparison.OrdinalIgnoreCase);

        private static string? ComputeSnapshotTarget(List<AutoRule> rules)
        {
            var targets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            bool includeAll = false;
            foreach (var rule in rules)
            {
                if (rule.Trigger is not (AutoRuleTrigger.AppStart or AutoRuleTrigger.AppExit)) continue;
                if (IsExternalTrigger(rule.TriggerApp)) continue;
                // 空目标旧规则仍支持任意应用；多目标在缺失时共用一次全量枚举。
                if (string.IsNullOrWhiteSpace(rule.TriggerApp)) { includeAll = true; continue; }
                string normalized = NormalizeAppName(rule.TriggerApp);
                if (string.IsNullOrEmpty(normalized)) { includeAll = true; continue; }
                targets.Add(normalized);
            }
            // 前导分隔符保留任意应用模式，同时让指定目标变化参与原有采集范围比较。
            return targets.Count == 0 ? null : (includeAll ? "|" : "") + string.Join("|", targets);
        }

        private static void StartSnapshotBaseline(string? target)
        {
            _snapshotTargetName = target;
            bool includeAll = target == null || target.StartsWith("|", StringComparison.Ordinal);
            var targets = (target ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            _processEventTargets = includeAll ? null : new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
            _runningSnapshot = null;
            _snapshotNeedsBaseline = true; _snapshotUncertain.Clear(); _snapshotCertain.Clear();
            _processSnapshot?.Dispose();
            var snapshot = _processSnapshot = ProcessSnapshotService.ForTargets(targets, includeAll);
            _snapshotBaselineTask = Task.Run(() =>
            {
                try { return snapshot.CaptureState(); }
                catch { return new ProcessSnapshotService.Snapshot(complete: false); }
            });
        }

        /// <summary>根据启用规则刷新监听器（有启用触发规则才启动，无则停止，避免常驻开销）。</summary>
        public static void RefreshWatcher()
        {
            if (_shuttingDown) return;
#if !SONICROUTE_NATIVE
            _watchDispatcher ??= Dispatcher.CurrentDispatcher;
#endif
            var rules = GetWatchRules();
            bool needsExternal = _hasAppStart || _hasAppExit;
#if !SONICROUTE_NATIVE || SONICROUTE_PHONE
            RefreshExternalWatcher(needsExternal);
#endif
            bool needsSnapshot = rules.Any(r => (r.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppExit)
                && !IsExternalTrigger(r.TriggerApp));
            bool needsForeground = _hasAppSwitch;
            bool initializeForeground = needsForeground && !_foregroundSubscribed;
            string? target = _cachedSnapshotTarget;
            if (!needsSnapshot && !needsForeground) { StopWatcher(keepExternal: needsExternal); return; }
            if (needsForeground && !_foregroundSubscribed)
            {
                _lastFgPid = -1;
#if SONICROUTE_PHONE
                _lastFgHwnd = 0;
#endif
#if !SONICROUTE_NATIVE
                CurrentAppService.ForegroundChanged += ForegroundChanged;
#endif
                _foregroundSubscribed = true;
            }
            else if (!needsForeground && _foregroundSubscribed)
            {
#if !SONICROUTE_NATIVE
                CurrentAppService.ForegroundChanged -= ForegroundChanged;
#endif
                _foregroundSubscribed = false;
                _foregroundCheckPending = false;
            }
            if (needsSnapshot)
            {
                if (_processSnapshot == null || !string.Equals(target, _snapshotTargetName, StringComparison.OrdinalIgnoreCase))
                {
                    ++_watchGeneration;
                    StartSnapshotBaseline(target);
                }
                if (_processEvents == null)
                {
                    // 注册完成后比较一次，注册过程中发生的变化与现有基线进行 diff。
                    StartProcessEvents();
                }
            }
            else if (_processSnapshot != null)
            {
                ++_watchGeneration;
                _processEvents?.Dispose(); _processEvents = null;
                _processEventTargets = null;
                _processCheckPending = false;
                _runningSnapshot = null;
                _snapshotBaselineTask = null;
                _snapshotTargetName = null;
                _snapshotUncertain.Clear(); _snapshotCertain.Clear(); _snapshotNeedsBaseline = true;
                _processSnapshot.Dispose(); _processSnapshot = null;
            }
            UpdateWatchFallbackPolicy();
            if (initializeForeground)
#if SONICROUTE_NATIVE
                Product?.RefreshForeground(ShellNative.GetForegroundWindow());
#else
                ForegroundChanged(ForegroundAppService.GetForegroundProcessId());
#endif
        }

        internal static void RecoverWatcher()
        {
            if (_shuttingDown) return;
            _processEvents?.Dispose(); _processEvents = null;
            _processEventRetryDelay = 2000;
            RefreshWatcher();
        }

        private static void StartProcessEvents()
        {
            ProcessChangeSource? source = null;
            source = new ProcessChangeSource(name =>
            {
                // 退休订阅已经派发的旧回调不得影响新监听的可用状态或检测请求。
                if (ReferenceEquals(_processEvents, source)) ProcessChanged(name);
            });
            _processEvents = source;
            _processEventRetryAt = ProcessEventMilliseconds + _processEventRetryDelay;
            _ = source.StartAsync();
        }

        private static void TryRecoverProcessEvents()
        {
            var source = _processEvents;
            if (_shuttingDown || _processSnapshot == null || source == null || source.IsAvailable
                || !source.Startup.IsCompleted || _processEventRecoveryPending
                || ProcessEventMilliseconds < _processEventRetryAt) return;
            _processEventRecoveryPending = true;
            _processEventRetryDelay = Math.Min(30000, _processEventRetryDelay * 2);
            _ = RecoverProcessEventsAsync(source);
        }

        private static async Task RecoverProcessEventsAsync(ProcessChangeSource source)
        {
            try
            {
                source.Dispose();
                await source.Completion;
                if (_shuttingDown || _processSnapshot == null || !ReferenceEquals(_processEvents, source)) return;
                _processEvents = null;
                StartProcessEvents();
            }
            catch (Exception error)
            {
                _processEventRetryAt = ProcessEventMilliseconds + _processEventRetryDelay;
                AutoRuleScheduler.Log("进程事件恢复失败，继续1秒兼容检测: " + error.Message);
            }
            finally { _processEventRecoveryPending = false; }
        }

        private static void StopWatcher(bool keepExternal = false)
        {
#if !SONICROUTE_NATIVE || SONICROUTE_PHONE
            if (!keepExternal) RefreshExternalWatcher(false);
#endif
            ++_watchGeneration;
            StopFallbackTimer();
#if !SONICROUTE_NATIVE
            if (_foregroundSubscribed) CurrentAppService.ForegroundChanged -= ForegroundChanged;
#endif
            _foregroundSubscribed = false;
            _processEvents?.Dispose(); _processEvents = null;
            _processEventRetryDelay = 2000;
            _processEventTargets = null;
            _processCheckPending = _foregroundCheckPending = false;
            _watchRequests.Clear(); _pendingWatchRules.Clear();
            _runningSnapshot = null; _snapshotBaselineTask = null; _snapshotTargetName = null;
            _snapshotUncertain.Clear(); _snapshotCertain.Clear(); _snapshotNeedsBaseline = true;
            _processSnapshot?.Dispose(); _processSnapshot = null;
        }

        private static void StopFallbackTimer()
        {
#if SONICROUTE_NATIVE
            _watchFallbackTimer?.Dispose();
#else
            _watchFallbackTimer?.Stop();
#endif
            _watchFallbackTimer = null;
        }

        private static void UpdateWatchFallbackPolicy()
        {
            if (_processEvents?.IsAvailable == true) _processEventRetryDelay = 2000;
            // 前台监听已有自身恢复机制；不为自动化再建立另一份前台轮询。
            bool need = _processSnapshot != null && (_processEvents?.IsAvailable != true
                || ConfigService.Load().BackgroundPollingFallbackEnabled);
            if (!need) { StopFallbackTimer(); return; }
            if (_watchFallbackTimer == null)
            {
#if SONICROUTE_NATIVE
                _watchFallbackTimer = Product!.ScheduleOnce(TimeSpan.FromSeconds(1), () =>
                {
                    _watchFallbackTimer = null;
                    TryRecoverProcessEvents();
                    _ = TickAsync(true, false);
                    UpdateWatchFallbackPolicy();
                });
#else
                _watchFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _watchFallbackTimer.Tick += async (_, _) =>
                {
                    TryRecoverProcessEvents();
                    await TickAsync(true, false);
                };
                _watchFallbackTimer.Start();
#endif
            }
        }

        private static void ForegroundChanged(int pid)
        {
            _observedForegroundPid = pid;
#if SONICROUTE_PHONE && !SONICROUTE_NATIVE
            _observedForegroundHwnd = pid == AppInfo.CurrentProcessId ? ApplicationAudio.GetForegroundWindowHandle() : 0;
#endif
            ++_foregroundSequence;
            _ = TickAsync(false, true);
        }

        private static void QueueWatchRules(IEnumerable<WatchRequest> requests)
        {
            foreach (var request in requests)
            {
                string id = request.Rule.Id;
                if (IsRunning(id)) continue;
                if (_pendingWatchRules.TryGetValue(id, out var old))
                {
                    if (request.Rule.Trigger != AutoRuleTrigger.AppSwitch && old.Value.Revision == request.Revision) continue;
                    _watchRequests.Remove(old);
                }
                _pendingWatchRules[id] = _watchRequests.AddLast(request);
            }
            if (!_watchExecutionRunning && _watchRequests.Count > 0) _ = ExecuteWatchRequestsAsync();
        }

        private static async Task ExecuteWatchRequestsAsync()
        {
            _watchExecutionRunning = true;
            try
            {
                while (!_shuttingDown && _watchRequests.First is { } node)
                {
                    var request = node.Value;
                    _watchRequests.RemoveFirst(); _pendingWatchRules.Remove(request.Rule.Id);
                    try
                    {
                        // 复用现有修订快照，逐项重新确认资格；不为每个旧待办克隆整个规则库。
                        var rule = GetWatchRules().FirstOrDefault(r => r.Id == request.Rule.Id);
                        if (rule == null || !rule.Enabled || rule.Trigger != request.Rule.Trigger) continue;
                        if (!ReferenceEquals(rule, request.Rule) && !AutoRuleStore.SameContents(rule, request.Rule)) continue;
                        if (rule.Trigger == AutoRuleTrigger.AppSwitch && (request.ForegroundSequence != _foregroundSequence
                            || request.ForegroundPid != ForegroundAppService.GetForegroundProcessId()
#if SONICROUTE_PHONE && SONICROUTE_NATIVE
                            || (request.ForegroundPid == AppInfo.CurrentProcessId
                                && (request.ForegroundHwnd != ShellNative.GetForegroundWindow()
                                    || !string.Equals(request.ForegroundName, Product?.ProcessName(request.ForegroundPid, request.ForegroundHwnd),
                                        StringComparison.OrdinalIgnoreCase)))
#elif SONICROUTE_PHONE
                            || (request.ForegroundPid == AppInfo.CurrentProcessId
                                && request.ForegroundHwnd != ApplicationAudio.GetForegroundWindowHandle())
#endif
                            )) continue;
                        await ExecuteAsync(rule);
                    }
                    catch (Exception error) { AutoRuleScheduler.Log("应用触发执行失败: " + error.Message); }
                }
            }
            finally { _watchExecutionRunning = false; }
        }

        private static void ProcessChanged(string? name)
        {
            var targets = _processEventTargets;
            if (name != null && targets != null && !targets.Contains(name)) return;
#if SONICROUTE_NATIVE
            var dispatcher = Product;
            if (_shuttingDown || dispatcher == null
#else
            var dispatcher = _watchDispatcher;
            if (_shuttingDown || dispatcher == null || dispatcher.HasShutdownStarted
#endif
                || Interlocked.Exchange(ref _processNotificationQueued, 1) != 0) return;
            void RefreshOnOwner()
            {
                Interlocked.Exchange(ref _processNotificationQueued, 0);
                if (_shuttingDown || _processSnapshot == null) return;
                UpdateWatchFallbackPolicy();
                _ = TickAsync(true, false);
            }
#if SONICROUTE_NATIVE
            if (!dispatcher.TryPost(RefreshOnOwner)) Interlocked.Exchange(ref _processNotificationQueued, 0);
#else
            dispatcher.BeginInvoke(new Action(RefreshOnOwner), DispatcherPriority.Background);
#endif
        }

        private static async Task TickAsync(bool process, bool foreground)
        {
            _processCheckPending |= process;
            _foregroundCheckPending |= foreground;
            if (_watchTickRunning) return;
            _watchTickRunning = true;
            try
            {
                do
                {
                    bool checkProcess = _processCheckPending, checkForeground = _foregroundCheckPending;
                    _processCheckPending = _foregroundCheckPending = false;
                    try { await TickCoreAsync(checkProcess, checkForeground); _watchReadFailed = false; }
                    catch (Exception error)
                    {
                        if (!_watchReadFailed) AutoRuleScheduler.Log("应用触发检测失败，将在后续通知/兼容检测中恢复: " + error.Message);
                        _watchReadFailed = true;
                    }
                } while (!_shuttingDown && (_processCheckPending || _foregroundCheckPending));
            }
            finally { _watchTickRunning = false; }
        }

        private static async Task TickCoreAsync(bool process, bool foreground)
        {
            int generation = _watchGeneration;
            var rules = GetWatchRules();
            if (rules.Count == 0) { RefreshWatcher(); return; }
            long rulesRevision = _watchRulesRevision;
            List<WatchRequest>? requests = null;
            void Trigger(AutoRule rule, int foregroundPid = 0
#if SONICROUTE_PHONE
                , nint foregroundHwnd = 0
#endif
#if SONICROUTE_PHONE && SONICROUTE_NATIVE
                , string? foregroundName = null
#endif
                )
            {
                requests ??= new List<WatchRequest>();
                requests.Add(new WatchRequest
                {
                    Rule = rule, Revision = rulesRevision, ForegroundPid = foregroundPid,
#if SONICROUTE_PHONE
                    ForegroundHwnd = foregroundHwnd,
#endif
#if SONICROUTE_PHONE && SONICROUTE_NATIVE
                    ForegroundName = foregroundName,
#endif
                    ForegroundSequence = _foregroundSequence
                });
            }

            // 应用启动 / 应用退出触发：进程快照 diff（新出现 = 启动；消失 = 退出）。
            // 快照与 diff 独立于 AppStart——仅建 AppExit 规则时也必须检测退出。
            if (process && (_hasAppStart || _hasAppExit))
            {
            string? target = _cachedSnapshotTarget;
                if (_processSnapshot == null || !string.Equals(target, _snapshotTargetName, StringComparison.OrdinalIgnoreCase))
                    StartSnapshotBaseline(target);
                var baselineTask = _snapshotBaselineTask;
                if (baselineTask != null)
                {
                    ProcessSnapshotService.Snapshot baseline;
                    try { baseline = await baselineTask; }
                    catch { baseline = new ProcessSnapshotService.Snapshot(complete: false); }
                    if (generation != _watchGeneration) return;
                    if (baseline.Complete || baseline.Present.Count != 0 || baseline.Absent.Count != 0)
                    {
                        _runningSnapshot = baseline.Present;
                        _snapshotUncertain = baseline.Uncertain;
                        _snapshotCertain.Clear();
                        foreach (var p in baseline.Present) _snapshotCertain.Add(p);
                        foreach (var a in baseline.Absent) _snapshotCertain.Add(a);
                        _snapshotNeedsBaseline = !baseline.Complete;
                    }
                    if (_snapshotBaselineTask == baselineTask) _snapshotBaselineTask = null;
                }
                ProcessSnapshotService.Snapshot capture;
                var snapshot = _processSnapshot!;
                try
                {
                    capture = await Task.Run(() => snapshot.CaptureState());
                }
                catch { capture = new ProcessSnapshotService.Snapshot(complete: false); }

                if (generation != _watchGeneration) return;

                bool uncertain = !capture.Complete || capture.Uncertain.Count != 0;
                if (uncertain != _snapshotReadUncertain)
                    AutoRuleScheduler.Log(uncertain ? "进程快照存在不确定状态，相关目标暂停变化判断。" : "进程快照读取恢复，相关目标重新建立比较基线。");
                _snapshotReadUncertain = uncertain;
                var now = capture.Present;
                bool WasKnown(string name) => (!_snapshotNeedsBaseline && !_snapshotUncertain.Contains(name)) || _snapshotCertain.Contains(name);
                bool IsKnown(string name) => now.Contains(name) || capture.Absent.Contains(name)
                    || capture.Complete && !capture.Uncertain.Contains(name);
                if (_runningSnapshot != null)
                {
                    // 应用启动：只对"新出现"的进程名触发（启动时已存在的进程不触发）
                    if (_hasAppStart)
                    {
                        foreach (var name in now)
                        {
                            if (_runningSnapshot.Contains(name) || !WasKnown(name)) continue;
                            foreach (var r in rules)
                            {
                                if (r.Trigger == AutoRuleTrigger.AppStart && MatchApp(r.TriggerApp, name))
                                    Trigger(r);
                            }
                        }
                    }
                    // 应用退出：只对"上次存在、当前消失"的进程名触发
                    if (_hasAppExit)
                    {
                        foreach (var gone in _runningSnapshot)
                        {
                            if (now.Contains(gone) || !WasKnown(gone) || !IsKnown(gone)) continue;
                            foreach (var r in rules)
                            {
                                if (r.Trigger == AutoRuleTrigger.AppExit && MatchApp(r.TriggerApp, gone))
                                    Trigger(r);
                            }
                        }
                    }
                }
                if (generation != _watchGeneration) return;
                // 仅提交确切观测；未知状态由可靠性标记表达，不长期保留失效的旧名称。
                _snapshotCertain.Clear();
                foreach (var n in now) _snapshotCertain.Add(n);
                foreach (var a in capture.Absent) _snapshotCertain.Add(a);
                if (capture.Complete || _runningSnapshot != null || _snapshotCertain.Count > 0) _runningSnapshot = now;
                _snapshotUncertain = capture.Uncertain;
                _snapshotNeedsBaseline = !capture.Complete;
            }

            // 前台切换触发：前台 (PID, 同进程虚拟屏 HWND) 变化且与目标进程名匹配（含空 = 任意应用）
            if (foreground && _hasAppSwitch)
            {
                int fg = _observedForegroundPid;
#if SONICROUTE_PHONE
                nint fgHwnd = _observedForegroundHwnd;
                bool fgChanged = fg != 0 && (fg != _lastFgPid || (fg == AppInfo.CurrentProcessId && fgHwnd != _lastFgHwnd));
                if (fgChanged)
                {
#if SONICROUTE_NATIVE
                    string? name = Product!.ProcessName(fg, fgHwnd);
#else
                    string? name = ApplicationAudio.ForegroundAppName(fg, fgHwnd);
#endif
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        foreach (var r in rules)
                        {
                            if (r.Trigger == AutoRuleTrigger.AppSwitch && MatchApp(r.TriggerApp, name))
#if SONICROUTE_NATIVE
                                Trigger(r, fg, fgHwnd, name);
#else
                                Trigger(r, fg, fgHwnd);
#endif
                        }
                    }
                }
                if (generation != _watchGeneration) return;
                _lastFgPid = fg;
                _lastFgHwnd = fgHwnd;
#else
                if (fg != 0 && fg != _lastFgPid)
                {
#if SONICROUTE_NATIVE
                    string? name = Product!.ProcessName(fg);
#else
                    string? name = ApplicationAudio.ForegroundAppName(fg);
#endif
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        foreach (var r in rules)
                        {
                            if (r.Trigger == AutoRuleTrigger.AppSwitch && MatchApp(r.TriggerApp, name))
                                Trigger(r, fg);
                        }
                    }
                }
                if (generation != _watchGeneration) return;
                _lastFgPid = fg;
#endif
            }
            // 基线已提交后再派发；执行等待不占用检测的单飞状态。
            if (requests != null) QueueWatchRules(requests);
        }

        // ---------- 执行 ----------

        /// <summary>执行一条规则（多步骤按顺序执行）。返回是否至少有一个步骤成功。</summary>
        public static async Task<bool> ExecuteAsync(AutoRule rule)
            => (await ExecuteWithResultAsync(rule, rule?.Trigger.ToString() ?? "manual")).Succeeded > 0;

        /// <summary>各入口共享单飞、步骤快照、失败策略及结果计数。</summary>
        internal static Task<ExecutionResult> ExecuteWithResultAsync(AutoRule rule, string source = "manual")
            => ExecuteCoreAsync(rule, new HashSet<string>(StringComparer.OrdinalIgnoreCase), source, null);

        private static async Task<ExecutionResult> ExecuteCoreAsync(AutoRule rule, HashSet<string> ancestors,
            string source, string? parentRunId, CancellationToken parentToken = default)
        {
            if (rule == null || string.IsNullOrWhiteSpace(rule.Id)) return new ExecutionResult(0, 1);
            if (_shuttingDown) return new ExecutionResult(0, 0, canceled: true);
            var history = BeginHistory(rule, source, parentRunId);
            ExecutionResult outcome = new(0, 1);
            ExecutionResult Finish(ExecutionResult value) { outcome = value; return value; }
            bool entered = false;
            string id = rule.Id, name = rule.Name;
            int succeeded = 0, failed = 0;
            var token = _executionLifetime.Token;
#if SONICROUTE_NATIVE
            using var cancellation = parentToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(token, parentToken)
                : CancellationTokenSource.CreateLinkedTokenSource(token);
            token = cancellation.Token;
#endif
            try
            {
                if (ancestors.Contains(id) || ancestors.Count >= 16)
                {
                    AutoRuleScheduler.Log($"Execute 拒绝循环或过深调用: [{name}] Id={id}");
                    return Finish(new ExecutionResult(0, 1));
                }
                lock (_executingRules)
                {
                    entered = _executingRules.Add(id);
                    if (!entered) return Finish(new ExecutionResult(0, 0, busy: true));
#if SONICROUTE_NATIVE
                    _nativeRuleCancellation.Add(id, cancellation);
#endif
                }
                var path = new HashSet<string>(ancestors, StringComparer.OrdinalIgnoreCase) { id };
                var steps = rule.CloneSteps();
                if (history != null) history.Entry.TotalSteps = steps.Count;
                NotifyExecutionStateChanged();
                AutoRuleScheduler.Log($"Execute 开始: [{name}] 触发={rule.Trigger} 步骤={steps.Count}");
                for (int index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    if (token.IsCancellationRequested) return Finish(new ExecutionResult(succeeded, failed, canceled: true));
                    var detail = history?.Step(index, step);
                    long started = detail == null ? 0 : Stopwatch.GetTimestamp();
                    bool ok;
                    try { ok = await ExecuteStepAsync(step, token, path, detail, history?.Entry.RunId); }
                    finally
                    {
                        if (detail != null)
                        {
                            detail.ElapsedMs = ExecutionHistoryRun.Elapsed(started);
                            if (token.IsCancellationRequested) detail.Status = "canceled";
                        }
                    }
                    if (detail != null)
                    {
                        detail.Status = token.IsCancellationRequested ? "canceled" : ok ? "success" : "failed";
                        if (!ok && detail.Reason.Length == 0) detail.Reason = "action_failed";
                    }
                    if (token.IsCancellationRequested) return Finish(new ExecutionResult(succeeded, failed, canceled: true));
                    if (ok) succeeded++; else failed++;
                    AutoRuleScheduler.Log($"Execute 步骤: [{name}] Action={step.Action} 结果={ok}");
                    if (!ok && step.StopOnFailure)
                    {
                        int skipped = steps.Count - index - 1;
                        AutoRuleScheduler.Log($"Execute 失败后停止: [{name}] 跳过={skipped}");
                        if (history != null)
                            for (int next = index + 1; next < steps.Count && history.Entry.Steps.Count < 100; next++)
                            {
                                var skippedStep = history.Step(next, steps[next]);
                                if (skippedStep != null) { skippedStep.Status = "skipped"; skippedStep.Reason = "stopped"; }
                            }
                        return Finish(new ExecutionResult(succeeded, failed, stopped: true, skipped: skipped));
                    }
                }
                AutoRuleScheduler.Log($"Execute 完成: [{name}] 成功={succeeded} 失败={failed}");
                return Finish(new ExecutionResult(succeeded, failed));
            }
            catch (OperationCanceledException) { return Finish(new ExecutionResult(succeeded, failed, canceled: true)); }
            catch (Exception ex)
            {
                AutoRuleScheduler.Log($"Execute 失败: [{name}] {ex.Message}");
                return Finish(new ExecutionResult(succeeded, failed + 1));
            }
            finally
            {
                // Never insert diagnostic disk latency between parent/child rule steps.
                if (history != null)
                    try { _ = history.CompleteAsync(outcome); } catch { }
                if (entered)
                {
                    lock (_executingRules)
                    {
                        _executingRules.Remove(id);
#if SONICROUTE_NATIVE
                        _nativeRuleCancellation.Remove(id);
#endif
                    }
                    NotifyExecutionStateChanged();
                }
            }
        }

        private static async Task<bool> ExecuteStepAsync(AutoRuleStep step, CancellationToken token, HashSet<string> path,
            ExecutionHistoryStep? detail, string? parentRunId)
        {
            try
            {
                // 步骤启动延时（ms，0 = 立即执行；执行前等待，支持按步骤错峰）
                if (step.DelayMs > 0)
                    await Task.Delay(step.DelayMs, token);
                token.ThrowIfCancellationRequested();

                switch (step.Action)
                {
                    case AutoRuleAction.ExecuteRule:
                        {
                            var target = await Task.Run(() => AutoRuleStore.Find(step.TargetRuleId));
                            token.ThrowIfCancellationRequested();
                            if (target == null) { if (detail != null) detail.Reason = "rule_missing"; return false; }
                            if (detail != null) detail.TargetRuleName = target.Name;
                            var result = await ExecuteCoreAsync(target, path, "rule", parentRunId, token);
                            if (detail != null && (result.Busy || result.Canceled || result.Failed > 0 || result.Succeeded == 0))
                                detail.Reason = path.Contains(target.Id) || path.Count >= 16 ? "cycle" : result.Busy ? "rule_busy" : "rule_failed";
                            return !result.Busy && !result.Canceled && result.Failed == 0 && result.Succeeded > 0;
                        }

#if !SONICROUTE_NATIVE
                    case AutoRuleAction.SetSystemOutput:
                        return await Task.Run(() => SetSystemDevice(EDataFlow.eRender, step.TargetDeviceId, detail));

                    case AutoRuleAction.SetSystemInput:
                        return await Task.Run(() => SetSystemDevice(EDataFlow.eCapture, step.TargetDeviceId, detail));

                    case AutoRuleAction.SetSystemVolume:
                        return await Task.Run(() =>
                            SystemVolumeService.SetVolumePercent(null, MathEx.Clamp(step.Volume, 0, 100)));

                    case AutoRuleAction.ToggleSystemMute:
                        return await Task.Run(() => SystemVolumeService.ToggleMuteChecked().Applied);

                    case AutoRuleAction.SetSystemMute:
                        return await Task.Run(() => SystemVolumeService.SetMute(null, step.Muted));

                    case AutoRuleAction.AdjustSystemVolume:
                        return await Task.Run(() => SystemVolumeService.AdjustVolumePercent(null,
                            MathEx.Clamp(step.VolumeDelta, -100, 100)).Applied);

                    case AutoRuleAction.SetAppVolume:
                        {
                            return await Task.Run(() => WithApp(step.TargetApp, app =>
                                ApplicationAudio.SetVolumePercent(app, MathEx.Clamp(step.Volume, 0, 100)), detail));
                        }

                    case AutoRuleAction.ToggleAppMute:
                        {
                            return await Task.Run(() => WithApp(step.TargetApp, app =>
                                ApplicationAudio.ToggleMuteChecked(app).Applied, detail));
                        }

                    case AutoRuleAction.SetAppMute:
                        return await Task.Run(() => WithApp(step.TargetApp, app =>
                            ApplicationAudio.SetMute(app, step.Muted), detail));

                    case AutoRuleAction.AdjustAppVolume:
                        return await Task.Run(() => WithApp(step.TargetApp, app =>
                            ApplicationAudio.AdjustVolumePercent(app,
                                MathEx.Clamp(step.VolumeDelta, -100, 100)).Applied, detail));

                    case AutoRuleAction.SetMicrophoneMute:
                    case AutoRuleAction.ToggleMicrophoneMute:
                    case AutoRuleAction.SetPlaybackDeviceVolume:
                    case AutoRuleAction.AdjustPlaybackDeviceVolume:
                    case AutoRuleAction.SetPlaybackDeviceMute:
                    case AutoRuleAction.TogglePlaybackDeviceMute:
                        return await Task.Run(() => WithDevice(step.TargetDeviceId,
                            AutoRuleActions.UsesCaptureDevice(step.Action) ? EDataFlow.eCapture : EDataFlow.eRender,
                            id => ChangeEndpoint(step, id), detail), token);

                    case AutoRuleAction.SetDefaultInputVolume:
                    case AutoRuleAction.AdjustDefaultInputVolume:
                    case AutoRuleAction.SetDefaultInputMute:
                    case AutoRuleAction.ToggleDefaultInputMute:
                        return await Task.Run(() =>
                        {
                            string? id = AudioService.GetDefaultDeviceId(EDataFlow.eCapture);
                            if (string.IsNullOrWhiteSpace(id))
                            { if (detail != null) detail.Reason = "device_unavailable"; return false; }
                            if (detail != null) detail.TargetDeviceId = id;
                            return ChangeEndpoint(step, id!);
                        }, token);

                    case AutoRuleAction.SetAppInputMute:
                    case AutoRuleAction.ToggleAppInputMute:
                        return await Task.Run(() => WithApp(step.TargetApp, app =>
                            ApplicationAudio.ChangeInputMuteChecked(app,
                                step.Action == AutoRuleAction.SetAppInputMute ? step.Muted : (bool?)null, token).Applied, detail), token);

                    case AutoRuleAction.SetCurrentAppInputMute:
                    case AutoRuleAction.ToggleCurrentAppInputMute:
                        {
                            return await Task.Run(() =>
                            {
                                token.ThrowIfCancellationRequested();
                                var current = CurrentAppService.Resolve(ApplicationAudio.GetApps(), ConfigService.Load());
                                if (current == null)
                                {
                                    if (detail != null) detail.Reason = "app_unavailable";
                                    return false;
                                }
                                int pid = (int)current.ProcessId;
                                if (detail != null)
                                { detail.TargetApp = AppDisplayName.Get(current); detail.TargetPid = current.IsExternal ? null : (int?)pid; detail.TargetSourceId = current.ExternalSourceId; }
                                return ApplicationAudio.ChangeInputMuteChecked(current,
                                    step.Action == AutoRuleAction.SetCurrentAppInputMute ? step.Muted : (bool?)null, token).Applied;
                            }, token);
                        }

                    case AutoRuleAction.SetAllAppsVolume:
                    case AutoRuleAction.AdjustAllAppsVolume:
                        return await Task.Run(() => BatchSucceeded(ApplicationAudio.ChangeAllPlaybackVolumeChecked(
                            AutoRuleActions.AdjustsVolume(step.Action) ? step.VolumeDelta : step.Volume,
                            AutoRuleActions.AdjustsVolume(step.Action), token), detail), token);

                    case AutoRuleAction.SetAllAppsMute:
                    case AutoRuleAction.ToggleAllAppsMute:
                        return await Task.Run(() => BatchSucceeded(ApplicationAudio.ChangeAllPlaybackMuteChecked(
                            step.Action == AutoRuleAction.SetAllAppsMute ? step.Muted : (bool?)null, token), detail), token);

                    case AutoRuleAction.ResetAllAppRouting:
                        return await Task.Run(() =>
                        {
                            bool applied = ApplicationAudio.ResetAllPersistedEndpointsChecked().Applied;
                            if (!applied && detail != null) detail.Reason = "reset_unconfirmed";
                            return applied;
                        }, token);

                    case AutoRuleAction.ShowQuickPanel:
                    case AutoRuleAction.HideQuickPanel:
                        {
                            var app = System.Windows.Application.Current as App;
                            if (app == null || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return false;
                            return await app.Dispatcher.InvokeAsync(() =>
                            {
                                token.ThrowIfCancellationRequested();
                                return app.SetQuickPanelVisibility(step.Action == AutoRuleAction.ShowQuickPanel);
                            });
                        }

                    case AutoRuleAction.SetGlobalMicMute:
                    case AutoRuleAction.ToggleGlobalMicMute:
                        {
                            var result = await Task.Run(() =>
                            {
                                bool target = step.Muted;
                                if (step.Action == AutoRuleAction.ToggleGlobalMicMute)
                                {
                                    var state = GlobalMicMuteService.ReadState();
                                    if (!state.Known)
                                    { if (detail != null) detail.Reason = "device_unavailable"; return (Applied: false, Muted: false); }
                                    target = !state.AllMuted;
                                }
                                var changed = GlobalMicMuteService.SetMuteChecked(target);
                                return (Applied: changed.Applied, Muted: changed.State.AllMuted);
                            });
                            var app = System.Windows.Application.Current as App;
                            if (result.Applied && !token.IsCancellationRequested && app != null && !app.Dispatcher.HasShutdownStarted)
                            {
                                await app.Dispatcher.InvokeAsync(() =>
                                {
                                    if (!token.IsCancellationRequested) app.ShowMicMuteOsd(L10n.T("Ov.MuteMic"), result.Muted);
                                });
                            }
                            return result.Applied;
                        }

                    case AutoRuleAction.SetAppOutput:
                        return await Task.Run(() => ApplyEndpointForApp(step.TargetApp, EDataFlow.eRender, step.TargetDeviceId, detail));

                    case AutoRuleAction.SetAppInput:
                        return await Task.Run(() => ApplyEndpointForApp(step.TargetApp, EDataFlow.eCapture, step.TargetDeviceId, detail));

#endif
                    case AutoRuleAction.LaunchProgram:
                        return await Task.Run(() => LaunchPrograms(step.EffectiveLaunchItems(), step.LaunchMode));

                    case AutoRuleAction.RunPowerShell:
                        return await Task.Run(() => RunPowerShells(step.ProgramPaths));

                    case AutoRuleAction.ShowOsd:
#if SONICROUTE_NATIVE
                        return await Product!.FeedbackAsync(FeedbackKind.Osd, string.IsNullOrWhiteSpace(step.OsdTitle) ? L10n.T("Auto.OsdDefaultTitle") : step.OsdTitle, step.OsdText, token);
                    default:
                        return await Product!.ExecuteStepAsync(step, detail, token);
#else
                        return ShowCustomOsd(step.OsdTitle, step.OsdText);
#endif
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (detail != null) detail.Reason = "exception";
                // 规则执行失败静默，不影响主程序
            }
            return false;
        }

#if !SONICROUTE_NATIVE
        private static bool WithApp(string processName, Func<AudioAppInfo, bool> action, ExecutionHistoryStep? detail = null)
        {
            var app = ResolveAppTarget(processName);
            if (app == null && detail != null) detail.Reason = "app_unavailable";
            if (app != null && detail != null)
            { detail.TargetPid = app.IsExternal ? null : (int?)app.ProcessId; detail.TargetSourceId = app.ExternalSourceId; if (app.IsExternal) detail.TargetApp = AppDisplayName.Get(app); }
            return app != null && action(app);
        }

        private static bool BatchSucceeded((int Succeeded, int Total) result, ExecutionHistoryStep? detail)
        {
            if (detail != null) { detail.SucceededTargets = result.Succeeded; detail.TotalTargets = result.Total; }
            if (result.Total > 0 && result.Succeeded == result.Total) return true;
            if (detail != null) detail.Reason = result.Total == 0 ? "no_sessions" : "partial_failure";
            return false;
        }

        private static bool ChangeEndpoint(AutoRuleStep step, string id)
        {
            if (AutoRuleActions.SetsVolume(step.Action)) return SystemVolumeService.SetVolumePercent(id, MathEx.Clamp(step.Volume, 0, 100));
            if (AutoRuleActions.AdjustsVolume(step.Action)) return SystemVolumeService.AdjustVolumePercent(id, MathEx.Clamp(step.VolumeDelta, -100, 100)).Applied;
            return AutoRuleActions.SetsMute(step.Action) ? SystemVolumeService.SetMute(id, step.Muted)
                : SystemVolumeService.ToggleMuteChecked(id).Applied;
        }

        private static bool WithDevice(string deviceId, EDataFlow flow, Func<string, bool> action, ExecutionHistoryStep? detail)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || AudioService.IsSystemDefault(deviceId))
            { if (detail != null) detail.Reason = "device_not_selected"; return false; }
            // A missing or wrong-flow target never falls back to another device.
            var target = AudioService.GetDevices(flow).FirstOrDefault(device => string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            { if (detail != null) detail.Reason = "device_unavailable"; return false; }
            if (detail != null) { detail.TargetDeviceId = target.Id; detail.TargetDeviceName = target.DisplayName; }
            return action(target.Id);
        }

        /// <summary>切换系统默认播放 / 录音设备（空或系统默认虚拟 id = 无操作失败，避免把系统默认"还原"成无意义状态）。</summary>
        private static bool SetSystemDevice(EDataFlow flow, string deviceId, ExecutionHistoryStep? detail = null)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || AudioService.IsSystemDefault(deviceId))
            { if (detail != null) detail.Reason = "device_not_selected"; return false; }
            var r = SystemDefaultDeviceService.SetDefault(flow, deviceId);
            if (detail != null)
            {
                detail.TargetDeviceId = deviceId;
            }
            return r.Success;
        }

        /// <summary>按进程名解析当前有音频会话的应用 PID（进程名不区分大小写，不含扩展名）。</summary>
        private static AudioAppInfo? ResolveAppTarget(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return null;
            var apps = ApplicationAudio.GetApps();
            string cleanName = NormalizeAppName(processName);
            var app = apps.FirstOrDefault(a => string.Equals(a.ProcessName, cleanName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
            if (app == null)
            {
                // 进程名匹配不到时再按显示名兜底（如部分会话 DisplayName 与进程名不同）
                app = apps.FirstOrDefault(a => string.Equals(a.Label, processName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(a.Label, cleanName, StringComparison.OrdinalIgnoreCase));
            }
            return app;
        }

        private static bool ApplyEndpointForApp(string processName, EDataFlow flow, string deviceId, ExecutionHistoryStep? detail = null)
        {
            var app = ResolveAppTarget(processName);
            if (app == null) { if (detail != null) detail.Reason = "app_unavailable"; return false; }
            if (detail != null)
            { detail.TargetPid = app.IsExternal ? null : (int?)app.ProcessId; detail.TargetSourceId = app.ExternalSourceId; if (app.IsExternal) detail.TargetApp = AppDisplayName.Get(app); }
            string target = string.IsNullOrWhiteSpace(deviceId)
                ? AudioService.SystemDefaultDeviceId  // 空 = 还原跟随系统默认
                : deviceId;
            var r = ApplicationAudio.ApplyEndpoint(app, flow, target);
            return r.Success;
        }

#endif
        /// <summary>
        /// 执行启动程序动作（v1.18 起按启动项执行，每项独立打开方式）。
        /// - 启动模式 0（全部启动）：逐个执行全部启动项；启动模式 1（随机启动一个）：随机选一个完整启动项执行。
        /// - 单项执行见 <see cref="LaunchOne"/>：打开方式为空 = Windows 默认方式，非空 = 用该 EXE 打开并把目标路径作为参数。
        /// </summary>
        private static bool LaunchPrograms(List<AutoLaunchItem> items, int mode)
        {
            if (items == null || items.Count == 0) return false;

            // 随机启动一个：只随机挑选启动项，不改变该启动项自身的打开方式
            if (mode == 1)
                return LaunchOne(items[NextRandom(items.Count)]);

            bool any = false;
            foreach (var item in items)
            {
                if (LaunchOne(item)) any = true;
            }
            return any;
        }

        /// <summary>
        /// 启动单个启动项。
        /// 打开方式为空 → 默认方式（.exe 直接启动，其他文件交给 Windows 当前文件关联程序）；
        /// 打开方式非空且该 EXE 存在 → 启动该 EXE，目标路径作为参数传入（QQ音乐.exe "音乐.mp3"）；
        /// 打开方式指向的 EXE 已不存在时回退默认方式，避免启动项直接失效。
        /// </summary>
        private static bool LaunchOne(AutoLaunchItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Path)) return false;
            try
            {
                var target = item.Path.Trim();
                var openWith = (item.OpenWith ?? "").Trim();
                if (openWith.Length > 0 && File.Exists(openWith))
                {
                    // 目标文件是参数，打开方式指定的 EXE 才是实际启动程序
                    Process.Start(new ProcessStartInfo(openWith)
                    {
                        Arguments = QuoteArg(target),
                        UseShellExecute = true
                    });
                    return true;
                }
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                return true;
            }
            catch { return false; }
        }

        /// <summary>参数加引号（含空格路径安全；内部双引号转义）。</summary>
        private static string QuoteArg(string value)
        {
            var s = (value ?? "").Replace("\"", "\\\"");
            return "\"" + s + "\"";
        }

        private static bool RunPowerShells(List<string> scripts)
        {
            bool any = false;
            foreach (var script in scripts)
            {
                if (string.IsNullOrWhiteSpace(script)) continue;
                try
                {
                    var psi = new ProcessStartInfo("powershell.exe")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    if (script.TrimEnd().EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) && File.Exists(script))
                    {
                        psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\"";
                    }
                    else
                    {
                        psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" +
                            script.Replace("\"", "`\"") + "\"";
                    }
                    Process.Start(psi);
                    any = true;
                }
                catch { }
            }
            return any;
        }

        /// <summary>显示自定义 OSD（主标题 / 副标题；空标题时用默认「自动化」）。</summary>
#if !SONICROUTE_NATIVE
        private static bool ShowCustomOsd(string title, string text)
        {
            try
            {
                var app = System.Windows.Application.Current as App;
                if (app == null) return false;
                var t = string.IsNullOrWhiteSpace(title) ? L10n.T("Auto.OsdDefaultTitle") : title;
                var dispatcher = System.Windows.Application.Current.Dispatcher;
                if (dispatcher.CheckAccess())
                    app.ShowOsd(t, text ?? "");
                else
                    dispatcher.BeginInvoke(() => app.ShowOsd(t, text ?? ""));
                return true;
            }
            catch { return false; }
        }
#endif
    }
}
