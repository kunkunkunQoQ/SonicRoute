using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.Core.Compat;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;

namespace SonicRoute.Core
{
    public readonly record struct BackgroundImagePosition(float X, float Y)
    {
        public const float MinScale = 0.2f;

        // Zero in the config represents the original crop size, including configs without Scale.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public float Scale { get; init; }

        public float GetScale() => Scale > 0f && !float.IsInfinity(Scale) ? Math.Max(MinScale, Scale) : 1f;

        public BackgroundImagePosition Clamped() =>
            new(Clamp(X), Clamp(Y)) { Scale = ToStoredScale(GetScale()) };

        public static float ToStoredScale(float scale) => Math.Abs(scale - 1f) < .0001f ? 0f : scale;

        private static float Clamp(float value) => float.IsNaN(value) || float.IsInfinity(value)
            ? 0f : Math.Min(1f, Math.Max(-1f, value));
    }

    public readonly record struct BackgroundPanelPositions(BackgroundImagePosition? Quick, BackgroundImagePosition? Extra,
        BackgroundImagePosition? Device)
    {
        internal BackgroundPanelPositions Clamped() => new(Quick?.Clamped(), Extra?.Clamped(), Device?.Clamped());
    }

    public readonly record struct MainWindowPlacement(int Left, int Top, int Width, int Height, bool Maximized = false)
    {
        public const int MinDimension = 100;
        public const int MaxDimension = 16384;
        public const int MinCoordinate = -100000;
        public const int MaxCoordinate = 100000;

        public MainWindowPlacement? Normalized() =>
            Width > 0 && Height > 0
                ? new MainWindowPlacement(
                    MathEx.Clamp(Left, MinCoordinate, MaxCoordinate),
                    MathEx.Clamp(Top, MinCoordinate, MaxCoordinate),
                    MathEx.Clamp(Width, MinDimension, MaxDimension),
                    MathEx.Clamp(Height, MinDimension, MaxDimension),
                    Maximized)
                : null;
    }

    public sealed class CanvasPoint
    {
        public float X { get; set; }
        public float Y { get; set; }
        public bool Auto { get; set; }
    }

    public sealed class AppCanvasLayout
    {
        public const int MaxDevices = 64;
        public const string AppCardKey = "app";

        public float Zoom { get; set; } = 1f;
        public float PanX { get; set; }
        public float PanY { get; set; }
        public CanvasPoint? AppNode { get; set; }
        public Dictionary<string, CanvasPoint> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RaisedCards { get; set; } = new();

        public AppCanvasLayout Snapshot()
        {
            var copy = new AppCanvasLayout
            {
                Zoom = ClampFloat(Zoom, 0.35f, 1.8f, 1f),
                PanX = ClampFloat(PanX, -10000f, 10000f, 0f),
                PanY = ClampFloat(PanY, -10000f, 10000f, 0f),
                AppNode = CopyPoint(AppNode),
                Devices = new Dictionary<string, CanvasPoint>(StringComparer.OrdinalIgnoreCase),
            };
            if (Devices != null)
            {
                int count = 0;
                foreach (var pair in Devices)
                {
                    if (count >= MaxDevices) break;
                    if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                    var pt = CopyPoint(pair.Value);
                    if (pt == null) continue;
                    copy.Devices[pair.Key] = pt;
                    count++;
                }
            }
            if (RaisedCards != null && RaisedCards.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = RaisedCards.Count - 1; i >= 0; i--)
                {
                    string key = RaisedCards[i];
                    if (key != null && (key == AppCardKey || copy.Devices.ContainsKey(key)) && seen.Add(key))
                        copy.RaisedCards.Add(key);
                }
                copy.RaisedCards.Reverse();
            }
            return copy;
        }

        private static CanvasPoint? CopyPoint(CanvasPoint? pt) =>
            pt != null && IsFinite(pt.X) && IsFinite(pt.Y)
                ? new CanvasPoint { X = ClampFloat(pt.X, -10000f, 10000f, 0f), Y = ClampFloat(pt.Y, -10000f, 10000f, 0f), Auto = pt.Auto }
                : null;

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static float ClampFloat(float v, float min, float max, float fallback)
        {
            if (!IsFinite(v)) return fallback;
            return v < min ? min : (v > max ? max : v);
        }
    }

    /// <summary>应用配置（持久化到 %LocalAppData%\SonicRoute\config.json）。</summary>
    public sealed class AppConfig
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }

        /// <summary>快速界面隐藏的播放设备（短 ID 列表）。</summary>
        public List<string> HiddenOutputDevices { get; set; } = new();

        /// <summary>快速界面隐藏的录音设备（短 ID 列表）。</summary>
        public List<string> HiddenInputDevices { get; set; } = new();

        public bool IsDeviceShown(EDataFlow flow, string id)
        {
            string key = VisibilityId(flow, id);
            return !HiddenDevices(flow).Exists(hidden => SameVisibilityId(hidden, key));
        }

        public void SetDeviceShown(EDataFlow flow, string id, bool shown)
        {
            string key = VisibilityId(flow, id);
            var hidden = HiddenDevices(flow);
            if (shown)
                hidden.RemoveAll(value => SameVisibilityId(value, key));
            else if (IsDeviceShown(flow, key))
                hidden.Add(key);
        }

        private List<string> HiddenDevices(EDataFlow flow) => flow == EDataFlow.eCapture ? HiddenInputDevices : HiddenOutputDevices;

        private static string VisibilityId(EDataFlow flow, string id) => AudioService.IsSystemDefault(id)
            ? (flow == EDataFlow.eCapture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId)
            : id;

        private static bool SameVisibilityId(string hidden, string id) =>
            string.Equals(hidden, id, StringComparison.OrdinalIgnoreCase)
            || (AudioService.IsSystemDefault(id) && AudioService.IsSystemDefault(hidden));

        /// <summary>Portable editions check once at startup when the last attempt is at least 24 hours old.</summary>
        public bool AutoCheckUpdates { get; set; } = false;
        public string IgnoredUpdateVersion { get; set; } = "";
        public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;

        /// <summary>全局快捷键：动作名 → 组合键描述（如 "Ctrl+Alt+1"）。</summary>
        public Dictionary<string, string> Hotkeys { get; set; } = new();

        /// <summary>设备自定义名称：短 ID → 显示名（空则用默认名称）。</summary>
        public Dictionary<string, string> DeviceNames { get; set; } = new();

        /// <summary>应用自定义名称：进程名 → 显示名（空则用默认名称）。通知/列表/面板/概览统一显示。</summary>
        public Dictionary<string, string> AppNames { get; set; } = new();

        /// <summary>应用自定义图标：进程名 → Icons 目录中的受管 PNG 文件名。</summary>
        public Dictionary<string, string> AppIcons { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>应用路由画布布局：稳定应用标识 → 缩放、偏移及节点坐标（仅保存用户调整过的应用）。</summary>
        public Dictionary<string, AppCanvasLayout> AppCanvasLayouts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // Immutable by convention, like the existing group/member records. A single reference
        // is the version token: membership, groups and pending handoffs cannot drift apart.
        public sealed class PlaybackRoutes(AudioGroup[] groups, PendingPlaybackRoute[]? pending)
        {
            public AudioGroup[] Groups { get; } = groups;
            public PendingPlaybackRoute[]? Pending { get; } = pending;
            private Dictionary<string, (AudioGroup Group, GroupMember Member)>? _index;

            public IReadOnlyDictionary<string, (AudioGroup Group, GroupMember Member)> Members
            {
                get
                {
                    if (Volatile.Read(ref _index) is { } current) return current;
                    var map = new Dictionary<string, (AudioGroup, GroupMember)>(StringComparer.Ordinal);
                    foreach (var group in Groups)
                        foreach (var member in group.Members) map.Add(member.Key, (group, member));
                    return Interlocked.CompareExchange(ref _index, map, null) ?? map;
                }
            }
        }

        private PlaybackRoutes _playback = new([], null);
        public PlaybackRoutes ReadPlaybackRoutes() => Volatile.Read(ref _playback);

        public bool TryPublishPlaybackRoutes(PlaybackRoutes expected, AudioGroup[] groups, PendingPlaybackRoute[]? pending)
        {
            var updated = new PlaybackRoutes(groups, pending);
            // Reject duplicate ownership before publishing; never hide it by picking the first row.
            var members = updated.Members;
            if (pending != null)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                if (pending.Any(p => members.ContainsKey(p.Key) || !seen.Add(p.Key)))
                    throw new InvalidOperationException("Grouped and direct routes overlap.");
            }
            return ReferenceEquals(Interlocked.CompareExchange(ref _playback, updated, expected), expected);
        }

        // Preserve the two serialized fields for existing profiles. Deserialization is followed
        // by normalization before the profile is exposed to routing workers.
        public AudioGroup[] AudioGroups
        {
            get => ReadPlaybackRoutes().Groups;
            set => Volatile.Write(ref _playback, new(value ?? [], PendingPlaybackRoutes));
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PendingPlaybackRoute[]? PendingPlaybackRoutes
        {
            get => ReadPlaybackRoutes().Pending;
            set => Volatile.Write(ref _playback, new(AudioGroups, value));
        }

        private void NormalizePlaybackRoutes() =>
            Volatile.Write(ref _playback, NormalizePlaybackRoutes(ReadPlaybackRoutes()));

        internal static PlaybackRoutes NormalizePlaybackRoutes(PlaybackRoutes current)
        {
            var pending = new List<PendingPlaybackRoute>();
            var groups = AudioGroup.Normalize(current.Groups, pending);
            var seen = new HashSet<string>(groups.SelectMany(g => g.Members).Select(m => m.Key), StringComparer.Ordinal);
            foreach (var route in current.Pending ?? [])
                if (AudioGroup.StableKey(route?.Key) is { } key && AudioGroup.Device(route?.Output) is { } output)
                    pending.Add(new(key, output, AudioGroup.Device(route!.Input), AudioGroup.Unique(route.Forwards)));
            var next = pending.Where(r => seen.Add(r.Key)).ToArray();
            return new(groups, next.Length == 0 ? null : next);
        }

        private Dictionary<string, Dictionary<string, MirrorGainState>>? _captureForwardGains;

        /// <summary>播放音量联动。每个控制对象独立保存选中的稳定输出标识。</summary>
        // Immutable after publication. Readers and save snapshots share the same generation.
        private Dictionary<string, string[]>? _playbackVolumeLinks;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string[]>? PlaybackVolumeLinks
        {
            get => Volatile.Read(ref _playbackVolumeLinks);
            set => Volatile.Write(ref _playbackVolumeLinks, value);
        }

        public void SetPlaybackVolumeLink(string scope, string? output)
        {
            var next = new Dictionary<string, string[]>(PlaybackVolumeLinks ?? new(), StringComparer.Ordinal);
            var list = next.TryGetValue(scope, out var previous) ? previous.ToList() : new List<string>();
            if (output == null) list.Clear();
            else if (list.RemoveAll(id => StringComparer.OrdinalIgnoreCase.Equals(id, output)) == 0)
                list.Add(output);
            if (list.Count == 0) next.Remove(scope);
            else next[scope] = list.ToArray();
            PlaybackVolumeLinks = next.Count == 0 ? null : next;
        }

        /// <summary>捕获转发设置：稳定应用标识 → 输出端点 → 增益、静音及上限。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, Dictionary<string, MirrorGainState>>? CaptureForwardGains
        {
            get => Volatile.Read(ref _captureForwardGains);
            set => Volatile.Write(ref _captureForwardGains, value);
        }

        /// <summary>禁用自动切换的应用（进程名列表）：这些应用不会被自动选为"当前应用"（前台跟随/最近使用等），但仍可手动选择。</summary>
        public List<string> DisabledAutoSwitchApps { get; set; } = new();

        /// <summary>不在快速面板显示的应用（进程名列表，不区分大小写）。</summary>
        public List<string> HiddenPanelApps { get; set; } = new();

        /// <summary>托盘常用规则，按规则 Id 保存，顺序与收藏顺序一致。</summary>
        public List<string> FavoriteRuleIds { get; set; } = new();

        /// <summary>自动化列表的自定义展示顺序（规则 Id）；空列表按名称排序，不影响触发执行顺序。</summary>
        public List<string> AutomationRuleOrder { get; set; } = new();

        /// <summary>界面语言：空 = 首次启动跟随系统（zh-CN / en-US / ja-JP / ko-KR / fr-FR / de-DE / es-ES / ru-RU）。</summary>
        public string Language { get; set; } = "";

        /// <summary>主题模式：system / light / dark。</summary>
        public string ThemeMode { get; set; } = "system";

        /// <summary>强调色：blue / green / purple。</summary>
        public string Accent { get; set; } = "blue";

        /// <summary>启用中外大型节日彩蛋（按需加载、不用自动卸载：启动零开销，平日与隐藏时零内存与 CPU 占用）。</summary>
        public bool HolidayEasterEggsEnabled { get; set; } = true;

        /// <summary>节日期间自动套用节日限定配色（默认开启，不改写原 Accent，节后或关闭即自动复原）。</summary>
        public bool HolidayAutoAccent { get; set; } = true;

        /// <summary>节日彩蛋预览覆盖（空或 auto = 跟随真实日期；可指定节日 ID 随时预览）。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? HolidayPreviewId { get; set; }


        /// <summary>默认打开的应用：recent(最近使用) / last(上次操作) / fixed(指定)。</summary>
        public string DefaultAppMode { get; set; } = "recent";

        /// <summary>指定默认应用（进程名）。</summary>
        public string FixedAppName { get; set; } = "";

        /// <summary>上次操作的应用（进程名），用于 last 模式。</summary>
        public string LastUsedAppName { get; set; } = "";

        /// <summary>启动时显示快速面板。</summary>
        public bool StartPanelOnStart { get; set; } = false;

        /// <summary>主窗口左侧导航栏默认折叠；启动时恢复上次保存的状态。</summary>
        public bool MainSidebarCollapsed { get; set; } = true;

        /// <summary>主窗口正常位置（物理像素）、尺寸（DIP）与最大化状态；null 时居中显示默认大小。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public MainWindowPlacement? MainWindowPlacement { get; set; }

        /// <summary>快速面板固定高度（px，350–850，默认 450）：展开/收起不改变；内容超出在应用区域滚动。</summary>
        public int QuickPanelHeight { get; set; } = 450;

        /// <summary>在附加面板中展开全部输出设备音量；仅用户点击切换时保存。</summary>
        public bool QuickPanelShowAllOutputVolumes { get; set; } = false;

        /// <summary>手机音频伴随面板开关；关闭快速面板时保留，下次打开恢复。</summary>
        public bool QuickPanelShowPhoneAudio { get; set; } = true;

        public string AirPlayReceiverName { get; set; } = "";
        public int AirPlayVideoDecoder { get; set; }
        public bool AirPlayRequireCode { get; set; } = true;

        /// <summary>额外音量面板仅显示保留的输出设备；独立于顶部切换系统默认设备开关。</summary>
        public bool PanelOutputVolumesRetainedOnly { get; set; } = false;

        /// <summary>主题页：快速面板内显示每应用实时声音活动；关闭时不启动 Meter，显示与旧版一致。</summary>
        public bool ShowAppPeakMeter { get; set; } = true;

        /// <summary>快速面板顶部下拉框切换设备时更改系统默认输出设备（默认开；保留已保存选择）。</summary>
        public bool PanelChangeSystemDefault { get; set; } = true;

        /// <summary>快速面板位置模式：default=任务栏右下角 / custom=自定义坐标（主题页拖拽调整，逻辑同 OSD）。</summary>
        public string QuickPanelPosMode { get; set; } = "default";
        public int QuickPanelCustomX { get; set; } = -1;
        public int QuickPanelCustomY { get; set; } = -1;

        /// <summary>开机自启（写入 HKCU\...\Run，正常/绿色版）。</summary>
        public bool AutoStart { get; set; } = false;

        /// <summary>开机自启（商店版 MSIX StartupTask，与正常版 AutoStart 分开存储，互不影响）。</summary>
        public bool AutoStartStore { get; set; } = false;

        /// <summary>音量调节步进（1–20%，默认 4）：托盘滚轮、面板行滑块滚轮、音量±快捷键共用，设置页可自定义。</summary>
        public int VolumeStep { get; set; } = 4;

        /// <summary>多输出转发自适应分簇同步窗口（0–80 ms，默认 45 ms；0=关闭同步对齐），修改即时生效。</summary>
        public int MirrorSyncClusterSpreadMs { get; set; } = 45;

        /// <summary>托盘滚轮音量/Alt设备切换区域：默认false=仅音跃图标；true=整个托盘通知区。保留已保存选择。</summary>
        public bool TrayWheelEverywhere { get; set; } = false;
        /// <summary>暂停托盘区域滚轮音量和Alt设备切换，保存后跨重启生效；不影响全局快捷键。</summary>
        public bool TrayWheelPaused { get; set; } = false;
        /// <summary>窗口/面板背景透明度（60–100，默认 85：适当通透、保持可读）。</summary>
        public int BackgroundOpacity { get; set; } = 85;
        public string? MainBackgroundImage { get; set; }
        public string? SharedBackgroundImage { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public BackgroundImagePosition MainBackgroundPosition { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public BackgroundImagePosition SharedBackgroundPosition { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public BackgroundPanelPositions SharedBackgroundPanelPositions { get; set; }

        /// <summary>实验模式已解锁（设置页底部点击作者名 5 次触发，持久化后显示实验模式开关）。</summary>
        public bool ExperimentalUnlocked { get; set; }

        /// <summary>实验模式开关（需先解锁，重启生效）。</summary>
        public bool ExperimentalMode { get; set; }

        /// <summary>实验设置 - 允许使用 Endpoint Loopback（需开启实验模式）；默认关闭以保持严格进程隔离。</summary>
        public bool ExperimentalEndpointLoopback { get; set; } = false;

        /// <summary>实验设置 - 持续定时校验前台与麦克风；默认关闭，通知异常时仍临时恢复。</summary>
        public bool BackgroundPollingFallbackEnabled { get; set; } = false;

        /// <summary>主题设置：使用快速面板简洁单行布局；缺省开启，保留旧配置键。</summary>
        public bool QuickPanelUseLegacyAppRows { get; set; } = true;

        /// <summary>简洁布局子选项：在右侧下拉入口显示播放设备名称；默认关闭。</summary>
        public bool QuickPanelCompactShowOutputName { get; set; } = false;

        /// <summary>主题设置：完整布局显示播放设备名；默认关闭并显示应用名，名称关闭时不查询播放路由。</summary>
        public bool QuickPanelShowOutputName { get; set; } = false;

        /// <summary>实验设置：记录自动化执行详情；缺省关闭，不读取或创建历史存储。</summary>
        public bool ExecutionHistoryEnabled { get; set; } = false;
        /// <summary>执行详情的磁盘容量上限（MiB），1–64，默认4。</summary>
        public int ExecutionHistoryLimitMb { get; set; } = 4;

        /// <summary>麦克风选项默认开启，显示输入设备设置与切换快捷键；保留已保存的关闭选择，不依赖实验模式。</summary>
        public bool ExperimentalMic { get; set; } = true;

        /// <summary>实验设置 - 麦克风相关选项是否在快速面板显示（需实验模式+麦克风选项，重启生效）。</summary>
        public bool MicInPanel { get; set; } = false;

        /// <summary>折叠设置页"保留的设备/设备名称"区块（含麦克风），默认开启；开关位于设置页（不依赖实验模式）。</summary>
        public bool CollapseDeviceSections { get; set; } = true;

        /// <summary>主题 - OSD 显示位置（"TR"=主显示器右上角；"Custom"=用户拖拽保存的自定义坐标）。</summary>
        public string OsdPosition { get; set; } = "TR";



        /// <summary>实验设置 - OSD 水平偏移（像素，右/下为正；非自定义模式生效）。</summary>
        public int OsdOffsetX { get; set; }

        /// <summary>实验设置 - OSD 垂直偏移（像素，右/下为正；非自定义模式生效）。</summary>
        public int OsdOffsetY { get; set; }

        /// <summary>旧版 OSD 自定义位置 X（WPF DIP）；Custom 模式允许负坐标，新拖拽另存物理坐标。</summary>
        public int OsdCustomX { get; set; } = -1;

        /// <summary>旧版 OSD 自定义位置 Y（WPF DIP）；位置是否启用由 OsdPosition 决定。</summary>
        public int OsdCustomY { get; set; } = -1;

        /// <summary>新拖拽位置以物理像素保存；null 时沿用旧版 DIP 坐标，Custom 模式允许负坐标。</summary>
        public int? OsdCustomPhysicalX { get; set; }
        public int? OsdCustomPhysicalY { get; set; }

        /// <summary>主题 - OSD 显示宽度（逻辑像素，180~600，默认 240；调整模式下拖手柄横向自由拉长缩短）。</summary>
        public int OsdWidth { get; set; } = 240;

        /// <summary>主题 - 音量 OSD 专用布局与进度条；关闭时不创建、更新或动画其控件。</summary>
        public bool OsdVolumeVisualEnabled { get; set; } = true;

        /// <summary>主题 - OSD 字号倍率（0.7~2.0，默认 1.0；调整模式下拖手柄纵向调整）。</summary>
        /// <summary>主题 - OSD 淡入时长（ms，0~500，默认 100；0 = 禁用淡入直接显示）。</summary>
        public int OsdFadeInMs { get; set; } = 100;

        /// <summary>主题 - OSD 淡出时长（ms，0~1000，默认 200；0 = 禁用淡出直接隐藏）。</summary>
        public int OsdFadeOutMs { get; set; } = 200;
        /// <summary>主题 - 所有录音设备静音时 OSD 常驻（默认关闭）。</summary>
        public bool MicMuteOsdPersistent { get; set; }

        /// <summary>旧版监听偏好，用于迁移常驻设置和保留原有短时提示。</summary>
        public bool MicMuteOsdTrackInputMuted { get; set; } = true;

        private bool? _micMuteOsdDefaultInputPersistent;
        /// <summary>主题 - 默认录音设备静音时 OSD 常驻。</summary>
        public bool MicMuteOsdDefaultInputPersistent
        {
            get => _micMuteOsdDefaultInputPersistent ?? (MicMuteOsdPersistent && MicMuteOsdTrackInputMuted);
            set => _micMuteOsdDefaultInputPersistent = value;
        }

        public double OsdFontScale { get; set; } = 1.0;

        /// <summary>JSON can explicitly assign null despite the declared non-null contracts.</summary>
        public void NormalizeCollections()
        {
            AdditionalFields?.Remove("AppIconAssets"); // Only explicit exports contain icon payloads.
            IgnoredUpdateVersion ??= "";
            Language ??= "";
            ThemeMode ??= "system";
            Accent ??= "blue";
            DefaultAppMode ??= "recent";
            LastUsedAppName ??= "";
            FixedAppName ??= "";
            AirPlayReceiverName ??= "";
            QuickPanelPosMode ??= "default";
            MainWindowPlacement = MainWindowPlacement?.Normalized();
            MainBackgroundPosition = MainBackgroundPosition.Clamped();
            SharedBackgroundPosition = SharedBackgroundPosition.Clamped();
            SharedBackgroundPanelPositions = SharedBackgroundPanelPositions.Clamped();
            OsdPosition ??= "TR";
            MirrorSyncClusterSpreadMs = MathEx.Clamp(MirrorSyncClusterSpreadMs, 0, 80);
            HiddenOutputDevices = NormalizeList(HiddenOutputDevices);
            HiddenInputDevices = NormalizeList(HiddenInputDevices);
            DisabledAutoSwitchApps = NormalizeList(DisabledAutoSwitchApps);
            HiddenPanelApps = NormalizeList(HiddenPanelApps);
            FavoriteRuleIds = NormalizeList(FavoriteRuleIds);
            AutomationRuleOrder = NormalizeList(AutomationRuleOrder);
            Hotkeys = NormalizeMap(Hotkeys);
            DeviceNames = NormalizeMap(DeviceNames);
            AppNames = NormalizeMap(AppNames);
            AppIcons = AppIconFiles.NormalizeMappings(AppIcons);
            AppCanvasLayouts = NormalizeCanvasLayouts(AppCanvasLayouts);
            NormalizePlaybackRoutes();
            if (PlaybackVolumeLinks is { } links)
            {
                var clean = new Dictionary<string, string[]>(StringComparer.Ordinal);
                foreach (var pair in links)
                {
                    if (pair.Value == null || pair.Key != "system" && AudioGroup.StableKey(pair.Key) != pair.Key &&
                        !AudioGroups.Any(g => g.Target == pair.Key)) continue;
                    var ids = pair.Value.Where(id => !string.IsNullOrWhiteSpace(id) &&
                            !id.StartsWith("{0.0.1.", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(id, AudioService.SystemDefaultInputDeviceId, StringComparison.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (ids.Length != 0) clean[pair.Key] = ids;
                }
                PlaybackVolumeLinks = clean.Count == 0 ? null : clean;
            }
            CaptureForwardGains = NormalizeCaptureForwardGains(CaptureForwardGains);
        }

        public MirrorGainState GetCaptureForwardGain(string appKey, string outputId) =>
            CaptureForwardGains is { } gains && gains.TryGetValue(appKey, out var outputs) && outputs.TryGetValue(outputId, out var gain)
                ? gain : MirrorGainState.Default;

        public bool SetCaptureForwardGain(string appKey, string outputId, MirrorGainState gain)
        {
            if (GetCaptureForwardGain(appKey, outputId) == gain) return false;
            var gains = CaptureForwardGains;
            Dictionary<string, Dictionary<string, MirrorGainState>> next = gains == null ? new(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Dictionary<string, MirrorGainState>>(gains, StringComparer.OrdinalIgnoreCase);
            var outputs = next.TryGetValue(appKey, out var previous)
                ? new Dictionary<string, MirrorGainState>(previous, StringComparer.OrdinalIgnoreCase)
                : new(StringComparer.OrdinalIgnoreCase);
            if (gain == MirrorGainState.Default) outputs.Remove(outputId);
            else outputs[outputId] = gain;
            if (outputs.Count == 0) next.Remove(appKey);
            else next[appKey] = outputs;
            // Route publication can read the previous set while the settings owner publishes a replacement.
            CaptureForwardGains = next.Count == 0 ? null : next;
            return true;
        }

        private static Dictionary<string, Dictionary<string, MirrorGainState>>? NormalizeCaptureForwardGains(
            Dictionary<string, Dictionary<string, MirrorGainState>>? source)
        {
            if (source == null) return null;
            var result = new Dictionary<string, Dictionary<string, MirrorGainState>>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in source)
            {
                if (string.IsNullOrWhiteSpace(app.Key) || app.Value == null) continue;
                var outputs = new Dictionary<string, MirrorGainState>(StringComparer.OrdinalIgnoreCase);
                foreach (var output in app.Value)
                    if (!string.IsNullOrWhiteSpace(output.Key) && output.Value != MirrorGainState.Default)
                        outputs[output.Key] = output.Value;
                if (outputs.Count != 0) result[app.Key] = outputs;
            }
            return result.Count == 0 ? null : result;
        }

        public const int MaxCanvasLayouts = 256;

        public void SaveCanvasLayout(string appKey, AppCanvasLayout layout)
        {
            var snapshot = layout.Snapshot();
            if (AppCanvasLayouts.ContainsKey(appKey))
            {
                AppCanvasLayouts[appKey] = snapshot;
                return;
            }

            // Preserve insertion order across removals so the earliest layout is evicted first.
            var updated = new Dictionary<string, AppCanvasLayout>(StringComparer.OrdinalIgnoreCase);
            int skip = Math.Max(0, AppCanvasLayouts.Count - MaxCanvasLayouts + 1);
            foreach (var pair in AppCanvasLayouts)
            {
                if (skip > 0) { skip--; continue; }
                updated.Add(pair.Key, pair.Value);
            }
            updated.Add(appKey, snapshot);
            AppCanvasLayouts = updated;
        }

        private static Dictionary<string, AppCanvasLayout> NormalizeCanvasLayouts(Dictionary<string, AppCanvasLayout>? source)
        {
            var result = new Dictionary<string, AppCanvasLayout>(StringComparer.OrdinalIgnoreCase);
            if (source != null)
            {
                int count = 0;
                foreach (var pair in source)
                {
                    if (count >= MaxCanvasLayouts) break;
                    if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                    result[pair.Key] = pair.Value.Snapshot();
                    count++;
                }
            }
            return result;
        }

        private static List<string> NormalizeList(List<string>? source) =>
            source == null ? new() : source.FindAll(value => !string.IsNullOrWhiteSpace(value));

        private static Dictionary<string, string> NormalizeMap(Dictionary<string, string>? source)
        {
            var result = new Dictionary<string, string>(source?.Comparer ?? StringComparer.Ordinal);
            if (source != null)
                foreach (var pair in source)
                    if (!string.IsNullOrWhiteSpace(pair.Key)) result[pair.Key] = pair.Value ?? "";
            return result;
        }

        /// <summary>Called by the settings owner before handing work to a worker; mutations must use that same owner.</summary>
#if NET10_0_OR_GREATER
        internal void RestoreFrom(AppConfig snapshot)
        {
            // Playback is restored by compare/exchange, not by two independent JSON setters.
            var copy = snapshot.Snapshot();
            foreach (var property in PersistenceJsonContext.Default.AppConfig.Properties)
                if (property.Name is not (nameof(AudioGroups) or nameof(PendingPlaybackRoutes)) &&
                    property.Get is { } get && property.Set is { } set) set(this, get(copy));
            _micMuteOsdDefaultInputPersistent = copy._micMuteOsdDefaultInputPersistent;
        }

        internal AppConfig WithPlayback(PlaybackRoutes routes)
        {
            var copy = (AppConfig)MemberwiseClone();
            copy._playback = routes;
            return copy;
        }
#endif

        public AppConfig Snapshot() => Snapshot(out _);

        internal AppConfig Snapshot(out PlaybackRoutes captured)
        {
            var copy = (AppConfig)MemberwiseClone();
            captured = copy._playback;
            if (AdditionalFields != null) copy.AdditionalFields = new(AdditionalFields, StringComparer.Ordinal);
            copy.HiddenOutputDevices = new(HiddenOutputDevices ?? new());
            copy.HiddenInputDevices = new(HiddenInputDevices ?? new());
            copy.DisabledAutoSwitchApps = new(DisabledAutoSwitchApps ?? new());
            copy.HiddenPanelApps = new(HiddenPanelApps ?? new());
            copy.FavoriteRuleIds = new(FavoriteRuleIds ?? new());
            copy.AutomationRuleOrder = new(AutomationRuleOrder ?? new());
            copy.Hotkeys = new(Hotkeys ?? new(), Hotkeys?.Comparer ?? StringComparer.Ordinal);
            copy.DeviceNames = new(DeviceNames ?? new(), DeviceNames?.Comparer ?? StringComparer.Ordinal);
            copy.AppNames = new(AppNames ?? new(), AppNames?.Comparer ?? StringComparer.Ordinal);
            copy.AppIcons = new(AppIcons ?? new(), AppIcons?.Comparer ?? StringComparer.OrdinalIgnoreCase);
            copy.AppCanvasLayouts = NormalizeCanvasLayouts(AppCanvasLayouts);
            copy.NormalizePlaybackRoutes();
            copy.CaptureForwardGains = NormalizeCaptureForwardGains(CaptureForwardGains);
            return copy;
        }
    }

    public static partial class ConfigService
    {
        public static string ConfigPath => Path.Combine(
            AppDataRoot.DirectoryPath,
            "config.json");
        public static string BackupPath => ConfigPath + ".bak";

        public sealed class LoadWarningInfo
        {
            public string? PreservedPath { get; }
            public bool UsedBackup { get; }
            public bool SavesBlocked { get; }
            public string[] RecoveredFields { get; }
            internal LoadWarningInfo(string? preservedPath, bool usedBackup, bool savesBlocked, string[]? fields = null)
            { PreservedPath = preservedPath; UsedBackup = usedBackup; SavesBlocked = savesBlocked; RecoveredFields = fields ?? Array.Empty<string>(); }
        }
        public static LoadWarningInfo? LoadWarning { get; private set; }
        private static bool _savesBlocked;

        // 内存缓存：单实例进程内唯一写者是本进程，Save 时同步更新缓存；
        // 高频调用（托盘滚轮每格、快捷键每次、设备名称每键）直接读缓存，
        // 避免反复读盘 + 反序列化，降低 GC 压力与内存波动。
        private static AppConfig? _cache;
        private static AppConfig? _publishedSnapshot;
        private static AppConfig? _committedSnapshot;
        private static readonly object _lock = new();
        private static readonly object _writeLock = new();
        private static long _saveVersion;
        private static (AppConfig Config, AppConfig.PlaybackRoutes Routes, long Version)? _pendingSave;
        private static Task _saveTask = Task.CompletedTask;
        public static event Action<bool>? SaveCompleted;
        public static event Action<AppConfig>? PlaybackRestored;

        // Only call under _writeLock and _lock, after committing or loading a coherent baseline.
        private static void CommitBaseline(AppConfig snapshot)
        {
            _committedSnapshot = snapshot;
#if NET10_0_OR_GREATER
            Volatile.Write(ref _exportBaseline, new(snapshot, _diskConfig, _diskIncludesSharedChanges));
#endif
        }

        private static void NotifyPlaybackRestored(AppConfig? live)
        {
            if (live == null) return;
            try { PlaybackRestored?.Invoke(live); }
            catch (Exception error) { ExceptionDiagnostics.Record("Config.PlaybackRestored", error); }
        }

        // Never publish an older save over a group edit queued while waiting for another process.
        private static AppConfig? CommitWrite(AppConfig snapshot, AppConfig.PlaybackRoutes captured,
            AppConfig.PlaybackRoutes? refresh, long version)
        {
            lock (_lock)
            {
                AppConfig? changed = null;
#if NET10_0_OR_GREATER
                if (refresh != null && version == _saveVersion && _cache is { } live)
                {
                    var detached = AppConfig.NormalizePlaybackRoutes(refresh);
                    if (live.TryPublishPlaybackRoutes(captured, detached.Groups, detached.Pending))
                    {
                        changed = live;
                        _publishedSnapshot = snapshot = snapshot.WithPlayback(refresh);
                    }
                }
#endif
                CommitBaseline(snapshot);
                return changed;
            }
        }

        /// <summary>Called by the settings owner: capture now, coalesce only not-yet-committed saves.</summary>
        public static void QueueSave(AppConfig config)
        {
            lock (_lock)
            {
                var snapshot = config.Snapshot(out var routes);
                _cache = config;
                _publishedSnapshot = snapshot;
                _pendingSave = (snapshot, routes, ++_saveVersion);
                if (_saveTask.IsCompleted) _saveTask = Task.Run(DrainSaves);
            }
        }

        private static void DrainSaves()
        {
            while (true)
            {
                (AppConfig Config, AppConfig.PlaybackRoutes Routes, long Version) pending;
                lock (_lock)
                {
                    if (!_pendingSave.HasValue) { _saveTask = Task.CompletedTask; return; }
                    pending = _pendingSave.Value; _pendingSave = null;
                }
                bool saved = false, current = false;
                AppConfig? changed = null;
                try
                {
                    string json = JsonSerializer.Serialize(pending.Config, WriteContract);
                    lock (_writeLock)
                    {
                        lock (_lock) current = pending.Version == _saveVersion;
                        if (current)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                            var refresh = WriteConfig(json);
                            changed = CommitWrite(pending.Config, pending.Routes, refresh, pending.Version);
                            saved = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ExceptionDiagnostics.Record("Config.QueueSave", ex);
#if NET10_0_OR_GREATER
                    lock (_writeLock)
                        changed = RestoreChanges(pending.Config, pending.Routes, pending.Version, ex, commit: false);
#endif
                }
                NotifyPlaybackRestored(changed);
                lock (_lock) current = pending.Version == _saveVersion;
                if (current) try { SaveCompleted?.Invoke(saved); } catch { }
            }
        }

        public static Task PendingSaves { get { lock (_lock) return _saveTask; } }
        public static void FlushPendingSaves() => PendingSaves.GetAwaiter().GetResult();

        public static AppConfig Load()
        {
            lock (_lock)
            {
                if (_cache != null) return _cache;
            }
            lock (_writeLock)
            {
                lock (_lock) if (_cache != null) return _cache;
#if NET10_0_OR_GREATER
                using var profile = ProfileWriteLease.TryAcquire();
                if (profile == null) return LoadWhileProfileIsBusy();
                RememberDiskConfig(null);
#endif
                // Serialize the one-time read/quarantine with saves and other first-load callers.
                bool migratedRules = AutoRuleStore.MigrateLegacyIfNeeded();
                AppConfig cfg;
                try { cfg = File.Exists(ConfigPath) ? ReadConfig(ConfigPath) : new AppConfig(); }
#if NET10_0_OR_GREATER
                catch (JsonException) when (TryRecoverFields(ConfigPath, out var recovered, out var fields, out var preserved))
                {
                    cfg = recovered;
                    _savesBlocked = preserved == null;
                    LoadWarning = new LoadWarningInfo(preserved, false, _savesBlocked, fields);
                }
#endif
                catch (Exception ex)
                {
                    ExceptionDiagnostics.Record("Config.Load", ex);
                    bool usedBackup = false;
                    cfg = new AppConfig();
                    try { if (File.Exists(BackupPath)) { cfg = ReadConfig(BackupPath); usedBackup = true; } }
                    catch (Exception backupError) { ExceptionDiagnostics.Record("Config.BackupRead", backupError); }
                    string? preserved = null;
                    _savesBlocked = true;
                    if (ex is JsonException)
                    {
                        try
                        {
                            preserved = ConfigPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N");
                            File.Move(ConfigPath, preserved);
#if NET10_0_OR_GREATER
                            RememberDiskConfig(null);
#endif
                            _savesBlocked = false;
                        }
                        catch (Exception preserveError)
                        { preserved = null; ExceptionDiagnostics.Record("Config.Preserve", preserveError); }
                    }
                    if (usedBackup && preserved != null && !_savesBlocked)
                    {
                        try
                        {
                            string recoveredJson = JsonSerializer.Serialize(cfg, WriteContract);
                            AtomicFile.WriteAllText(ConfigPath, recoveredJson);
#if NET10_0_OR_GREATER
                            RememberDiskConfig(recoveredJson);
#endif
                        }
                        catch (Exception restoreError) { _savesBlocked = true; ExceptionDiagnostics.Record("Config.RestoreBackup", restoreError); }
                    }
                    LoadWarning = new LoadWarningInfo(preserved, usedBackup, _savesBlocked);
                }
                cfg.NormalizeCollections();
                if (migratedRules) cfg.AdditionalFields?.Remove("AutoRules");
                lock (_lock)
                {
                    // A settings owner can publish a queued save while this cold read is in progress.
                    if (_cache != null) return _cache;
                    CommitBaseline(_publishedSnapshot = cfg.Snapshot());
                    return _cache = cfg;
                }
            }
        }

        private static AppConfig ReadConfig(string path)
        {
            string json = File.ReadAllText(path);
#if NET10_0_OR_GREATER
            if (string.Equals(path, ConfigPath, StringComparison.Ordinal)) RememberDiskConfig(json);
#endif
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("The configuration root must be an object.");
            var cfg = document.RootElement.Deserialize<AppConfig>(ReadContract)
                ?? throw new JsonException("The configuration root must be an object.");
            // Existing profiles predating AirPlay PIN-by-default omit AirPlayRequireCode;
            // keep their prior no-PIN setting untouched while new configs default to true.
            if (!document.RootElement.TryGetProperty(nameof(AppConfig.AirPlayRequireCode), out _))
                cfg.AirPlayRequireCode = false;
            return cfg;
        }

        // Called only while _writeLock is owned. Failure to back up aborts the replacement.
        private static void BackupBeforeWrite()
        {
            if (_savesBlocked) throw new IOException("Configuration saves are paused because the original file could not be preserved.");
            AtomicFile.BackupBeforeWrite(ConfigPath, BackupPath);
        }

        private static AppConfig.PlaybackRoutes? WriteConfig(string json)
        {
            AppConfig.PlaybackRoutes? refresh = null;
#if NET10_0_OR_GREATER
            using var profile = ProfileWriteLease.Acquire();
            bool merged = MergeOtherEditionChanges(ref json, _committedSnapshot, _diskConfig, _diskIncludesSharedChanges, out refresh);
#endif
            BackupBeforeWrite();
            AtomicFile.WriteAllText(ConfigPath, json);
#if NET10_0_OR_GREATER
            RememberDiskConfig(json, merged);
#endif
            return refresh;
        }

        public static void Save(AppConfig config)
        {
            bool saved = TrySave(config);
            try { SaveCompleted?.Invoke(saved); } catch { }
        }

        /// <summary>保存并报告是否成功落盘；保留原有内存缓存更新行为。</summary>
        public static bool TrySave(AppConfig config) => WriteSnapshot(config, restoreOnFailure: false, out _);

#if NET10_0_OR_GREATER
        /// <summary>Owner-thread UI commit. Restore the live object when its replacement cannot be written.</summary>
        public static bool TryCommit(AppConfig config) => TryCommit(config, out _);
        public static bool TryCommit(AppConfig config, out bool sharedConflict) =>
            WriteSnapshot(config, restoreOnFailure: true, out sharedConflict);
#endif

#if NET10_0_OR_GREATER
        // A failed queued slider edit can still be retried by the owner. A membership
        // transfer cannot: restoring an old owner must also withdraw its replacement
        // and any pending direct handoff before signalling the routing workers.
        private static bool SameOwnership(AppConfig.PlaybackRoutes attempted, AppConfig.PlaybackRoutes target)
        {
            // Ignore a completed one-shot handoff: rearming it on a busy backup
            // would make the recovery worker repeat the same device write forever.
            if (attempted.Groups.Length != target.Groups.Length || attempted.Members.Count != target.Members.Count)
                return false;
            foreach (var (proposed, saved) in attempted.Groups.Zip(target.Groups))
            {
                if (proposed.Id != saved.Id || proposed.Output != saved.Output || proposed.Input != saved.Input ||
                    !Same(proposed.Forwards, saved.Forwards)) return false;
                foreach (var member in proposed.Members)
                    if (!target.Members.TryGetValue(member.Key, out var owner) || owner.Group.Id != proposed.Id ||
                        member.Input != owner.Member.Input || !Same(member.Forwards, owner.Member.Forwards)) return false;
            }
            foreach (var route in attempted.Pending ?? [])
                if (target.Pending?.FirstOrDefault(p => p.Key == route.Key) is not { } saved ||
                    route.Output != saved.Output || route.Input != saved.Input || !Same(route.Forwards, saved.Forwards))
                    return false;
            return true;

            static bool Same(GroupForward[]? a, GroupForward[]? b) =>
                a == null ? b == null : b != null && a.AsSpan().SequenceEqual(b);
        }

        private static AppConfig? RestoreChanges(AppConfig attempted, AppConfig.PlaybackRoutes captured,
            long version, Exception error, bool commit)
        {
            lock (_lock)
            {
                if (version != _saveVersion || _committedSnapshot is not { } last || _cache is not { } live) return null;
                var fresh = (error as SharedSettingsConflictException)?.CurrentRoutes;
                var target = fresh ?? last.ReadPlaybackRoutes();
                var proposed = attempted.ReadPlaybackRoutes();
                if (commit)
                {
                    live.RestoreFrom(last);
                    _publishedSnapshot = last;
                }
                // A coalesced slider edit is retryable only on a storage failure.
                // If another writer committed a new version of this same group,
                // keeping our stale comparison base would reject every later edit.
                else if (fresh == null && SameOwnership(proposed, target)) return null;
                if (fresh == null && SamePlayback(proposed, target)) return null;

                var detached = AppConfig.NormalizePlaybackRoutes(target);
                if (!live.TryPublishPlaybackRoutes(captured, detached.Groups, detached.Pending)) return null;
                if (fresh != null)
                {
                    // Keep the other writer's committed routes. Unrelated fields
                    // still merge against our original comparison baseline.
                    _diskIncludesSharedChanges = true;
                    CommitBaseline(last = last.WithPlayback(fresh));
                }
                _publishedSnapshot = commit ? last : attempted.WithPlayback(target);
                return live;
            }
        }
#endif

        private static bool WriteSnapshot(AppConfig config, bool restoreOnFailure, out bool sharedConflict)
        {
            sharedConflict = false;
            // Capture on the settings owner before entering the I/O serialization lock.
            AppConfig snapshot;
            AppConfig.PlaybackRoutes captured;
            long version;
            try
            {
                lock (_lock)
                {
                    if (restoreOnFailure && !ReferenceEquals(config, _cache)) return false;
                    snapshot = config.Snapshot(out captured);
                    version = ++_saveVersion;
                    _pendingSave = null;
                    _cache = config;
                    _publishedSnapshot = snapshot;
                }
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("Config.Snapshot", ex); return false; }
            AppConfig? changed = null;
            bool saved = false;
            lock (_writeLock)
            {
                lock (_lock) if (version != _saveVersion) return false;
                try
                {
                    var dir = Path.GetDirectoryName(ConfigPath);
                    if (dir != null) Directory.CreateDirectory(dir);
                    var refresh = WriteConfig(JsonSerializer.Serialize(snapshot, WriteContract));
                    changed = CommitWrite(snapshot, captured, refresh, version);
                    saved = true;
                }
                catch (Exception ex)
                {
                    ExceptionDiagnostics.Record("Config.Save", ex);
#if NET10_0_OR_GREATER
                    sharedConflict = ex is SharedSettingsConflictException;
                    changed = RestoreChanges(snapshot, captured, version, ex, restoreOnFailure);
#endif
                }
            }
            NotifyPlaybackRestored(changed);
            return saved;
        }

#if NET10_0_OR_GREATER
        private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<AppConfig> WriteContract => PersistenceJsonContext.Default.AppConfig;
        private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<AppConfig> ReadContract => WriteContract;
#else
        private static readonly JsonSerializerOptions WriteContract = new() { WriteIndented = true };
        private static JsonSerializerOptions? ReadContract => WriteContract;
#endif

        /// <summary>替换整份小映射，后台图标读取可继续使用旧快照；保存失败则恢复旧映射。</summary>
        public static bool TrySetAppIcon(string processName, string? fileName)
        {
            if (string.IsNullOrWhiteSpace(processName) || (fileName != null && !AppIconFiles.IsFileName(fileName))) return false;
            AppConfig config = Load();
            Dictionary<string, string> previous, next;
            lock (_lock)
            {
                config = _cache ?? config;
                previous = config.AppIcons;
                if (AppIconFiles.GetFileName(config, processName) == fileName) return true;
                next = AppIconFiles.NormalizeMappings(previous);
                if (fileName == null) next.Remove(processName);
                else
                {
                    if (next.Count >= AppIconFiles.MaxIcons && !next.ContainsKey(processName)) return false;
                    next[processName] = fileName;
                }
                config.AppIcons = next;
            }
            if (TrySave(config)) return true;
            lock (_lock) if (ReferenceEquals(config.AppIcons, next)) config.AppIcons = previous;
            return false;
        }

        /// <summary>一键清理配置文件：删除 config.json 并重置内存缓存为全新默认配置（实验设置功能）。</summary>
        public static AppConfig ResetToDefault()
        {
            TryResetToDefault(out var result);
            return result;
        }

        public static bool TryResetToDefault(out AppConfig result)
        {
            lock (_writeLock)
            {
                long precedingVersion;
                lock (_lock) precedingVersion = _saveVersion;
                // This explicit reset is allowed to replace defaults, but retain the previous settings.
                bool wasBlocked = _savesBlocked;
                _savesBlocked = false;
                try
                {
#if NET10_0_OR_GREATER
                    using var profile = ProfileWriteLease.Acquire();
#endif
                    BackupBeforeWrite();
                    if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
#if NET10_0_OR_GREATER
                    RememberDiskConfig(null);
#endif
                }
                catch (Exception ex)
                {
                    _savesBlocked = wasBlocked;
                    ExceptionDiagnostics.Record("Config.Reset", ex);
                    result = Load();
                    return false;
                }
                LoadWarning = null;
                var cfg = new AppConfig();
                PublishReplacement(precedingVersion, cfg, cfg.Snapshot());
                result = cfg;
                return true;
            }
        }

        // Called after the disk operation succeeds under _writeLock. On failure the
        // previous queued save still owns its turn. A newer owner edit keeps its turn too.
        private static void PublishReplacement(long precedingVersion, AppConfig? live, AppConfig snapshot)
        {
            lock (_lock)
            {
                CommitBaseline(snapshot);
                if (_saveVersion != precedingVersion) return;
                ++_saveVersion;
                _pendingSave = null;
                _cache = live;
                _publishedSnapshot = snapshot;
            }
        }

        /// <summary>在界面线程捕获普通配置快照；不读取图片或写盘。</summary>
        public static string CaptureExportSnapshot()
        {
            // This explicit capture runs on the same owner as settings edits.
#if NET10_0_OR_GREATER
            var resolve = CapturePortableSettings(Load());
            return JsonSerializer.Serialize(resolve(), WriteContract);
#else
            return JsonSerializer.Serialize(Load().Snapshot(), WriteContract);
#endif
        }

        public static AppConfig ReadTransferConfig(JsonElement document)
        {
            var config = document.Deserialize<AppConfig>(ReadContract) ?? throw new JsonException("Expected settings.");
            config.NormalizeCollections();
            config.AdditionalFields?.Remove("AutoRules");
            return config;
        }

        public static byte[] SerializeTransferConfig(AppConfig config) =>
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config, WriteContract));

        /// <summary>后台导出稳定配置及图片；不把快照替换成运行中的配置对象。</summary>
        public static bool ExportTo(string destPath, string? snapshot = null)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(destPath), Path.GetFullPath(ConfigPath), StringComparison.OrdinalIgnoreCase)) return false;
                FlushPendingSaves();
                if (snapshot == null)
                {
                    AppConfig published;
                    Load();
                    lock (_lock) published = _publishedSnapshot!;
                    // Background callers use the last owner-published snapshot. Never
                    // enumerate or re-save the live dictionaries while the UI edits them.
                    snapshot = JsonSerializer.Serialize(published, WriteContract);
                }
                using var document = JsonDocument.Parse(snapshot);
                var config = document.RootElement.Deserialize<AppConfig>(ReadContract);
                if (config == null) return false;
                var assets = AppIconFiles.ExportAssets(config);
                AtomicFile.WriteAllBytes(destPath, TransferJson(document.RootElement, config, assets));
                return true;
            }
            catch { return false; }
        }

        /// <summary>从指定文件导入配置：复制到配置路径并清空内存缓存，下次 Load 重新读取（调用方负责重启应用）。</summary>
        public static bool ImportFrom(string srcPath)
        {
            var prepared = PrepareImport(srcPath);
            return prepared != null && ApplyImport(prepared);
        }

        /// <summary>后台验证备份与图片；只生成配置提交数据，失败不替换当前配置。</summary>
        public static byte[]? PrepareImport(string srcPath)
        {
            try
            {
                using var stream = File.OpenRead(srcPath);
                if (stream.Length > AppIconFiles.MaxTransferBytes) return null;
                using var document = JsonDocument.Parse(stream);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                var config = document.RootElement.Deserialize<AppConfig>(ReadContract);
                if (config == null || (config.AppIcons?.Count ?? 0) > AppIconFiles.MaxIcons) return null;
                config.NormalizeCollections();
                var assets = AppIconFiles.ReadImportAssets(document.RootElement, config);
                var encoded = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var asset in assets) encoded[asset.Key] = Convert.ToBase64String(asset.Value);
                return TransferJson(document.RootElement, config, encoded);
            }
            catch { return null; }
        }

        /// <summary>调用方串行提交已验证的普通配置，然后按原流程重启。</summary>
        public static bool ApplyImport(byte[] prepared)
        {
            if (prepared.Length > AppIconFiles.MaxTransferBytes) return false;
            try
            {
                using var document = JsonDocument.Parse(prepared);
                var config = document.RootElement.Deserialize<AppConfig>(ReadContract);
                if (config == null) return false;
                config.NormalizeCollections();
                AppIconFiles.ImportAssets(document.RootElement, config);
                byte[] ordinary = TransferJson(document.RootElement, config, null);
                lock (_writeLock)
                {
                    long precedingVersion;
                    lock (_lock) precedingVersion = _saveVersion;
                    var dir = Path.GetDirectoryName(ConfigPath);
                    if (dir != null) Directory.CreateDirectory(dir);
#if NET10_0_OR_GREATER
                    using var profile = ProfileWriteLease.Acquire();
#endif
                    BackupBeforeWrite();
                    AtomicFile.WriteAllBytes(ConfigPath, ordinary);
#if NET10_0_OR_GREATER
                    RememberDiskConfig(System.Text.Encoding.UTF8.GetString(ordinary));
#endif
                    PublishReplacement(precedingVersion, null, config);
                }
                return true;
            }
            catch { return false; }
        }

        public static AppConfig? ReadPreparedConfig(byte[] prepared)
        {
            if (prepared.Length > AppIconFiles.MaxTransferBytes) return null;
            try
            {
                var config = JsonSerializer.Deserialize<AppConfig>(prepared, ReadContract);
                config?.NormalizeCollections();
                return config;
            }
            catch { return null; }
        }

        private static void WriteMap(Utf8JsonWriter writer, Dictionary<string, string> map)
        {
#if NET10_0_OR_GREATER
            JsonSerializer.Serialize(writer, map, PersistenceJsonContext.Default.StringMap);
#else
            JsonSerializer.Serialize(writer, map);
#endif
        }

        // Asset data exists only in explicit backups, never in the frequently loaded/saved config.json.
        private static byte[] TransferJson(JsonElement root, AppConfig config, Dictionary<string, string>? assets)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    // An ordinary settings transfer must not install automation on restart.
                    // An in-place upgrade still migrates the original config via AutoRuleStore.
                    if (property.Name is not ("AppIconAssets" or nameof(AppConfig.AppIcons) or "AutoRules"))
                        property.WriteTo(writer);
                }
                writer.WritePropertyName(nameof(AppConfig.AppIcons));
                WriteMap(writer, config.AppIcons);
                if (assets != null && assets.Count > 0)
                {
                    writer.WritePropertyName("AppIconAssets");
                    WriteMap(writer, assets);
                }
                writer.WriteEndObject();
            }
            if (buffer.Length > AppIconFiles.MaxTransferBytes) throw new InvalidDataException("Configuration backup too large.");
            return buffer.ToArray();
        }
    }
}
