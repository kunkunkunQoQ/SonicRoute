using System.Security.Cryptography;
using System.Text;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AppsPageView
{
    // All sources use the same app card, port geometry, wire layer and hit map.
    // Only rows in the currently selected neighborhood are projected.
    private sealed class CardPorts
    {
        internal UiRect Rename, More, AddBounds, MasterZone, ForwardZone, MicZone;
        internal UiPoint Add, Native, Mic, Inlet, MicOut;
        internal readonly Dictionary<string, UiPoint> Forwards = new(IdCmp);
    }

    private sealed class SourceCard(string layoutKey)
    {
        internal readonly string Key = layoutKey;
        internal string Id(string control) => Key + "/" + control;
        internal readonly CardPorts Ports = new();
        internal AudioAppInfo App = null!;
        internal AudioGroup? Group;
        internal GroupMember? Member;
        internal bool Bus => App.AudioGroupId != null;
        internal string? Primary, Input;
        internal readonly List<string> Forwards = [];
        internal readonly HashSet<string> Standby = new(IdCmp);
        internal readonly Dictionary<string, MirrorGainState> Gains = new(IdCmp);
        internal int Volume;
        internal bool Muted, Manual, Positioned;
        internal float X, Y, Height;
        internal float Width => Bus ? 252f : AppsCanvasMetrics.AppNodeWidth;
        internal UiRect Bounds => new(X, Y, Width, Height);
        internal bool Mic;
        internal MirrorGainState Gain(string id) => Gains.GetValueOrDefault(id, MirrorGainState.Default);
    }

    private readonly List<SourceCard> _sources = [];
    private readonly CardPorts _mainPorts = new();
    private Dictionary<string, int> _visibleLevels = new();
    private Dictionary<string, string> _visibleInputs = new();
    private SourceCard? _dragSource, _popupSource;
    private bool _autoSourceViewport;
    private static string SourceKey(string stable) =>
        "source:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable)).AsSpan(0, 16));
    private SourceCard? SourceAt(float x, float y) => _sources.Find(n => GetAppDropRect(n).Contains(x, y));
    private SourceCard? GroupCard(string? target) => AudioGroup.IsTarget(target)
        ? _sources.Find(n => n.Bus && IdCmp.Equals(n.App.Identity, target)) : null;

    private SourceCard? SourceByHit(ref string? id)
    {
        if (id == null || !id.StartsWith("source:", StringComparison.Ordinal)) return null;
        int split = id.IndexOf('/');
        if (split < 0) return null;
        string key = id[..split];
        var source = _sources.Find(s => s.Key == key);
        // A stale hit belongs to a retired card, never to the newly selected unprefixed app.
        if (source != null) id = id[(split + 1)..];
        return source;
    }
    private SourceCard? PrimaryCard => _sources.Find(c => c.App.Identity == _selectedIdentity);

    private void CollectSources(AudioAppInfo selected)
    {
        if (VisibleGroup is not { } group)
        {
            if (_dragSource != null) CancelCanvasInteraction(false);
            if (_popupSource != null) ClosePopups();
            _sources.Clear();
            return;
        }
        var old = _sources.ToDictionary(s => s.Key);
        _sources.Clear();
        void Add(AudioAppInfo app, string stable, GroupMember? member)
        {
            string key = SourceKey(stable);
            var c = old.GetValueOrDefault(key) ?? new SourceCard(key);
            c.App = app;
            c.Group = group;
            c.Mic = !app.IsExternal && ShowMic;
            c.Member = member;
            if (_dragSource != c && !_actions.Host.HasPendingVolume(app))
            {
                c.Volume = c.Bus ? group.Volume : app.IsExternalOffline ? -1 : _visibleLevels.GetValueOrDefault(app.Identity, -1);
                c.Muted = c.Bus ? group.Muted : _mutedByIdentity.GetValueOrDefault(app.Identity);
            }
            c.Forwards.Clear();
            c.Standby.Clear();
            c.Gains.Clear();
            c.Primary = c.Bus ? AudioGroups.Runtime(group.Output) ?? group.Output ?? AudioService.SystemDefaultDeviceId : group.Target;
            c.Input = !c.Mic ? null : c.Bus ? group.Input : member?.Input ??
                (group.Input != null ? group.Target :
                    app.Identity == _selectedIdentity ? DisplayedInput : _visibleInputs.GetValueOrDefault(app.Identity));
            foreach (var sink in (c.Bus ? group.Forwards : member?.Forwards) ?? [])
            {
                string id = AudioGroups.Runtime(sink.Id) ?? sink.Id;
                if (IdCmp.Equals(id, c.Primary)) continue;
                c.Forwards.Add(id);
                if (AudioGroups.SamePlaybackEndpoint(sink.Id, group.Output, _routingDefaultRenderId))
                    c.Standby.Add(id);
                c.Gains[id] = sink.Gain;
            }
            c.Height = ComputeAppNodeHeight(app, c.Forwards.Count, c.Mic);
            _sources.Add(c);
        }

        if (selected.AudioGroupId != null)
        {
            var members = new Dictionary<string, AudioAppInfo>();
            foreach (var app in _apps)
            {
                if (app.AudioGroupId != null || Groups.Key(app) is not { } key) continue;
                if (!members.TryGetValue(key, out var other) || app.HasActiveSession && !other.HasActiveSession) members[key] = app;
            }
            foreach (var m in group.Members)
            {
                var app = members.GetValueOrDefault(m.Key) ?? BuildOfflineGroupMemberCard(m);
                Add(app, m.Key, m);
            }
        }
        else if (Groups.Member(selected) is { } member) Add(selected, member.Key, member);
        Add(selected.AudioGroupId == group.Id ? selected : AudioGroups.Node(group), group.Target, null);
        if (_dragSource != null && !_sources.Contains(_dragSource)) CancelCanvasInteraction(false);
        if (_popupSource != null && !_sources.Contains(_popupSource)) ClosePopups();
    }

    private static AudioAppInfo BuildOfflineGroupMemberCard(GroupMember m)
    {
        bool isExt = m.Key.StartsWith("ext:", StringComparison.Ordinal);
        string? extKey = isExt ? m.Key[4..] : null;
        string? proc = null;
        string? sourceLabel = null;
        if (extKey != null)
        {
            string cat = ExternalAudioSelectors.DetectCategory(null, extKey, extKey);
            if (cat == ExternalAudioSelectors.Bluetooth)
            {
                proc = extKey;
                sourceLabel = L10n.T("Auto.ExtSourceBluetooth");
            }
            else if (cat == ExternalAudioSelectors.WindowsLink)
            {
                proc = extKey;
                sourceLabel = L10n.T("Auto.ExtSourceWindows");
            }
            else if (cat == ExternalAudioSelectors.AirPlay)
            {
                proc = "airplay:receiver";
                sourceLabel = "AirPlay";
            }
            else if (cat == ExternalAudioSelectors.Android)
            {
                int nl = extKey.IndexOf('\n');
                proc = nl > 0 && nl < extKey.Length - 1 ? "android:" + extKey[(nl + 1)..] : extKey;
                sourceLabel = L10n.T("Auto.ExtSourceAndroid");
            }
            else
            {
                proc = extKey;
            }
        }
        return new AudioAppInfo
        {
            ProcessId = 0,
            DisplayName = m.Label,
            ProcessName = proc,
            SourceLabel = sourceLabel,
            IsExternalOffline = true,
            ExternalSourceId = extKey,
            ExternalPreferenceKey = extKey,
            IconPath = m.Key.StartsWith("EXE:", StringComparison.Ordinal) ? m.Key[4..] : null
        };
    }

    private void RefreshVisibleScalars()
    {
        // Group gain changes do not alter any member's independent level.
        // Reuse writer confirmations/catalog snapshots instead of querying all
        // of the member sessions again during every slider movement.
        foreach (var c in _sources)
        {
            if (!c.Bus || Groups.Find(c.App.AudioGroupId!) is not { } g) continue;
            if (!_actions.Host.HasPendingVolume(c.App)) c.Volume = g.Volume;
            c.Muted = g.Muted;
        }
    }

    private void RenameCard(AudioAppInfo app)
    {
        if (app.AudioGroupId != null) { EditGroupName(app.AudioGroupId); return; }
        if (_sources.Find(c => c.App.Identity == app.Identity) is not { } card) { BeginInlineRename(); return; }
        string? persistKey = app.PersistenceKey;
        if (string.IsNullOrWhiteSpace(persistKey)) return;
        _aliasEditor.Open(card.Id("apps.rename"), WorldToScreen(card.Ports.Rename), persistKey,
            device: false, displayName: GetAppDisplayLabel(app));
    }

    private void SetCardVolume(SourceCard? c, int level)
    {
        if (c == null) { ApplyAppSliderVolume(level); return; }
        if (!_sources.Contains(c) || c.App.IsExternalOffline || c.Volume < 0) return;
        c.Volume = level;
        if (c.App.Identity == _selectedIdentity) _selectedVolume = level;
        _actions.Host.QueueAppVolume(c.App, level, FeedbackKind.AppsWarning);
        _actions.Invalidate();
    }

    private void ToggleCardMute(SourceCard? c)
    {
        if (c == null) { ToggleSelectedAppMute(); return; }
        if (!_sources.Contains(c) || c.App.IsExternalOffline || c.Volume < 0) return;
        c.Muted = !c.Muted;
        _mutedByIdentity[c.App.Identity] = c.Muted;
        if (c.App.Identity == _selectedIdentity) _selectedMuted = c.Muted;
        _actions.Invalidate();
        _actions.Host.ToggleAppMute(c.App, FeedbackKind.AppsWarning);
    }

    private void SetCardGain(SourceCard? card, string device, int? level = null, bool toggle = false, int? max = null, bool persist = true)
    {
        if (card == null)
        {
            ChangeForwardGain(device, level, toggle, max, persist);
            return;
        }
        if (!_sources.Contains(card) || card.Standby.Contains(device)) return;
        var gain = card.Gain(device).WithChange(level, null, toggle, max);
        if (AudioGroups.StableOutput(device) is not { } id)
        {
            _actions.ShowNotice(L10n.T("Group.UnstableOutput"));
            return;
        }
        if ((gain.Muted || gain.VolumePercent != 100) && card.Group != null &&
            AudioGroups.OriginalForward(card.Group, card.Member, id))
        {
            _actions.ShowNotice(L10n.T("Group.OriginalGain"));
            return;
        }
        if (max == null && !card.App.IsExternalOffline)
        {
            card.Gains[device] = gain;
            ++_mirrorGainRevision;
            if (level.HasValue)
                _actions.Host.QueueForwardVolume(card.App, device, gain.VolumePercent, persist: persist, FeedbackKind.AppsWarning);
            else if (toggle)
                _actions.Host.ToggleForwardMute(card.App, device, FeedbackKind.AppsWarning);
            _actions.Invalidate();
            return;
        }
        GroupForward[]? Edit(GroupForward[]? outputs) =>
            outputs?.Select(f => IdCmp.Equals(id, f.Id) ? f with { Gain = gain } : f).ToArray();
        if (card.Bus) Groups.Change(card.App.AudioGroupId!, g => g with { Forwards = Edit(g.Forwards) }, gains: true);
        else if (card.Member is { } m) Groups.ChangeMember(m.Key, v => v with { Forwards = Edit(v.Forwards) }, gains: true);
        card.Gains[device] = gain;
        ++_mirrorGainRevision;
        _actions.Host.Audio.PublishVolumeUpdate(VolumeUpdate.Forward(card.App.Identity, device,
            new(gain.VolumePercent, gain.Muted, 1) { Maximum = gain.MaximumVolumePercent }));
        _actions.Invalidate();
    }

    private void SetCardPrimary(SourceCard c, string? output)
    {
        if (!_sources.Contains(c) || c.Bus && AudioGroup.IsTarget(output)) return;
        var target = output ?? AudioService.SystemDefaultDeviceId;
        if (IdCmp.Equals(c.Primary, target)) return;
        if (!c.Bus && !c.App.IsExternalOffline && c.App.Identity == _selectedIdentity)
            SwitchNativeOutputDevice(c.App, target);
        else if (c.Bus) ObservePrimary(Groups.Select(c.App.AudioGroupId!, target, null));
        else RouteApp(c.App, target, c.Member);
    }

    private void RouteApp(AudioAppInfo app, string target, GroupMember? saved = null)
    {
        if (app.AudioGroupId != null) return;
        if (app.IsExternalOffline && saved != null)
            ObservePrimary(Task.Run(async () => await Groups.SelectAppAsync(app, target, null, saved) ?? new ControlReply("error: stale_route")));
        else if (PluginHost.IsSource(app))
            ObservePrimary(QueueExternalOutputs(app, [target], target));
#if SONICROUTE_PHONE
        else if (app.IsExternal && _actions.Host.Audio.ExternalAudio is { } bridge)
            ObservePrimary(Task.Run(() => bridge.SetExternalOutputAsync(app, target)));
#endif
        else if (!app.IsExternal)
            ObservePrimary(_actions.Host.CurrentApp.SelectOutputAsync((int)app.ProcessId, target, FeedbackKind.AppsWarning));
    }

    private async void ObservePrimary(Task<ControlReply> write)
    {
        string? error = null;
        try
        {
            var reply = await write.ConfigureAwait(false);
            error = RouteFeedback.Notice(reply.Text) ??
                (reply.Text.StartsWith("error", StringComparison.OrdinalIgnoreCase) ? reply.Text : null);
        }
        catch (Exception ex) { error = ex.Message; }
        _actions.Host.TryPost(() =>
        {
            if (!_active) return;
            if (error != null) _actions.ShowNotice(error);
            TriggerRefresh(false);
        });
    }

    private void SetCardInput(SourceCard c, string? input)
    {
        if (!c.Mic || AudioGroup.IsTarget(input) && (c.Member == null || !IdCmp.Equals(input, c.Group?.Target))) return;
        if (c.Bus) ObservePrimary(Groups.SelectGroupInput(c.App.AudioGroupId!, input));
        else if (c.Member is { } member)
        {
            // Removing a direct mic reconnects the shared mic. Disconnecting
            // the shared line explicitly selects the system recording device.
            if (input == null && (AudioGroup.IsTarget(c.Input) || member.Input == null && c.Group?.Input == null))
                input = AudioService.SystemDefaultInputDeviceId;
            ObservePrimary(SetMemberInputAsync(member.Key, input));
        }
    }

    private async Task<ControlReply> SetMemberInputAsync(string key, string? input)
    {
        if (!Groups.SelectInput(key, input)) return new("error: " + L10n.T("Group.Missing"));
        await Groups.Completion.ConfigureAwait(false);
        return string.IsNullOrEmpty(Groups.Error(key, AudioGroups.Check.Recording))
            ? new("ok") : new("error: " + L10n.T("Ov.CurrentUnavailable"));
    }

    private void SetCardForward(SourceCard c, string? previous, string? next)
    {
        if (!_sources.Contains(c) || c.Group == null || !c.Bus && c.Member == null) return;
        if (Groups.EditForward(c.Group.Id, c.Member?.Key, previous, next) is { } error)
            _actions.ShowNotice(error);
    }

    private void ArrangeSources(bool reset, AppCanvasLayout? saved, bool reload, bool fit)
    {
        if (_sources.Count == 0) return;
        var prior = BuildMergedRememberedPositions(_activeCanvasAppKey!, saved);
        var occupied = new List<UiRect>(_sources.Count + _deviceNodes.Count);
        var primary = PrimaryCard;
        var bus = GroupCard(primary?.Primary) ?? _sources.First(c => c.Bus);
        int appCount = _sources.Count(c => !c.Bus);
        // Manual positions are resolved before automatic ones, even on a hot plug.
        foreach (var card in _sources)
        {
            if (reload) card.Manual = false;
            if (reset) card.Manual = false;
            else if ((!card.Positioned || reload) && prior.TryGetValue(card.Key, out var p) && p.UserPositioned)
            {
                card.X = p.X; card.Y = p.Y; card.Manual = true;
            }
            if (!card.Manual) continue;
            var pt = AppsCanvasLayoutEngine.NearestFree(card.Bounds, occupied);
            card.X = pt.X; card.Y = pt.Y;
            occupied.Add(card.Bounds);
        }
        foreach (var node in _deviceNodes.Values)
        {
            if (reset) node.IsUserPositioned = false;
            else if ((!node.HasAssignedPosition || reload) && prior.TryGetValue(node.LayoutKey, out var p) && p.UserPositioned)
            {
                node.X = p.X; node.Y = p.Y; node.IsUserPositioned = true;
            }
            if (!node.IsUserPositioned) continue;
            var pt = AppsCanvasLayoutEngine.NearestFree(node.Bounds, occupied);
            node.X = pt.X; node.Y = pt.Y; node.HasAssignedPosition = true;
            occupied.Add(node.Bounds);
        }

        const float left = AppsCanvasMetrics.DefaultStartX, top = AppsCanvasMetrics.DefaultStartY;
        const float gap = 76;
        float column = appCount > 0 ? left + AppsCanvasMetrics.AppNodeWidth + gap : left;
        float focusHeight = _sources.Take(Math.Min(3, appCount)).Sum(c => c.Height + 16) - 16;
        // Keep a readable scale for larger groups. Their remaining rows stay
        // reachable by panning or by the shared fit-to-canvas action.
        float fitHeight = Math.Max(170, _canvasRect.Height - 84);
        focusHeight = Math.Min(focusHeight, Math.Max(610, fitHeight / .58f));
        float y = top;
        float groupY = top + Math.Max(0, (focusHeight - bus.Height) / 2);
        foreach (var c in _sources)
        {
            if (!c.Manual)
            {
                float atY = c.Bus ? groupY : y;
                float atX = c.Bus ? column : left;
                var point = AppsCanvasLayoutEngine.FindFreeSlotInPartition(atY, atX, atX, 1, c.Width, c.Height, occupied);
                c.X = point.X; c.Y = point.Y;
                occupied.Add(c.Bounds);
            }
            if (!c.Manual && c.Bus) groupY = c.Y + c.Height + 16;
            else if (!c.Manual) y = c.Y + c.Height + 16;
            c.Positioned = true;
        }
        float deviceX = column + bus.Width + gap;
        // Connected outputs and inputs are visible near the center before the
        // remaining choices. One clear lane avoids a wire hidden by column one.
        int Rank(CanvasDeviceNode d)
        {
            bool mic = d.Flow == Flow.Capture;
            if (IdCmp.Equals(mic ? bus.Input : bus.Primary, d.DeviceId)) return mic ? 2 : 0;
            if (primary != null && IdCmp.Equals(mic ? primary.Input : primary.Primary, d.DeviceId)) return mic ? 2 : 0;
            if (!mic && bus.Forwards.Contains(d.DeviceId, IdCmp)) return 1;
            if (_sources.Any(c => IdCmp.Equals(mic ? c.Input : c.Primary, d.DeviceId) ||
                !mic && c.Forwards.Contains(d.DeviceId, IdCmp))) return 3;
            return mic ? 5 : 4;
        }
        var devices = _orderedRenderNodes.Concat(_orderedCaptureNodes).OrderBy(Rank).ToArray();
        y = top + MathF.Max(0, MathF.Min(95, (focusHeight - 420) * .5f));
        foreach (var d in devices)
        {
            if (d.IsUserPositioned) continue;
            var pos = AppsCanvasLayoutEngine.FindFreeSlotInPartition(y, deviceX, deviceX, 1, d.Width, d.Height, occupied);
            d.X = pos.X; d.Y = pos.Y; d.HasAssignedPosition = true;
            y = d.Y + d.Height + AppsCanvasMetrics.DefaultDeviceGapY;
            occupied.Add(d.Bounds);
        }
        SyncPrimaryBounds();
        RebuildCanvasCardOrder();
        if (fit && !_canvasRect.IsEmpty)
        {
            float width = deviceX + AppsCanvasMetrics.DeviceNodeWidth - left;
            float height = MathF.Max(MathF.Max(focusHeight, bus.Height), 355);
            float available = MathF.Max(170, _canvasRect.Width - 76);
            _zoom = Math.Clamp(Math.Min(available / width, Math.Max(.56f, fitHeight / height)), AppsCanvasMetrics.MinZoom, 1);
            _panX = 48 + MathF.Max(0, (available - width * _zoom) * .5f) - left * _zoom;
            _panY = 57 + MathF.Max(0, (_canvasRect.Height - 84 - height * _zoom) * .35f) - top * _zoom;
            _needsInitialFit = false;
        }
        else if (reload && primary != null && !_canvasRect.IsEmpty)
        {
            var rect = WorldToScreen(primary.Bounds);
            if (rect.Right < _canvasRect.X + 84 || rect.X > _canvasRect.Right - 40)
                _panX += _canvasRect.CenterX - rect.CenterX;
            if (rect.Bottom < _canvasRect.Y + 84 || rect.Y > _canvasRect.Bottom - 40)
                _panY += _canvasRect.CenterY - rect.CenterY;
        }
    }

    private void SyncPrimaryBounds()
    {
        if (PrimaryCard is not { } card) return;
        _appNodeX = card.X; _appNodeY = card.Y;
        _appNodeHeight = card.Height;
        _appNodeUserPositioned = card.Manual;
    }

    private void ResolveNodeOverlap(string? key)
    {
        var fixedRects = new List<UiRect>();
        foreach (var d in _deviceNodes.Values)
            if (d.NodeKey != key) fixedRects.Add(d.Bounds);
        if (_sources.Count == 0 && key != null)
            fixedRects.Add(new(_appNodeX, _appNodeY, AppsCanvasMetrics.AppNodeWidth, _appNodeHeight));
        foreach (var c in _sources)
            if (c.Key != key) fixedRects.Add(c.Bounds);
        if (key != null && _sources.Find(c => c.Key == key) is { } moved)
        {
            var pt = AppsCanvasLayoutEngine.NearestFree(moved.Bounds, fixedRects);
            moved.X = pt.X; moved.Y = pt.Y; moved.Manual = true;
            SyncPrimaryBounds();
        }
        else if (key != null && _deviceNodes.TryGetValue(key, out var d))
        {
            var pt = AppsCanvasLayoutEngine.NearestFree(d.Bounds, fixedRects);
            d.X = pt.X; d.Y = pt.Y;
        }
        else if (key == null)
        {
            var pt = AppsCanvasLayoutEngine.NearestFree(new(_appNodeX, _appNodeY, AppsCanvasMetrics.AppNodeWidth, _appNodeHeight), fixedRects);
            _appNodeX = pt.X; _appNodeY = pt.Y;
        }
    }

    private void AddGroupOutputMenu(List<UiMenuItem> items, IReadOnlyList<AudioAppInfo> apps, SourceCard? offline = null)
    {
        if (Groups.All.Length == 0 || apps.Count == 0 ||
            offline == null && apps.Any(app => Groups.Key(app) == null || (app.IsExternalOffline && !app.IsExternal))) return;

        var current = offline?.Group ?? Groups.For(apps[0]);
        bool mixed = apps.Count > 1 && apps.Any(app => Groups.For(app)?.Id != current?.Id);
        items.Add(PlaybackSelection.GroupMenu(Groups, mixed ? null : current, target =>
        {
            if (offline != null) { SetCardPrimary(offline, target); return; }
            foreach (var app in apps)
            {
                var existing = Groups.For(app);
                if (existing == null && !AudioGroup.IsTarget(target)) continue;
                if (!IdCmp.Equals(existing?.Target, target)) RouteApp(app, target);
            }
        }, mixed));
    }

    private void ShowSourceMenu(SourceCard c, UiRect anchor)
    {
        if (c.Member == null || !c.App.IsExternalOffline) { ShowAppContextMenu(c.App, anchor); return; }
        var items = new List<UiMenuItem> { UiMenuItem.Information(c.Member.Label + " · " + L10n.T("Group.Offline")) };
        AddGroupOutputMenu(items, [c.App], c);
        items.Add(new() { Text = L10n.T("Apps.Output"), Icon = UiIcon.Speaker, Click = () => OpenPortPicker(c, Flow.Render) });
        _actions.ShowMenu(anchor, items);
    }

    private bool DropOnDock(UiPointerEventArgs e)
    {
        if (_hit?.HitTest(e.X, e.Y)?.Id is not { } target || !_appRows.TryGetValue(target, out var app)) return false;
        if (_wireOriginKind == WireDragOriginKind.NativePort && app.AudioGroupId != null && _dragSource?.Bus != true)
            SetPrimary(_dragSource, app.Identity);
        else if (_wireOriginKind == WireDragOriginKind.RenderDevicePort && _wireOriginDeviceId is { } id)
            RouteApp(app, id);
        return true;
    }

    private void OpenPortPicker(SourceCard? source, Flow flow)
    {
        var app = source?.App ?? _selectedApp;
        bool playback = flow == Flow.Render;
        if (app == null || !playback && (app.IsExternal || !ShowMic)) return;
        var devices = playback ? _orderedRenderNodes : _orderedCaptureNodes;
        var choices = devices.Select(n => new ComboChoice(n.DeviceId, n.PrimaryName, n.Icon)).ToList();
        ComboChoice GroupChoice(AudioGroup group) =>
            new(group.Target, Groups.Label(group), UiIcon.Templates, ComboAppIcon.ForGroup(Groups.CustomIcon(group)));
        if (playback && app.AudioGroupId == null)
            foreach (var group in source?.Member != null ? Groups.All : Groups.TargetsFor(app))
                choices.Add(GroupChoice(group));
        if (!playback && source is { Member: not null, Group: { Input: not null } shared })
            choices.Add(GroupChoice(shared));
        var ports = source?.Ports ?? _mainPorts;
        var port = playback ? ports.Native : ports.Mic;
        var selected = playback ? source?.Primary ?? GetDisplayedNativeOutputId(app)
            : source == null ? DisplayedInput : source.Input;
        if (!playback && source?.Bus == true)
            choices.Insert(0, new("", L10n.T("Ov.Unset"), UiIcon.Reset));
        if (choices.Count == 0) return;
        _actions.ShowCombo(WorldToScreen(new UiRect(port.X - 218, port.Y - 12, 218, 24)), choices,
            selected ?? "", picked =>
            {
                if (playback) SetPrimary(source, PlaybackSelection.ToggleGroupTarget(selected, picked.Key));
                else SetInput(source, picked.Key.Length == 0 ? null : picked.Key);
            });
    }
}
