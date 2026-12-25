using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AppsPageView
{
    private AudioGroups Groups => _actions.Host.Audio.Groups;
    private ColorPickerWindow? _groupPicker;
    private AudioAppInfo? _groupPress;
    private sealed class GroupRenameRequest(string id)
    {
        internal readonly string Id = id;
        internal bool Posted;
    }
    private GroupRenameRequest? _pendingGroupRename;
    private UiPoint _groupPointer;
    private readonly UiVerticalReorder<string> _order = new();
    private AudioGroup? VisibleGroup => _selectedApp == null ? null : Groups.For(_selectedApp);
    private bool ShowMic => _actions.Config.ExperimentalMic;

    private PanelPeakMeter? _groupMeter;
    private int[] _groupPeakPids = [];
    private float _groupPeak;
    private IDisposable? _groupPeakTick;
#if SONICROUTE_PHONE
    private string[] _groupExternalSources = [];
    private int _groupWake;
    private void WakeGroupPeak()
    {
        if (Interlocked.Exchange(ref _groupWake, 1) != 0) return;
        if (!_actions.Host.TryPost(() =>
        {
            Interlocked.Exchange(ref _groupWake, 0);
            if (_groupPeakTick == null) ReadGroupPeak();
        })) Interlocked.Exchange(ref _groupWake, 0);
    }
#endif
    private void StopGroupPeak()
    {
        _groupMeter?.Dispose();
        _groupMeter = null;
        _groupPeakPids = [];
        _groupPeakTick?.Dispose();
        _groupPeakTick = null;
        _groupPeak = 0;
#if SONICROUTE_PHONE
        if (_groupExternalSources.Length > 0) ExternalAudioBridge.PeakActivity -= WakeGroupPeak;
        _groupExternalSources = [];
#endif
    }

    private void RefreshGroupPeak()
    {
        if (!_active || !_actions.Config.ShowAppPeakMeter || VisibleGroup?.Id is not { } id)
        {
            StopGroupPeak();
            return;
        }
        var members = _apps.Where(a => a.AudioGroupId == null && !a.IsExternalOffline && Groups.For(a)?.Id == id).ToArray();
        var pids = members.Where(a => !a.IsExternal && a.ProcessId is > 0 and <= int.MaxValue)
            .Select(a => (int)a.ProcessId).ToHashSet();
        _groupPeakPids = pids.ToArray();
        if (pids.Count > 0)
        {
            _groupMeter ??= new PanelPeakMeter((meter, catalog) => _actions.Host.TryPost(() =>
            {
                if (!_active || meter != _groupMeter) return;
                if (catalog) TriggerRefresh(true);
                if (_groupPeakTick == null) ReadGroupPeak();
            }), sessionVolume: _actions.Host.Audio.PublishExternalSessionVolume);
            _groupMeter.SetTargets(pids);
        }
        else { _groupMeter?.Dispose(); _groupMeter = null; }
#if SONICROUTE_PHONE
        var sources = members.Select(a => a.ExternalSourceId).OfType<string>().ToArray();
        if (_groupExternalSources.Length == 0 && sources.Length > 0) ExternalAudioBridge.PeakActivity += WakeGroupPeak;
        if (_groupExternalSources.Length > 0 && sources.Length == 0) ExternalAudioBridge.PeakActivity -= WakeGroupPeak;
        _groupExternalSources = sources;
#endif
        if (_groupPeakTick == null) ReadGroupPeak();
    }

    private void ReadGroupPeak()
    {
        _groupPeakTick = null;
        if (!_active || !_actions.Config.ShowAppPeakMeter || VisibleGroup is not { } group) return;
        bool active = _groupMeter?.IsSampling == true;
        float value = 0;
        if (_groupMeter != null)
        {
            foreach (int pid in _groupPeakPids) value = Math.Max(value, _groupMeter.Read(pid));
            _groupMeter.Sample();
        }
#if SONICROUTE_PHONE
        if (_actions.Host.Audio.ExternalAudio is { } bridge)
            foreach (string source in _groupExternalSources)
            {
                var read = bridge.ReadPeak(source, consume: false);
                active |= read.Active;
                value = Math.Max(value, read.Peak);
            }
#endif
        if (group.Muted || group.Volume == 0) value = 0;
        float previous = _groupPeak;
        UiPrimitives.UpdateVolumePeak(ref _groupPeak, value);
        if (UiPrimitives.HasVolumePeakChanged(previous, _groupPeak)) _actions.Invalidate();
        if (active || _groupPeak > 0)
            _groupPeakTick = _actions.Host.ScheduleOnce(TimeSpan.FromMilliseconds(50), ReadGroupPeak);
    }

    internal void UpdateGroupScalars()
    {
        if (_sources.Count == 0) return;
        if (_selectedApp is { AudioGroupId: not null } app && Groups.Find(app.AudioGroupId) is { } group)
        {
            if (!_actions.Host.HasPendingVolume(app)) _selectedVolume = group.Volume;
            _selectedMuted = group.Muted;
        }
        RefreshVisibleScalars();
        _actions.Invalidate();
    }

    private void RenderGroupDragPreview(D2dTarget g, UiThemePalette t, UiRect area)
    {
        if (_groupPress != null && _order.Dragging)
        {
            var preview = new UiRect(Math.Clamp(_groupPointer.X + 13, area.X, Math.Max(area.X, area.Right - 160)),
                Math.Clamp(_groupPointer.Y - 15, area.Y, Math.Max(area.Y, area.Bottom - 30)), 158, 30);
            g.FillRoundedRect(preview, 8, t.SurfaceBg);
            g.DrawRoundedRect(preview, 8, t.Accent, 1.2f);
            g.DrawText(GetAppDisplayLabel(_groupPress), preview.Deflate(8, 0), t.Accent, 12, 600);
        }
    }

    private void SyncGroupDock(AudioGroup? selected = null)
    {
        _filterMode = AppFilterMode.All;
        _searchQuery = "";
        Dock.ResetScroll();
        _dockResultsScroll.Offset = 0;
        _apps.RemoveAll(a => a.AudioGroupId != null);
        _apps.InsertRange(0, Groups.All.Select(AudioGroups.Node));
        RebuildFilteredApps();
        var target = selected != null ? AudioGroups.Node(selected) : _filteredApps.FirstOrDefault();
        if (target == null) ClearAppSelection(); else SelectSingleApp(target);
        TriggerRefresh(false);
        _actions.Invalidate();
    }

    private void CreateGroup()
    {
        string id = Groups.Create(L10n.T("Group.Title") + " " + (Groups.All.Length + 1));
        if (Groups.Find(id) is not { } group) return;
        SyncGroupDock(group);
        EditGroupName(id);
    }

    private void EditGroupName(string id)
    {
        if (!_active || Groups.Find(id) is not { } group) return;
        if (VisibleGroup?.Id != id) SelectSingleApp(AudioGroups.Node(group));
        // Selection clears the source cards until the route snapshot arrives. An editor opened
        // against a placeholder tag would be closed immediately by InlineEditHost.FinishLayout.
        _pendingGroupRename = new(id);
        _actions.Invalidate();
    }

    private void ScheduleGroupRename(SourceCard card)
    {
        if (_pendingGroupRename is not { Posted: false } request || card.App.AudioGroupId != request.Id) return;
        request.Posted = _actions.Host.TryPost(() =>
        {
            if (_pendingGroupRename != request) return;
            _pendingGroupRename = null;
            if (!_active || _actions.ActiveInlineEditTag != null || !_sources.Contains(card)
                || VisibleGroup is not { } group || group.Id != request.Id) return;
            var rect = WorldToScreen(card.Ports.Rename);
            if (UiHitMap.Intersect(_canvasRect, rect).IsEmpty) return;
            _actions.StartInlineEdit(card.Id("apps.rename"), rect, group.Name, null, (text, viaEnter) =>
            {
                if (viaEnter && !string.IsNullOrWhiteSpace(text))
                    Groups.Change(request.Id, g => g with { Name = text.Trim() });
                _actions.Invalidate();
            }, selectAll: true, maxLength: 80);
        });
    }

    private void ShowGroupMenu(AudioGroup group, UiRect anchor)
    {
        string id = group.Id;
        int index = Array.FindIndex(Groups.All, v => v.Id == id);
        UiColor.TryParseHex(group.Color, out var color);
        var items = new List<UiMenuItem>
        {
            UiMenuItem.Information(Groups.Status(id).Text),
            new() { Text = L10n.T("Apps.Rename"), Icon = UiIcon.Edit, Click = () => EditGroupName(id) }
        };
        UiMenuItem.AddPlugin(items, "group.context_menu", id);
        AddIconMenuItems(items, group.Target);
        bool custom = Groups.CustomIcon(group) != null;
        items.AddRange([
            new() { Text = L10n.T("Group.Icon"), SubItems = AudioGroups.Icons
                .Select(symbol => new UiMenuItem { Text = symbol, Checked = !custom && group.Icon == symbol,
                    Click = () =>
                    {
                        if (ResetCustomIcon(group.Target, notify: false))
                            Groups.Change(id, v => v with { Icon = symbol });
                    } }).ToList() },
            new() { Text = L10n.T("Group.Color"), Icon = UiIcon.Palette,
                Click = () => _groupPicker = ColorPickerWindow.Open(_actions.OwnerWindow, _actions.Theme, color,
                    c => Groups.Change(id, v => v with { Color = c.ToHexRgb() })) },
            new() { Text = L10n.T("Group.Up"), Icon = UiIcon.ChevronUp, Enabled = index > 0, Click = () => Groups.Move(id, index - 1) },
            new() { Text = L10n.T("Group.Down"), Icon = UiIcon.ChevronDown, Enabled = index < Groups.All.Length - 1,
                Click = () => Groups.Move(id, index + 1) },
            UiMenuItem.Separator(),
            new() { Text = L10n.T("Group.New"), Icon = UiIcon.Plus, Click = () => CreateGroup() },
            new() { Text = L10n.T("Group.Delete"), Icon = UiIcon.Delete, Click = () =>
                {
                    if (!NativeDialogs.Confirm(_actions.OwnerWindow.Handle, group.Name, L10n.T("Group.DeleteHint"))) return;
                    Groups.Delete(id);
                    SyncGroupDock();
                } }
        ]);
        _actions.ShowMenu(anchor, items);
    }

    private void BeginGroupDrag(AudioAppInfo app, UiPointerEventArgs e)
    {
        _groupPress = app;
        _groupPointer = new(e.X, e.Y);
        if (app.AudioGroupId != null) _order.Begin(app.AudioGroupId, e.Y);
    }

    private bool EndGroupDrag(UiPointerEventArgs? args)
    {
        var source = _groupPress;
        _groupPress = null;
        bool dragged = _order.Dragging;
        var drop = _order.End(args != null && Dock.Viewport.Contains(args.X, args.Y));
        if (drop is { } sort)
        {
            int offset = Array.FindIndex(Groups.All, group => group.Id == sort.Anchor);
            int original = Array.FindIndex(Groups.All, group => group.Id == sort.Source);
            if (offset >= 0 && original >= 0) Groups.Move(sort.Source, offset + (sort.After ? 1 : 0) - (original < offset ? 1 : 0));
        }
        else if (args != null && source != null && !dragged) SelectSingleApp(source);
        _actions.Invalidate();
        return source != null;
    }
}
