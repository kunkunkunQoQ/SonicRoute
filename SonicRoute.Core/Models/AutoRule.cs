using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SonicRoute.Core.Models
{
    /// <summary>自动化规则触发方式。</summary>
    [JsonConverter(typeof(StoredRuleEnum<AutoRuleTrigger>))]
    public enum AutoRuleTrigger
    {
        /// <summary>按下快捷键（全局）</summary>
        Hotkey = 0,

        /// <summary>打开某个应用时（进程启动）</summary>
        AppStart = 1,

        /// <summary>切换到某个应用时（前台窗口变化）</summary>
        AppSwitch = 2,

        /// <summary>关闭某个应用时（进程退出）</summary>
        AppExit = 3,

        /// <summary>定时（计划任务：仅一次 / 每天 / 每周，见 Schedule* 字段）</summary>
        Schedule = 4,

        /// <summary>SonicRoute 本次进程启动完成时（每次启动只触发一次）。</summary>
        Startup = 5,

        /// <summary>外部音频源接入时（仅 Full 版：蓝牙 / Android / AirPlay / Windows Link）。</summary>
        ExternalAudioConnected = 6,

        /// <summary>外部音频源断开时（仅 Full 版：蓝牙 / Android / AirPlay / Windows Link）。</summary>
        ExternalAudioDisconnected = 7,
        Plugin = 8
    }

    /// <summary>跨设备外部音频源的统一身份与类别匹配器（纯字符串逻辑，Full/Lite/net48 通用）。</summary>
    public static class ExternalAudioSelectors
    {
        public const string Any = "ext:any";
        public const string Bluetooth = "ext:bluetooth";
        public const string Android = "ext:android";
        public const string AirPlay = "ext:airplay";
        public const string WindowsLink = "ext:windows";

        public static bool IsCategorySelector(string? value) =>
            string.Equals(value, Any, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, Bluetooth, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, Android, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, AirPlay, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, WindowsLink, StringComparison.OrdinalIgnoreCase);

        public static bool IsExternalSelector(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string v = value!.Trim();
            return IsCategorySelector(v) ||
                   v.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) ||
                   v.StartsWith("bluetooth-source:", StringComparison.OrdinalIgnoreCase) ||
                   v.StartsWith("pc-link:", StringComparison.OrdinalIgnoreCase) ||
                   v.StartsWith("pc-system:", StringComparison.OrdinalIgnoreCase) ||
                   v.StartsWith("airplay-source:", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(v, "airplay:receiver", StringComparison.OrdinalIgnoreCase) ||
                   v.StartsWith("android:", StringComparison.OrdinalIgnoreCase) ||
                   (v.IndexOf('\n') > 0 && (
                       v.StartsWith("device:", StringComparison.OrdinalIgnoreCase) ||
                       v.StartsWith("app:", StringComparison.OrdinalIgnoreCase) ||
                       v.StartsWith("endpoint:", StringComparison.OrdinalIgnoreCase)));
        }

        public static string DetectCategory(string? processName, string? externalPreferenceKey, string? externalSourceId)
        {
            static string Classify(string? candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate)) return "";
                string v = candidate!.Trim();
                if (v.StartsWith("ext:", StringComparison.OrdinalIgnoreCase)) v = v.Substring(4);
                if (v.StartsWith("bluetooth-source:", StringComparison.OrdinalIgnoreCase)) return Bluetooth;
                if (v.StartsWith("pc-link:", StringComparison.OrdinalIgnoreCase)) return WindowsLink;
                if (string.Equals(v, "airplay:receiver", StringComparison.OrdinalIgnoreCase) ||
                    v.StartsWith("airplay-source:", StringComparison.OrdinalIgnoreCase) ||
                    v.StartsWith("airplay:", StringComparison.OrdinalIgnoreCase)) return AirPlay;
                if (v.StartsWith("android:", StringComparison.OrdinalIgnoreCase) ||
                    (v.IndexOf('\n') > 0 && (
                        v.StartsWith("device:", StringComparison.OrdinalIgnoreCase) ||
                        v.StartsWith("app:", StringComparison.OrdinalIgnoreCase) ||
                        v.StartsWith("endpoint:", StringComparison.OrdinalIgnoreCase))))
                    return Android;
                return "";
            }

            string cat = Classify(externalPreferenceKey);
            if (cat.Length > 0) return cat;
            cat = Classify(processName);
            if (cat.Length > 0) return cat;
            return Classify(externalSourceId);
        }

        public static bool Matches(string? selector, string? processName, string? externalPreferenceKey, string? externalSourceId)
        {
            string? trimmed = selector?.Trim();
            if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, Any, StringComparison.OrdinalIgnoreCase))
            {
                string cat = DetectCategory(processName, externalPreferenceKey, externalSourceId);
                return cat.Length > 0;
            }
            if (IsCategorySelector(trimmed))
            {
                string cat = DetectCategory(processName, externalPreferenceKey, externalSourceId);
                return string.Equals(cat, trimmed, StringComparison.OrdinalIgnoreCase);
            }

            string bare = trimmed!.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) ? trimmed.Substring(4) : trimmed;
            static bool Eq(string? a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a!.Trim(), b, StringComparison.OrdinalIgnoreCase);

            if (Eq(externalPreferenceKey, bare) || Eq(externalSourceId, bare) || Eq(processName, bare))
                return true;
            if (!string.IsNullOrWhiteSpace(externalPreferenceKey) &&
                string.Equals("ext:" + externalPreferenceKey!.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                return true;
            // Support Android preference key matching legacy "android:<package>" selector and vice versa.
            if (!string.IsNullOrWhiteSpace(externalPreferenceKey))
            {
                int nl = externalPreferenceKey!.IndexOf('\n');
                if (nl > 0 && nl < externalPreferenceKey.Length - 1)
                {
                    string pkg = externalPreferenceKey.Substring(nl + 1);
                    if (string.Equals(bare, "android:" + pkg, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }
    }

    /// <summary>自动化规则执行的操作。</summary>
    [JsonConverter(typeof(StoredRuleEnum<AutoRuleAction>))]
    public enum AutoRuleAction
    {
        /// <summary>切换系统播放设备</summary>
        SetSystemOutput = 0,

        /// <summary>切换系统录音设备</summary>
        SetSystemInput = 1,

        /// <summary>调整系统音量（0~100）</summary>
        SetSystemVolume = 2,

        /// <summary>系统静音 / 取消静音（切换）</summary>
        ToggleSystemMute = 3,

        /// <summary>调整指定应用音量（0~100）</summary>
        SetAppVolume = 4,

        /// <summary>指定应用静音 / 取消静音（切换）</summary>
        ToggleAppMute = 5,

        /// <summary>切换指定应用的播放设备</summary>
        SetAppOutput = 6,

        /// <summary>切换指定应用的录音设备</summary>
        SetAppInput = 7,

        /// <summary>启动程序</summary>
        LaunchProgram = 8,

        /// <summary>运行 PowerShell 脚本</summary>
        RunPowerShell = 9,

        /// <summary>显示 OSD（自定义主标题 / 副标题）</summary>
        ShowOsd = 10,

        /// <summary>将系统播放静音设为指定状态。</summary>
        SetSystemMute = 11,

        /// <summary>将应用播放静音设为指定状态。</summary>
        SetAppMute = 12,

        /// <summary>增减系统音量。</summary>
        AdjustSystemVolume = 13,

        /// <summary>增减应用音量。</summary>
        AdjustAppVolume = 14,

        /// <summary>将全局麦克风静音设为指定状态。</summary>
        SetGlobalMicMute = 15,

        /// <summary>切换全局麦克风静音。</summary>
        ToggleGlobalMicMute = 16,

        /// <summary>直接执行另一条已保存规则，不等待其自动触发。</summary>
        ExecuteRule = 17,

        /// <summary>设置指定录音设备的静音状态，不改变系统默认设备。</summary>
        SetMicrophoneMute = 18,

        /// <summary>切换指定录音设备的静音状态，不改变系统默认设备。</summary>
        ToggleMicrophoneMute = 19,
        SetPlaybackDeviceVolume = 20,
        AdjustPlaybackDeviceVolume = 21,
        SetPlaybackDeviceMute = 22,
        TogglePlaybackDeviceMute = 23,
        SetDefaultInputVolume = 24,
        AdjustDefaultInputVolume = 25,
        SetDefaultInputMute = 26,
        ToggleDefaultInputMute = 27,
        SetAppInputMute = 28,
        ToggleAppInputMute = 29,
        SetAllAppsVolume = 30,
        AdjustAllAppsVolume = 31,
        SetAllAppsMute = 32,
        ToggleAllAppsMute = 33,
        ResetAllAppRouting = 34,
        ShowQuickPanel = 35,
        HideQuickPanel = 36,
        SetCurrentAppInputMute = 37,
        ToggleCurrentAppInputMute = 38,
        // 39 and 40 are retired wire values; never assign them to new actions.
        CycleGroupOutput = 41,
        CycleGroupInput = 42,
        Plugin = 43
    }

    /// <summary>编辑器、校验和摘要共用参数语义，不复制多份动作名单。</summary>
    public static class AutoRuleActions
    {
        public static bool GroupOnly(AutoRuleAction a) => a is AutoRuleAction.CycleGroupOutput or AutoRuleAction.CycleGroupInput;
        public static bool CanTargetGroup(AutoRuleAction a) => GroupOnly(a) || a is AutoRuleAction.SetAppVolume
            or AutoRuleAction.AdjustAppVolume or AutoRuleAction.SetAppMute or AutoRuleAction.ToggleAppMute
            or AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput;
        public static bool NeedsApp(AutoRuleAction a) => GroupOnly(a) || a is AutoRuleAction.SetAppVolume or AutoRuleAction.AdjustAppVolume
            or AutoRuleAction.SetAppMute or AutoRuleAction.ToggleAppMute or AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput
            or AutoRuleAction.SetAppInputMute or AutoRuleAction.ToggleAppInputMute;
        public static bool NeedsDevice(AutoRuleAction a) => a is AutoRuleAction.SetSystemOutput or AutoRuleAction.SetSystemInput
            or AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput or AutoRuleAction.SetMicrophoneMute or AutoRuleAction.ToggleMicrophoneMute
            or AutoRuleAction.SetPlaybackDeviceVolume or AutoRuleAction.AdjustPlaybackDeviceVolume or AutoRuleAction.SetPlaybackDeviceMute or AutoRuleAction.TogglePlaybackDeviceMute;
        public static bool UsesCaptureDevice(AutoRuleAction a) => a is AutoRuleAction.SetSystemInput or AutoRuleAction.SetAppInput
            or AutoRuleAction.SetMicrophoneMute or AutoRuleAction.ToggleMicrophoneMute;
        public static bool SetsVolume(AutoRuleAction a) => a is AutoRuleAction.SetSystemVolume or AutoRuleAction.SetAppVolume
            or AutoRuleAction.SetPlaybackDeviceVolume or AutoRuleAction.SetDefaultInputVolume or AutoRuleAction.SetAllAppsVolume;
        public static bool AdjustsVolume(AutoRuleAction a) => a is AutoRuleAction.AdjustSystemVolume or AutoRuleAction.AdjustAppVolume
            or AutoRuleAction.AdjustPlaybackDeviceVolume or AutoRuleAction.AdjustDefaultInputVolume or AutoRuleAction.AdjustAllAppsVolume;
        public static bool SetsMute(AutoRuleAction a) => a is AutoRuleAction.SetSystemMute or AutoRuleAction.SetAppMute
            or AutoRuleAction.SetGlobalMicMute or AutoRuleAction.SetMicrophoneMute or AutoRuleAction.SetPlaybackDeviceMute
            or AutoRuleAction.SetDefaultInputMute or AutoRuleAction.SetAppInputMute or AutoRuleAction.SetCurrentAppInputMute or AutoRuleAction.SetAllAppsMute;
    }

    /// <summary>
    /// 启动程序动作中的一个启动项（v1.18 起，每个条目独立保存路径与打开方式）。
    /// </summary>
    public sealed class AutoLaunchItem
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

        /// <summary>要启动的文件 / 程序路径。</summary>
        public string Path { get; set; } = "";

        /// <summary>
        /// 打开方式（用于打开该启动项的 EXE 完整路径）。
        /// 空 = 默认方式：.exe 直接启动，其他文件交给 Windows 当前文件关联程序；
        /// 非空 = 启动该 EXE，并把 <see cref="Path"/> 作为参数传入。
        /// </summary>
        public string OpenWith { get; set; } = "";

        /// <summary>
        /// 打开方式的显示名（仅用于界面展示，可由 EXE 动态获取；不参与执行逻辑）。
        /// 程序被移动或卸载时以 <see cref="OpenWith"/> 为准。
        /// </summary>
        public string OpenWithName { get; set; } = "";
    }

    /// <summary>
    /// 自动化规则中的一个操作步骤（一个规则可含多个步骤，按顺序执行）。
    /// </summary>
    public sealed class AutoRuleStep
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

        /// <summary>执行的操作。</summary>
        public AutoRuleAction Action { get; set; } = AutoRuleAction.SetSystemOutput;

        /// <summary>ExecuteRule 的目标规则 Id；改名不影响调用。</summary>
        public string TargetRuleId { get; set; } = "";

        /// <summary>应用控制的目标进程名（SetAppVolume / ToggleAppMute / SetAppOutput / SetAppInput）。</summary>
        public string TargetApp { get; set; } = "";

        /// <summary>目标设备短 ID；应用路由可跟随系统默认，指定麦克风静音只接受实际录音设备。</summary>
        public string TargetDeviceId { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? PluginParameters { get; set; }

        /// <summary>音量（SetSystemVolume / SetAppVolume，0~100）。</summary>
        public int Volume { get; set; } = 50;

        /// <summary>相对音量变化（-100~100，默认 +5）。</summary>
        public int VolumeDelta { get; set; } = 5;

        /// <summary>明确设置静音动作的目标状态（默认静音）。</summary>
        public bool Muted { get; set; } = true;

        /// <summary>执行该步骤前的启动延时（毫秒，0 = 立即执行）。</summary>
        public int DelayMs { get; set; }

        /// <summary>可选：仅本步骤失败时停止本规则后续操作；缺少字段默认关闭。</summary>
        public bool StopOnFailure { get; set; } = false;

        /// <summary>OSD 主标题（ShowOsd 操作）。</summary>
        public string OsdTitle { get; set; } = "";

        /// <summary>OSD 副标题（ShowOsd 操作）。</summary>
        public string OsdText { get; set; } = "";

        /// <summary>
        /// PowerShell 脚本路径 / 命令（RunPowerShell），支持多个。
        /// LaunchProgram 自 v1.18 起改用 <see cref="LaunchItems"/>；该字段在 LaunchProgram 中仅作为旧配置兼容来源
        /// （读取时由 <see cref="EffectiveLaunchItems"/> 转换，保存时同步写入路径镜像，便于旧版本降级读取）。
        /// </summary>
        public List<string> ProgramPaths { get; set; } = new();

        /// <summary>启动项列表（LaunchProgram，v1.18 起；每项独立保存路径与打开方式）。</summary>
        public List<AutoLaunchItem> LaunchItems { get; set; } = new();

        /// <summary>启动模式（LaunchProgram）：0 = 全部启动，1 = 随机启动一个。</summary>
        public int LaunchMode { get; set; }

        /// <summary>
        /// 取当前启动项（严格：只认 <see cref="LaunchItems"/>，不做旧配置回退）。
        /// 保存与校验用此方法：否则用户删光启动项后，<see cref="ProgramPaths"/> 镜像会把已删除的项"复活"。
        /// </summary>
        public List<AutoLaunchItem> CurrentLaunchItems()
        {
            return (LaunchItems ?? new List<AutoLaunchItem>())
                .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Path))
                .Select(i => new AutoLaunchItem
                {
                    AdditionalFields = i.AdditionalFields == null ? null : new(i.AdditionalFields),
                    Path = i.Path.Trim(),
                    OpenWith = (i.OpenWith ?? "").Trim(),
                    OpenWithName = (i.OpenWithName ?? "").Trim()
                })
                .ToList();
        }

        /// <summary>
        /// 取规范化后的启动项列表，统一供执行与编辑器载入使用。
        /// 兼容旧配置：<see cref="LaunchItems"/> 为空而 <see cref="ProgramPaths"/> 有值时，按路径逐个转换（打开方式为空 = 默认方式），
        /// 因此旧自动化规则的启动行为完全不变。
        /// </summary>
        public List<AutoLaunchItem> EffectiveLaunchItems()
        {
            var list = CurrentLaunchItems();
            if (list.Count == 0 && ProgramPaths != null)
            {
                list = ProgramPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => new AutoLaunchItem { Path = p.Trim(), OpenWith = "" })
                    .ToList();
            }
            return list;
        }

        /// <summary>
        /// 复制一个步骤（编辑器载入规则时使用，避免直接改动存储中的对象）。
        /// ⚠️ 新增字段必须同步复制。v1.18 曾因漏拷 <see cref="LaunchItems"/> 与 <see cref="LaunchMode"/>，
        /// 导致「随机启动一个」与各启动项的打开方式在编辑器载入后被重置、保存后从脚本文件中消失。
        /// </summary>
        public AutoRuleStep Clone() => new()
        {
            AdditionalFields = AdditionalFields == null ? null : new(AdditionalFields),
            Action = Action,
            TargetRuleId = TargetRuleId ?? "",
            TargetApp = TargetApp ?? "",
            TargetDeviceId = TargetDeviceId ?? "",
            PluginParameters = PluginParameters == null ? null : new(PluginParameters),
            Volume = Volume,
            VolumeDelta = VolumeDelta,
            Muted = Muted,
            DelayMs = DelayMs,
            StopOnFailure = StopOnFailure,
            OsdTitle = OsdTitle ?? "",
            OsdText = OsdText ?? "",
            ProgramPaths = new List<string>(ProgramPaths ?? new List<string>()),
            LaunchItems = Action == AutoRuleAction.LaunchProgram
                ? EffectiveLaunchItems()
                : new List<AutoLaunchItem>(),
            LaunchMode = LaunchMode
        };

        /// <summary>
        /// 生成用于持久化的步骤副本（保存规则时使用）。
        /// - 启动程序：写入 <see cref="LaunchItems"/> 与 <see cref="LaunchMode"/>（新配置的唯一真实数据源），
        ///   并同步写入 <see cref="ProgramPaths"/> 路径镜像——镜像只用于旧版本降级读取，不会被反读回覆盖启动项。
        /// - 其他动作：ProgramPaths 原样保留（RunPowerShell 使用）。
        /// </summary>
        public AutoRuleStep ToPersisted()
        {
            bool isLaunch = Action == AutoRuleAction.LaunchProgram;
            var items = isLaunch ? CurrentLaunchItems() : new List<AutoLaunchItem>();
            return new AutoRuleStep
            {
                AdditionalFields = AdditionalFields == null ? null : new(AdditionalFields),
                Action = Action,
                TargetRuleId = TargetRuleId ?? "",
                TargetApp = TargetApp ?? "",
                TargetDeviceId = TargetDeviceId ?? "",
                PluginParameters = Action == AutoRuleAction.Plugin && PluginParameters != null ? new(PluginParameters) : null,
                Volume = Volume,
                VolumeDelta = Math.Max(-100, Math.Min(100, VolumeDelta)),
                Muted = Muted,
                DelayMs = DelayMs,
                StopOnFailure = StopOnFailure,
                OsdTitle = OsdTitle ?? "",
                OsdText = OsdText ?? "",
                LaunchItems = items,
                LaunchMode = isLaunch && LaunchMode == 1 ? 1 : 0,
                ProgramPaths = isLaunch
                    ? items.Select(i => i.Path).ToList()
                    : new List<string>((ProgramPaths ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)))
            };
        }
    }

    /// <summary>自动化规则附加前置条件类型（AND 组合）。</summary>
    [JsonConverter(typeof(StoredRuleEnum<AutoRuleConditionKind>))]
    public enum AutoRuleConditionKind
    {
        /// <summary>指定音频设备当前在线（播放或录音设备 ID / 名称）。</summary>
        DeviceOnline = 0,

        /// <summary>指定进程当前正在运行（进程名，不含路径，忽略 .exe 后缀）。</summary>
        ProcessRunning = 1,

        /// <summary>本地时间处于指定时间段内（HH:mm ~ HH:mm，支持跨午夜）。</summary>
        TimeWindow = 2,
        Plugin = 3
    }

    /// <summary>自动化规则前置条件条目。</summary>
    public sealed class AutoRuleCondition
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

        public AutoRuleConditionKind Kind { get; set; } = AutoRuleConditionKind.DeviceOnline;

        /// <summary>DeviceOnline 的设备 ID/名称，或 ProcessRunning 的进程名。</summary>
        public string Target { get; set; } = "";

        /// <summary>TimeWindow 起始时间（HH:mm）。</summary>
        public string StartTime { get; set; } = "";

        /// <summary>TimeWindow 结束时间（HH:mm）。</summary>
        public string EndTime { get; set; } = "";

        public AutoRuleCondition Clone() => new()
        {
            AdditionalFields = AdditionalFields == null ? null : new(AdditionalFields),
            Kind = Kind,
            Target = Target ?? "",
            StartTime = StartTime ?? "",
            EndTime = EndTime ?? ""
        };
    }

    /// <summary>单条规则导出/分享封包（.srrule 或剪贴板 JSON）。</summary>
    public sealed class SingleRuleTransferEnvelope
    {
        public const string FormatName = "SonicRoute.Rule";
        public const int CurrentVersion = 1;

        public string Format { get; set; } = FormatName;
        public int Version { get; set; } = CurrentVersion;
        public AutoRule? Rule { get; set; }
    }

    /// <summary>
    /// 自动化规则（极简）：触发条件 + 一个或多个操作步骤。
    /// 持久化于 %LocalAppData%\SonicRoute\Automation\{规则名称}.json（见 AutoRuleStore）。
    /// 应用/设备均按进程名 / 设备短 ID 记忆（不记 PID）。
    /// </summary>
    public sealed class AutoRule
    {
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

        /// <summary>规则唯一 ID（快捷键注册键 Rule:{Id}）。</summary>
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>规则名称。</summary>
        public string Name { get; set; } = "";

        /// <summary>自动触发启用状态；停用时不注册/监听，仍可明确手动运行。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>触发方式。</summary>
        public AutoRuleTrigger Trigger { get; set; } = AutoRuleTrigger.Hotkey;

        /// <summary>快捷键组合（Hotkey 触发；空 = 未绑定）。</summary>
        public string Hotkey { get; set; } = "";

        /// <summary>触发目标应用进程名（AppStart / AppSwitch / AppExit 触发；空 = 任意应用）。</summary>
        public string TriggerApp { get; set; } = "";

        /// <summary>定时计划模式（Schedule 触发）：0=仅一次 1=每天 2=每周。</summary>
        public int ScheduleMode { get; set; }

        /// <summary>执行时间（HH:mm，三种模式共用）。</summary>
        public string ScheduleTime { get; set; } = "";

        /// <summary>每周：执行星期（DayOfWeek 数值 0-6，可多选）。</summary>
        public List<int> ScheduleWeekdays { get; set; } = new();

        /// <summary>最近一次已执行的调度时刻（yyyy-MM-dd HH:mm），用于防止同一时刻重复执行。</summary>
        public string LastRunKey { get; set; } = "";

        /// <summary>AppStart / AppSwitch 触发条件结束时自动恢复受本规则修改的原始状态。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool AutoRestoreOnEnd { get; set; }

        /// <summary>两次自动触发之间的冷却时间（毫秒，0 = 无冷却，最大 600000）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int CooldownMs { get; set; }

        /// <summary>附加前置条件（AND 组合，全部满足才执行；null/空表示无前置条件）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<AutoRuleCondition>? Conditions { get; set; }

        /// <summary>执行的操作步骤（多操作，按顺序执行；为空时兼容旧配置，回退用 Action 等单操作字段）。</summary>
        public List<AutoRuleStep> Actions { get; set; } = new();

        /// <summary>执行的操作（旧单操作字段，兼容旧配置；新数据与 Actions[0] 同步）。</summary>
        public AutoRuleAction Action { get; set; } = AutoRuleAction.SetSystemOutput;

        /// <summary>首步骤规则目标的兼容镜像。</summary>
        public string TargetRuleId { get; set; } = "";

        /// <summary>应用控制的目标进程名（旧字段，兼容旧配置；对应 Actions[0].TargetApp）。</summary>
        public string TargetApp { get; set; } = "";

        /// <summary>目标设备短 ID（旧字段，兼容旧配置；对应 Actions[0].TargetDeviceId）。</summary>
        public string TargetDeviceId { get; set; } = "";

        /// <summary>音量（旧字段，兼容旧配置；对应 Actions[0].Volume）。</summary>
        public int Volume { get; set; } = 50;

        /// <summary>相对音量变化（首步骤兼容镜像）。</summary>
        public int VolumeDelta { get; set; } = 5;

        /// <summary>明确设置静音状态（首步骤兼容镜像）。</summary>
        public bool Muted { get; set; } = true;

        /// <summary>步骤启动延时毫秒（旧字段，兼容旧配置；对应 Actions[0].DelayMs）。</summary>
        public int DelayMs { get; set; }

        /// <summary>OSD 主标题（旧字段，兼容旧配置；对应 Actions[0].OsdTitle）。</summary>
        public string OsdTitle { get; set; } = "";

        /// <summary>OSD 副标题（旧字段，兼容旧配置；对应 Actions[0].OsdText）。</summary>
        public string OsdText { get; set; } = "";

        /// <summary>启动程序路径 / PowerShell 脚本（旧字段，兼容旧配置；对应 Actions[0].ProgramPaths 首项）。</summary>
        public string ProgramPath { get; set; } = "";

        /// <summary>获取独立步骤副本；旧单步骤规则统一在这里兼容。</summary>
        public List<AutoRuleStep> CloneSteps()
        {
            if (Actions?.Count > 0) return Actions.Where(step => step != null).Select(step => step.Clone()).ToList();
            return new List<AutoRuleStep>
            {
                new AutoRuleStep
                {
                    Action = Action, TargetRuleId = TargetRuleId ?? "", TargetApp = TargetApp ?? "", TargetDeviceId = TargetDeviceId ?? "",
                    Volume = Volume, VolumeDelta = VolumeDelta, Muted = Muted, DelayMs = DelayMs,
                    OsdTitle = OsdTitle ?? "", OsdText = OsdText ?? "",
                    ProgramPaths = string.IsNullOrWhiteSpace(ProgramPath)
                        ? new List<string>() : new List<string> { ProgramPath }
                }.Clone()
            };
        }

        /// <summary>规范化保存步骤并同步首步骤镜像，编辑/复制共用，避免漏字段。</summary>
        public void SetSteps(IEnumerable<AutoRuleStep> steps)
        {
            Actions = steps.Select(step => step.ToPersisted()).ToList();
            if (Actions.Count == 0) return;
            var first = Actions[0];
            TargetRuleId = first.TargetRuleId;
            Action = first.Action; TargetApp = first.TargetApp; TargetDeviceId = first.TargetDeviceId;
            Volume = first.Volume; VolumeDelta = first.VolumeDelta; Muted = first.Muted; DelayMs = first.DelayMs;
            OsdTitle = first.OsdTitle; OsdText = first.OsdText;
            ProgramPath = first.ProgramPaths.FirstOrDefault() ?? "";
        }

        /// <summary>保持身份及兼容字段的深副本；调用方编辑不会改变存储缓存。</summary>
        public AutoRule Clone()
        {
            var copy = (AutoRule)MemberwiseClone();
            if (AdditionalFields != null) copy.AdditionalFields = new(AdditionalFields);
            copy.ScheduleWeekdays = new List<int>(ScheduleWeekdays ?? new List<int>());
            copy.Conditions = Conditions is { Count: > 0 }
                ? Conditions.Where(c => c != null).Select(c => c.Clone()).ToList()
                : null;
            copy.Actions = (Actions ?? new List<AutoRuleStep>()).Where(step => step != null).Select(step => step.Clone()).ToList();
            return copy;
        }

        /// <summary>复制成新规则：新身份、深复制步骤/星期、默认禁用，清快捷键及执行记录。</summary>
        public AutoRule CopyAsNew(string name)
        {
            var copy = new AutoRule
            {
                AdditionalFields = AdditionalFields == null ? null : new(AdditionalFields),
                Name = name, Enabled = false, Trigger = Trigger, TriggerApp = TriggerApp ?? "",
                AutoRestoreOnEnd = AutoRestoreOnEnd,
                CooldownMs = CooldownMs,
                Conditions = Conditions is { Count: > 0 }
                    ? Conditions.Where(c => c != null).Select(c => c.Clone()).ToList()
                    : null,
                ScheduleMode = ScheduleMode, ScheduleTime = ScheduleTime ?? "",
                ScheduleWeekdays = new List<int>(ScheduleWeekdays ?? new List<int>())
            };
            copy.SetSteps(CloneSteps());
            return copy;
        }
    }
}
