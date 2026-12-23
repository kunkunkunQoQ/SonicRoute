using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AutomationPageView(IViewHostActions actions) : IViewPage, IViewAnimationPatch
{
    private readonly UiScrollState _listScroll = new();
    private readonly UiScrollState _editorScroll = new();
    private readonly UiSegmentedSwitchMotion _switches = new();
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (AutoRuleStep Step, AutoRuleAction Action)> _fileDropTargets = new(StringComparer.Ordinal);

    private List<AutoRule> _rules = new();
    private readonly Dictionary<string, string> _ruleSummaries = new(StringComparer.Ordinal);
    private Endpoint[] _outputs = [];
    private Endpoint[] _inputs = [];
    private AudioAppInfo[] _apps = [];
    private bool _loadingDevices;

    private string _searchText = "";
    private string? _selectedRuleId;
    private int _stateFilter;
    private int _triggerFilter = -1;
    private AutoRule? _editingRule;
    private List<AutoRuleStep> _editingSteps = new();
    private List<AutoRuleCondition> _editingConditions = new();
    private readonly HashSet<AutoRuleStep> _expandedStepOptions = new(ReferenceEqualityComparer.Instance);
    private bool _isNewDraft;
    private string? _templateHint;
    private bool _capturingHotkey;
    private string? _recordingListRuleId;
    private Dictionary<string, string>? _listRegsBeforeCapture;
    private int _openWithRequest;


    // Rule drag-to-reorder state
    private readonly List<(string RuleId, UiRect RowRect)> _visibleRuleRows = new();
    private string? _dragRuleId;
    private bool _ruleDragging;
    private float _ruleDragStartY;
    private float _ruleDragPointerY;
    private string? _dropRuleId;
    private bool _dropRuleAfter;
    private UiRect _listViewport;
    private float _ruleRowsOffset;

    private readonly UiVerticalReorder<int> _stepOrder = new();
    private UiRect _editorViewport;

    // Volume slider drag state
    private int _draggingVolStepIndex = -1;
    private UiRect _draggingVolSliderRect;
    private readonly Dictionary<int, UiRect> _stepVolSliders = new();

    private bool _observed;
    private bool _disposed;

    public bool NeedsAnimationTick => RuleScrollDirection() != 0 || _stepOrder.NeedsScrollTick(_editorScroll, _editorViewport);

    private int RuleScrollDirection()
    {
        if (!_ruleDragging || _listViewport.IsEmpty) return 0;
        float edge = MathF.Min(24f, _listViewport.Height / 2f);
        if (_ruleDragPointerY < _listViewport.Y + edge && _listScroll.Offset > 0f) return -1;
        if (_ruleDragPointerY > _listViewport.Bottom - edge && _listScroll.Offset < _listScroll.MaxOffset) return 1;
        return 0;
    }

    public bool TickAnimation(long now, float elapsedSeconds)
    {
        if (!_ruleDragging) return _stepOrder.TickScroll(_editorScroll, _editorViewport, elapsedSeconds);
        int direction = RuleScrollDirection();
        if (direction == 0 || elapsedSeconds <= 0f) return false;
        _listScroll.Offset += direction * 500f * elapsedSeconds;
        _listScroll.Clamp();
        UpdateRuleDropTarget();
        return true;
    }

    public void OnActivated()
    {
        if (!_observed)
        {
            _observed = true;
            AutoRuleService.ExecutionStateChanged += OnExecutionStateChanged;
        }
        RefreshData();
    }

    internal void OpenNewHotkeyRuleIfIdle()
    {
        if (_editingRule == null) NewRule();
    }

    public void OnDeactivated()
    {
        if (_observed)
        {
            _observed = false;
            AutoRuleService.ExecutionStateChanged -= OnExecutionStateChanged;
        }
        CancelHotkeyCapture();
        CancelListRuleHotkeyCapture();
        OnCaptureLost();
        _switches.Clear();
        actions.CloseInlineEdit(commit: true);
    }

    public bool NeedsAnimationPatch => _switches.Running;
    public void FinishAnimationPatches() => _switches.Finish();
    public int AdvanceAnimationPatches(long now, Span<UiRect> patches) => _switches.Advance(now) ? -1 : 0;
    public void RenderAnimationPatch(D2dTarget g, UiThemePalette theme, UiRect patch) { }

    public void OnFocusLost()
    {
        _openWithRequest++;
        CancelHotkeyCapture();
        CancelListRuleHotkeyCapture();
    }

    public void OnCaptureLost()
    {
        _listScroll.EndDrag();
        _editorScroll.EndDrag();
        _draggingVolStepIndex = -1;
        if (_ruleDragging || _dragRuleId != null)
            CommitOrCancelRuleDrag(commit: false);
        if (_stepOrder.Pressed)
            CommitOrCancelStepDrag(commit: false);
    }

    private void OnExecutionStateChanged()
    {
        actions.Host.TryPost(() =>
        {
            if (!_disposed && _observed) actions.Invalidate();
        });
    }

    public void RefreshData()
    {
        LoadRules();
        if (!_loadingDevices)
        {
            _loadingDevices = true;
            _ = Task.Run(() =>
            {
                Endpoint[] outs = [];
                Endpoint[] ins = [];
                AudioAppInfo[] apps = [];
                try
                {
                    outs = actions.Host.Audio.RenderDevicesWithPhone(includePhoneCurrent: true);
                    ins = ProductAudio.Devices(Flow.Capture);
#if SONICROUTE_PLUGINS
                    apps = actions.Host.Audio.Apps().Where(app => PluginHost.IsSource(app) || !AudioService.IsInternalApplication(app.ProcessId, app.ProcessName)).ToArray();
#else
                    apps = actions.Host.Audio.Apps().Where(app => !AudioService.IsInternalApplication(app.ProcessId, app.ProcessName)).ToArray();
#endif
                }
                catch { }
                actions.Host.TryPost(() =>
                {
                    _loadingDevices = false;
                    if (_disposed) return;
                    _outputs = outs;
                    _inputs = ins;
                    _apps = apps;
                    actions.Invalidate();
                });
            });
        }
    }

    private void LoadRules()
    {
        var orderMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string id in actions.Config.AutomationRuleOrder ?? new List<string>())
            if (!string.IsNullOrWhiteSpace(id) && !orderMap.ContainsKey(id))
                orderMap[id] = orderMap.Count;

        _rules = AutoRuleStore.LoadAll()
            .OrderBy(r => orderMap.TryGetValue(r.Id, out int idx) ? idx : int.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

        _ruleSummaries.Clear();
        foreach (var rule in _rules) _ruleSummaries[rule.Id] = RuleActionSummary(rule);

        if (_editingRule != null && !_isNewDraft)
        {
            var match = _rules.FirstOrDefault(r => r.Id == _editingRule.Id);
            if (match == null)
            {
                _editingRule = null;
                _editingSteps.Clear();

            }
        }
    }

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _clicks.Clear();
        _switches.BeginRender();
        _fileDropTargets.Clear();
        _visibleRuleRows.Clear();
        _stepOrder.ClearRows();
        _stepVolSliders.Clear();

        _listViewport = _editorViewport = default;
        if (_editingRule != null)
            RenderEditorPane(g, t, hit, contentRect);
        else
            RenderLeftPane(g, t, hit, contentRect);
    }

    private void RegisterBtn(string id, UiRect r, UiRect vp, UiHitMap hit, Action onClick, UiCursorKind cursor = UiCursorKind.Hand, string? tooltip = null)
    {
        _clicks[id] = onClick;
        if (r.Bottom > vp.Y && r.Y < vp.Bottom)
        {
            var clipped = UiHitMap.Intersect(r, vp);
            if (!clipped.IsEmpty) hit.Add(id, clipped, cursor, tooltip);
        }
    }

    private void RenderLeftPane(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect card)
    {
        float innerW = card.Width;
        float y = card.Y;

        // Compact unified header: Title + Hint on left, [Templates] [ + New Rule ] on right
        string newLabel = L10n.T("Auto.New");
        string tplLabel = L10n.T("Template.Open");
        string pageTitle = L10n.T("Nav.Automation");
        float newW = MathF.Min(innerW * 0.42f, MathF.Max(104f, MeasureAutoTextWidth(newLabel, 12.5f, 600) + 26f));
        float fullTplW = UiPrimitives.MeasureSecondaryButtonWidth(tplLabel, 12f, hasIcon: true, minWidth: 92f);
        float minTitleW = MathF.Max(140f, MeasureAutoTextWidth(pageTitle, 22f, 600) + 8f);
        bool tplTextMode = innerW - newW - fullTplW - 20f >= minTitleW;
        float tplW = tplTextMode ? fullTplW : 34f;
        const float btnH = 34f, btnGap = 8f;
        float toolbarW = newW + tplW + btnGap;
        float titleW = MathF.Max(40f, innerW - toolbarW - 12f);

        g.DrawText(pageTitle, new UiRect(card.X, y, titleW, 32f), t.TextPrimary, 22f, 600);
        string hint = L10n.T("Auto.Hint");
        float hintH = MeasureAutoTextHeight(hint, titleW, 12f);
        g.DrawText(hint, new UiRect(card.X, y + 34f, titleW, hintH), t.TextSecondary, 12f, 400, wrap: true);

        var newRect = new UiRect(card.Right - newW, y + 2f, newW, btnH);
        UiPrimitives.DrawAccentButton(g, t, hit, "auto.new", newRect, newLabel, fontSize: 12.5f);
        RegisterBtn("auto.new", newRect, card, hit, NewRule);

        var tplRect = new UiRect(newRect.X - btnGap - tplW, y + 2f, tplW, btnH);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "auto.templates", tplRect, tplTextMode ? tplLabel : "",
            fontSize: 12f, icon: UiIcon.Templates, tooltip: tplLabel);
        RegisterBtn("auto.templates", tplRect, card, hit, () => OpenTemplatesMenu(tplRect), UiCursorKind.Hand, tplLabel);

        y = card.Y + MathF.Max(btnH + 4f, 34f + hintH) + 14f;

        // Empty State: hide useless filter bar and show interactive Quick-Start Templates card!
        if (_rules.Count == 0)
        {
            _listViewport = new UiRect(card.X, y, innerW, MathF.Max(60f, card.Bottom - y));
            _listScroll.ViewportHeight = _listViewport.Height;
            float cw = MathF.Max(160f, _listViewport.Width - (_listScroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth + 6f : 0f));

            g.PushClip(_listViewport);
            hit.PushClip(_listViewport);
            float endY = RenderEmptyTemplatesCard(g, t, hit, _listViewport.X, _listViewport.Y - _listScroll.Offset, cw);
            hit.PopClip();
            g.PopClip();

            _listScroll.ContentHeight = MathF.Max(0f, endY - (_listViewport.Y - _listScroll.Offset));
            _listScroll.Clamp();
            _listScroll.Draw(g, t, hit, "auto.list.scroll", _listViewport);
            return;
        }

        // Populated Filter Bar (Search + Status UiSegmentedSwitch + Trigger Combo + properly padded Options button)
        const float ctrlH = 32f, gap = 8f, optW = 32f;
        ReadOnlySpan<UiTextSegment> stateSegs =
        [
            new("auto.state.0", L10n.T("Auto.FilterAllShort")),
            new("auto.state.1", L10n.T("Auto.Enable")),
            new("auto.state.2", L10n.T("Auto.Disable")),
        ];
        Span<float> stateWeights = stackalloc float[3];
        float stateSegW = UiSegmentedSwitch.MeasureTextSegments(stateSegs, stateWeights, fontSize: 11.5f, horizontalPadding: 14f, minSegmentWidth: 42f);
        string TriggerLabel(int n) => n < 0 ? L10n.T("Auto.FilterAllTriggers") : AutomationTriggerTitle((AutoRuleTrigger)n);
        float triggerW = MathF.Min(210f, MathF.Max(118f, MathF.Min(innerW * 0.34f, MeasureAutoTextWidth(TriggerLabel(_triggerFilter), 12f) + 38f)));
        float rightFiltersW = stateSegW + gap + triggerW + gap + optW;
        bool singleFilterRow = innerW - rightFiltersW - gap >= 170f;

        float searchW = singleFilterRow ? innerW - rightFiltersW - gap : innerW - optW - gap;
        var searchRect = new UiRect(card.X, y, MathF.Max(80f, searchW), ctrlH);
        UiPrimitives.DrawTextBox(g, t, hit, "auto.search", searchRect, _searchText, L10n.T("Auto.Search"),
            focused: actions.ActiveInlineEditTag == "auto.search", fontSize: 12f, search: true);
        RegisterBtn("auto.search", searchRect, card, hit, () =>
        {
            actions.StartInlineEdit("auto.search", searchRect, _searchText,
                txt => { _searchText = txt; actions.Invalidate(); },
                (txt, _) => { _searchText = txt; actions.Invalidate(); });
        }, UiCursorKind.IBeam, L10n.T("Auto.Search"));

        float filterRowY = singleFilterRow ? y : y + ctrlH + 8f;
        var optRect = new UiRect(card.Right - optW, y, optW, ctrlH);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "auto.listopt", optRect, "", icon: UiIcon.Options, tooltip: L10n.T("Auto.ListOptions"));
        RegisterBtn("auto.listopt", optRect, card, hit, () => OpenListOptionsMenu(optRect), UiCursorKind.Hand, L10n.T("Auto.ListOptions"));

        float stateX = singleFilterRow ? searchRect.Right + gap : card.X;
        var stateSegRect = new UiRect(stateX, filterRowY + 2f, MathF.Min(stateSegW, singleFilterRow ? stateSegW : innerW * 0.55f), 28f);
        UiSegmentedSwitch.DrawTextSegments(g, t, hit, stateSegRect, stateSegs, stateWeights, Math.Clamp(_stateFilter, 0, 2), enabled: true, fontSize: 11.5f, motion: _switches);
        _clicks["auto.state.0"] = () => { _stateFilter = 0; _listScroll.Offset = 0f; actions.Invalidate(); };
        _clicks["auto.state.1"] = () => { _stateFilter = 1; _listScroll.Offset = 0f; actions.Invalidate(); };
        _clicks["auto.state.2"] = () => { _stateFilter = 2; _listScroll.Offset = 0f; actions.Invalidate(); };

        float trigX = stateSegRect.Right + gap;
        float trigActualW = singleFilterRow ? triggerW : MathF.Max(80f, card.Right - trigX);
        var triggerRect = new UiRect(trigX, filterRowY, trigActualW, ctrlH);
        UiPrimitives.DrawComboBox(g, t, hit, "auto.triggerFilter", triggerRect, TriggerLabel(_triggerFilter), fontSize: 12f);
        RegisterBtn("auto.triggerFilter", triggerRect, card, hit, () =>
            actions.ShowCombo(triggerRect, Enumerable.Range(-1,
#if SONICROUTE_PHONE
                9
#else
                7
#endif
                ).Concat(_rules.Any(r => r.Trigger == AutoRuleTrigger.Plugin) ? new[] { 8 } : []).Select(n => new ComboChoice(n.ToString(), TriggerLabel(n))).ToList(), _triggerFilter.ToString(), p =>
            {
                _triggerFilter = int.Parse(p.Key, CultureInfo.InvariantCulture);
                _listScroll.Offset = 0f;
                actions.Invalidate();
            }));

        y = filterRowY + ctrlH + 10f;

        // Rule list viewport
        _listViewport = new UiRect(card.X, y, innerW, MathF.Max(40f, card.Bottom - y));
        _listScroll.ViewportHeight = _listViewport.Height;

        string query = _searchText.Trim();
        var filtered = query.Length == 0 && _stateFilter == 0 && _triggerFilter < 0 ? _rules :
            _rules.Where(r => (query.Length == 0 || (r.Name ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (_ruleSummaries.TryGetValue(r.Id, out var sum) && sum.Contains(query, StringComparison.OrdinalIgnoreCase)))
                && (_stateFilter == 0 || r.Enabled == (_stateFilter == 1))
                && (_triggerFilter < 0 || (int)r.Trigger == _triggerFilter)).ToList();

        float listPadR = _listScroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth + 6f : 0f;
        float rowW = MathF.Max(160f, _listViewport.Width - listPadR);
        const float rowH = 58f;
        const float listCardPadV = 4f;

        g.PushClip(_listViewport);
        hit.PushClip(_listViewport);
        if (filtered.Count == 0)
        {
            var emptyCard = new UiRect(_listViewport.X, _listViewport.Y, rowW, 68f);
            UiPrimitives.DrawCard(g, t, emptyCard, UiMetrics.CardCornerRadius);
            g.DrawText(L10n.T("Auto.NoMatches"), emptyCard.Deflate(16f, 12f),
                t.TextSecondary, 12.5f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
        }
        else
        {
            _ruleRowsOffset = _listScroll.Offset;
            float topY = _listViewport.Y - _ruleRowsOffset;
            float totalListCardH = filtered.Count * rowH + listCardPadV * 2f;
            var listCard = new UiRect(_listViewport.X, topY, rowW, totalListCardH);
            UiPrimitives.DrawCard(g, t, listCard, UiMetrics.CardCornerRadius);

            float ry = topY + listCardPadV;
            for (int i = 0; i < filtered.Count; i++)
            {
                var rule = filtered[i];
                var rowRect = new UiRect(_listViewport.X, ry, rowW, rowH);
                _visibleRuleRows.Add((rule.Id, rowRect));

                if (rowRect.Bottom >= _listViewport.Y - 2f && rowRect.Y <= _listViewport.Bottom + 2f)
                {
                    if (i > 0)
                        g.DrawLine(rowRect.X + 12f, rowRect.Y, rowRect.Right - 12f, rowRect.Y, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);

                    bool selected = _selectedRuleId == rule.Id;
                    bool running = AutoRuleService.IsRunning(rule.Id);
                    bool isDragged = _ruleDragging && _dragRuleId == rule.Id;
                    string rowId = "auto.row." + rule.Id;

                    // Right controls: [Switch] [Run] [More] (clean 3 controls instead of 5 cramped buttons!)
                    var moreRect = new UiRect(rowRect.Right - 10f - 28f, rowRect.CenterY - 14f, 28f, 28f);
                    var runRect = new UiRect(moreRect.X - 4f - 28f, rowRect.CenterY - 14f, 28f, 28f);
                    var swRect = new UiRect(runRect.X - 10f - 34f, rowRect.CenterY - 12f, 34f, 24f);

                    // Left Grip handle bounds + action icon bounds (computed early so hotkey pill & row click area never overlap)
                    var gripRect = new UiRect(rowRect.X + 6f, rowRect.CenterY - 14f, 18f, 28f);
                    var icon = new UiRect(gripRect.Right + 4f, rowRect.CenterY - 15f, 30f, 30f);
                    float infoX = icon.Right + 10f;
                    float infoRight = swRect.X - 10f;
                    float availInfoW = MathF.Max(40f, infoRight - infoX);

                    bool isHotkeyRule = rule.Trigger == AutoRuleTrigger.Hotkey;
                    bool isRecordingThisRule = isHotkeyRule && _recordingListRuleId == rule.Id;
                    string hkPillId = "auto.hk." + rule.Id;
                    string hkDisplay = "";
                    string? hkTip = null;
                    UiRect hkPillRect = default;
                    bool showHotkeyPill = isHotkeyRule && availInfoW >= 150f;
                    bool showTriggerPill = !isHotkeyRule && availInfoW >= 260f;
                    string trigText = "";
                    float trigPillW = 0f;

                    if (showHotkeyPill)
                    {
                        var registered = _listRegsBeforeCapture ?? actions.Host.HotkeyStatuses;
                        HotkeyBinding.ResolveStatus(AutoRuleService.HotkeyPrefix + rule.Id, rule.Hotkey ?? "",
                            registered, out hkDisplay, out hkTip, checkRegistration: rule.Enabled);
                        float maxHkW = MathF.Min(182f, availInfoW * 0.48f);
                        float hkW = HotkeyBinding.MeasurePillWidth(hkDisplay, isRecordingThisRule, maxHkW);
                        hkPillRect = new UiRect(infoRight - hkW, rowRect.CenterY - 14f, hkW, 28f);
                    }
                    else if (showTriggerPill)
                    {
                        trigText = AutomationTriggerTitle(rule.Trigger);
                        string trigDetail = AutomationTriggerDetail(rule);
                        if (!string.IsNullOrEmpty(trigDetail) && rule.Trigger != AutoRuleTrigger.Startup)
                            trigText += " · " + trigDetail;
                        trigPillW = MathF.Min(availInfoW * 0.42f, MathF.Max(82f, MeasureAutoTextWidth(trigText, 11f, 500) + 18f));
                    }

                    float clickRight = showHotkeyPill ? hkPillRect.X - 8f : swRect.X - 8f;
                    var clickArea = new UiRect(rowRect.X + 24f, rowRect.Y + 2f, MathF.Max(40f, clickRight - (rowRect.X + 24f)), rowH - 4f);
                    bool hot = hit.IsHover(rowId) || (showHotkeyPill && hit.IsHover(hkPillId));
                    if (isDragged)
                        g.FillRoundedRect(rowRect.Deflate(4f, 2f), 8f, t.NavSelected.WithAlphaFraction(0.55f));
                    else if (selected || running || isRecordingThisRule)
                        g.FillRoundedRect(rowRect.Deflate(4f, 2f), 8f, t.NavSelected.WithAlphaFraction(0.70f));
                    else if (hot)
                        g.FillRoundedRect(rowRect.Deflate(4f, 2f), 8f, t.NavHover);

                    RegisterBtn(rowId, clickArea, _listViewport, hit, () => OpenRuleInEditor(rule, false, null), UiCursorKind.Hand, L10n.T("Auto.Edit"));

                    UiPrimitives.DrawGhostIconButton(g, t, hit, "auto.grip." + rule.Id, gripRect, UiIcon.Grip, 13f, tooltip: L10n.T("Auto.DragRules"));

                    // Action category icon badge
                    var firstStep = rule.Actions.Count > 0 ? rule.Actions[0].Action : rule.Action;
                    UiIcon actionIcon = firstStep switch
                    {
                        AutoRuleAction.RunPowerShell => UiIcon.Terminal,
                        AutoRuleAction.LaunchProgram => UiIcon.Switch,
                        AutoRuleAction.ExecuteRule => UiIcon.Link,
                        AutoRuleAction.ShowOsd or AutoRuleAction.ShowQuickPanel or AutoRuleAction.HideQuickPanel => UiIcon.Monitor,
                        AutoRuleAction.ResetAllAppRouting => UiIcon.Reset,
                        AutoRuleAction.SetMicrophoneMute or AutoRuleAction.ToggleMicrophoneMute or AutoRuleAction.SetGlobalMicMute
                            or AutoRuleAction.ToggleGlobalMicMute or AutoRuleAction.SetAppInput or AutoRuleAction.SetSystemInput
                            or AutoRuleAction.SetDefaultInputVolume or AutoRuleAction.AdjustDefaultInputVolume or AutoRuleAction.SetDefaultInputMute
                            or AutoRuleAction.ToggleDefaultInputMute or AutoRuleAction.SetAppInputMute or AutoRuleAction.ToggleAppInputMute => UiIcon.Microphone,
                        _ => UiIcon.Speaker
                    };
                    float iconAlpha = rule.Enabled ? 1f : 0.45f;
                    g.FillRoundedRect(icon, 8f, (rule.Enabled ? t.NavSelected : t.Overlay).WithAlphaFraction(iconAlpha));
                    g.DrawIcon(actionIcon, icon.Deflate(6f), (rule.Enabled ? t.Accent : t.TextSecondary).WithAlphaFraction(iconAlpha));

                    float textW = showHotkeyPill
                        ? MathF.Max(40f, hkPillRect.X - infoX - 10f)
                        : showTriggerPill
                            ? MathF.Max(40f, availInfoW - trigPillW - 10f)
                            : availInfoW;

                    string title = string.IsNullOrWhiteSpace(rule.Name) ? L10n.T("Auto.DefaultNamePrefix") : rule.Name;
                    bool onceRan = rule.Trigger == AutoRuleTrigger.Schedule && rule.ScheduleMode == 0 && !string.IsNullOrWhiteSpace(rule.LastRunKey);
                    bool conflict = HasHotkeyConflict(rule);
                    float labelY = rowRect.CenterY - (conflict ? 24f : 18f);

                    g.DrawText(title, new UiRect(infoX, labelY, textW - (onceRan ? 10f : 0f), 19f),
                        rule.Enabled ? t.TextPrimary : t.TextPrimary.WithAlphaFraction(0.60f), 13f, 600);
                    if (onceRan) g.FillEllipse(infoX + textW - 4f, labelY + 7f, 3f, 3f, t.Accent);

                    string summary = _ruleSummaries[rule.Id];
                    g.DrawText(summary, new UiRect(infoX, labelY + 20f, textW, 16f), t.TextSecondary, 11.5f);
                    if (conflict)
                    {
                        string conflictText = L10n.T("Auto.HotkeyConflict");
                        var conflictRect = new UiRect(infoX, labelY + 36f, textW, 14f);
                        g.DrawText(conflictText, conflictRect, t.Fail, 10.5f);
                        if (MeasureAutoTextWidth(conflictText, 10.5f) > textW)
                            hit.Add("auto.conflict.tip." + rule.Id, UiHitMap.Intersect(conflictRect, _listViewport), UiCursorKind.Arrow, conflictText);
                    }

                    if (showHotkeyPill)
                    {
                        HotkeyBinding.DrawPill(g, t, hit, hkPillId, hkPillRect, hkDisplay, isRecordingThisRule, hkTip ?? L10n.T("Auto.HotkeyHint"));
                        string capturedId = rule.Id;
                        _clicks[hkPillId] = () => StartListRuleHotkeyCapture(capturedId);
                    }
                    else if (showTriggerPill)
                    {
                        var pillRect = new UiRect(infoRight - trigPillW, rowRect.CenterY - 12f, trigPillW, 24f);
                        g.FillRoundedRect(pillRect, 12f, t.SurfaceAlt);
                        g.DrawRoundedRect(pillRect, 12f, t.Border.WithAlphaFraction(0.75f), 1f);
                        g.DrawText(trigText, pillRect.Deflate(8f, 0f), t.TextSecondary, 11f, 500, UiTextAlign.Center, UiVertAlign.Center);
                    }

                    UiPrimitives.DrawSwitch(g, t, hit, "auto.sw." + rule.Id, swRect, rule.Enabled);
                    RegisterBtn("auto.sw." + rule.Id, swRect, _listViewport, hit, () => ToggleRuleEnabled(rule.Id), tooltip: L10n.T(rule.Enabled ? "Auto.Disable" : "Auto.Enable"));

                    string runTip = L10n.T(running ? "Auto.Running" : "Auto.Run");
                    UiPrimitives.DrawGhostIconButton(g, t, hit, "auto.run." + rule.Id, runRect, running ? UiIcon.Waiting : UiIcon.Play, 15f, enabled: !running, tooltip: runTip);
                    if (!running) RegisterBtn("auto.run." + rule.Id, runRect, _listViewport, hit, () => RunRuleById(rule.Id), tooltip: runTip);

                    string moreTip = L10n.T("Auto.More");
                    UiPrimitives.DrawGhostIconButton(g, t, hit, "auto.more." + rule.Id, moreRect, UiIcon.More, 15f, tooltip: moreTip);
                    RegisterBtn("auto.more." + rule.Id, moreRect, _listViewport, hit, () => ShowRuleExtras(rule.Id, moreRect), tooltip: moreTip);

                    if (_ruleDragging && _dropRuleId == rule.Id && _dragRuleId != rule.Id)
                    {
                        float lineY = _dropRuleAfter ? rowRect.Bottom - 1f : rowRect.Y + 1f;
                        g.DrawLine(rowRect.X + 8f, lineY, rowRect.Right - 8f, lineY, t.Accent, 2.5f);
                    }
                }
                ry += rowH;
            }
        }
        hit.PopClip();
        g.PopClip();

        _listScroll.ContentHeight = filtered.Count == 0 ? 72f : filtered.Count * rowH + listCardPadV * 2f + 4f;
        _listScroll.Clamp();
        _listScroll.Draw(g, t, hit, "auto.list.scroll", _listViewport);
    }

    private float RenderEmptyTemplatesCard(D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float w)
    {
        const float pad = 16f, gap = 10f;
        float innerW = MathF.Max(120f, w - pad * 2f);
        var templates = AutoRuleTemplates.All;
        int cols = innerW >= 720f ? 3 : innerW >= 440f ? 2 : 1;
        int rows = (templates.Count + cols - 1) / cols;
        float tileW = (innerW - (cols - 1) * gap) / cols;
        float tileInnerW = MathF.Max(60f, tileW - 20f);

        Span<float> rowHeights = stackalloc float[Math.Max(1, rows)];
        for (int i = 0; i < templates.Count; i++)
        {
            var tpl = templates[i];
            float nameH = MathF.Min(38f, UiPrimitives.MeasureWrappedTextHeight(L10n.T(tpl.NameKey), 12.5f, tileInnerW, 600));
            float descH = UiPrimitives.MeasureWrappedTextHeight(L10n.T(tpl.DescriptionKey), 11.5f, tileInnerW, 400);
            float h = MathF.Max(78f, 10f + nameH + 5f + 19f + 6f + descH + 10f);
            int r = i / cols;
            if (h > rowHeights[r]) rowHeights[r] = h;
        }

        float gridH = Math.Max(0, rows - 1) * gap;
        for (int r = 0; r < rows; r++) gridH += rowHeights[r];

        string title = L10n.T("Auto.EmptyStartTitle");
        string sub = L10n.T("Template.Hint");
        float titleH = UiPrimitives.MeasureWrappedTextHeight(title, 13.5f, innerW, 600);
        float subH = MeasureAutoTextHeight(sub, innerW, 12f);
        float cardH = pad * 2f + titleH + 4f + subH + 14f + gridH;

        var cardRect = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, cardRect, UiMetrics.CardCornerRadius);

        float cx = x + pad;
        float cy = y + pad;
        g.DrawText(title, new UiRect(cx, cy, innerW, titleH), t.TextPrimary, 13.5f, 600, wrap: true);
        cy += titleH + 4f;
        g.DrawText(sub, new UiRect(cx, cy, innerW, subH), t.TextSecondary, 12f, 400, wrap: true);
        cy += subH + 14f;

        float rowTop = cy;
        for (int r = 0; r < rows; r++)
        {
            float rh = rowHeights[r];
            for (int c = 0; c < cols; c++)
            {
                int i = r * cols + c;
                if (i >= templates.Count) break;
                var tpl = templates[i];
                var tile = new UiRect(cx + c * (tileW + gap), rowTop, tileW, rh);
                string tileId = "auto.tpl." + tpl.Id;
                bool hot = hit.IsHover(tileId) || hit.IsActive(tileId);
                g.FillRoundedRect(tile, 10f, hot ? t.NavSelected : t.SurfaceAlt);
                g.DrawRoundedRect(tile, 10f, hot ? t.Accent : t.Border.WithAlphaFraction(0.8f), 1f);

                string name = L10n.T(tpl.NameKey);
                string desc = L10n.T(tpl.DescriptionKey);
                string trig = AutomationTriggerTitle(tpl.Trigger);
                float nameH = MathF.Min(38f, UiPrimitives.MeasureWrappedTextHeight(name, 12.5f, tileInnerW, 600));
                g.DrawText(name, new UiRect(tile.X + 10f, tile.Y + 10f, tileInnerW, nameH),
                    t.TextPrimary, 12.5f, 600, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: true);

                float badgeY = tile.Y + 10f + nameH + 5f;
                float badgeW = MathF.Min(tileInnerW, MathF.Max(46f, MeasureAutoTextWidth(trig, 10.5f, 600) + 14f));
                var badgeRect = new UiRect(tile.X + 10f, badgeY, badgeW, 19f);
                UiPrimitives.DrawBadge(g, t, badgeRect, trig,
                    UiColor.Blend(t.SurfaceBg, t.Accent, t.IsDark ? 0.16 : 0.11), t.Accent, null, 10.5f);

                float descY = badgeRect.Bottom + 6f;
                g.DrawText(desc, new UiRect(tile.X + 10f, descY, tileInnerW, MathF.Max(14f, tile.Bottom - descY - 8f)),
                    t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);

                RegisterBtn(tileId, tile, _listViewport, hit, () => OpenTemplateDraft(tpl), UiCursorKind.Hand, name + "\n" + desc);
            }
            rowTop += rh + gap;
        }

        return cardRect.Bottom + 6f;
    }

    private void OpenTemplateDraft(AutoRuleTemplate tpl)
    {
        string baseName = L10n.T(tpl.NameKey), name = baseName;
        for (int suffix = 2; _rules.Any(rule => string.Equals(rule.Name, name, StringComparison.OrdinalIgnoreCase)); suffix++)
            name = $"{baseName} ({suffix})";
        var draft = tpl.CreateDraft(name);
        OpenRuleInEditor(draft, isNewDraft: true, templateHint: L10n.T("Template.DraftHint") + "\n" + L10n.T(tpl.DescriptionKey));
    }

    private static float MeasureAutoTextWidth(string text, float size = 12f, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, 1200f, 40f, false).Width);

    private static float MeasureAutoTextHeight(string text, float width, float size = 12f) =>
        MathF.Max(size * 1.35f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, 400, MathF.Max(1f, width), 400f, true).Height));

    private void RenderEditorPane(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect card)
    {
        UiPrimitives.DrawCard(g, t, card);
        float pad = 16f;
        float innerW = card.Width - pad * 2f;

        if (_editingRule == null)
        {
            g.DrawText(L10n.T("Auto.Empty"), card.Deflate(24f, 24f), t.TextSecondary, 13.5f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
            return;
        }

        // Fixed bottom Save bar (50px)
        float footerH = 50f;
        _editorViewport = new UiRect(card.X + pad, card.Y + pad, innerW, MathF.Max(60f, card.Height - pad - footerH - 6f));
        _editorScroll.ViewportHeight = _editorViewport.Height;

        float bodyW = MathF.Max(200f, _editorViewport.Width - (_editorScroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth + 8f : 0f));
        float ex = _editorViewport.X;
        float y = _editorViewport.Y - _editorScroll.Offset;
        float startY = y;

        g.PushClip(_editorViewport);
        hit.PushClip(_editorViewport);

        // Compact single-row Editor Title + live trigger summary on right
        string editorTitle = L10n.T(_isNewDraft ? "Auto.EditorNew" : "Auto.EditorEdit");
        g.DrawIcon(UiIcon.Edit, new UiRect(ex, y + 4f, 20f, 20f), t.Accent, 1.8f);
        float titleTextW = MeasureAutoTextWidth(editorTitle, 16.5f, 600) + 8f;
        g.DrawText(editorTitle, new UiRect(ex + 28f, y, MathF.Min(titleTextW, bodyW - 28f), 28f),
            t.TextPrimary, 16.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        string triggerSummary = AutomationTriggerTitle(_editingRule.Trigger);
        string triggerDetail = AutomationTriggerDetail(_editingRule);
        if (!string.IsNullOrEmpty(triggerDetail) && _editingRule.Trigger != AutoRuleTrigger.Startup)
            triggerSummary += " · " + triggerDetail;
        float summaryAvail = bodyW - 28f - titleTextW - 12f;
        if (summaryAvail >= 110f)
        {
            g.DrawText(triggerSummary, new UiRect(ex + 28f + titleTextW + 12f, y, summaryAvail, 28f),
                t.TextSecondary, 12f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }
        y += 34f;

        if (!string.IsNullOrEmpty(_templateHint))
        {
            float th = MeasureAutoTextHeight(_templateHint, bodyW - 20f, 11.5f);
            var hintBox = new UiRect(ex, y, bodyW, th + 12f);
            g.FillRoundedRect(hintBox, 8f, t.SurfaceAlt);
            g.DrawText(_templateHint, hintBox.Deflate(10f, 6f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            y = hintBox.Bottom + 10f;
        }

        // Unified Compact Basic Info + Trigger Card
        y = RenderBasicAndTriggerCard(g, t, hit, ex, y, bodyW);
        y += 12f;

        // Preconditions Card (AND-combined optional conditions)
        y = RenderConditionsCard(g, t, hit, ex, y, bodyW);
        y += 14f;

        // Steps Section Header with right-aligned "+ Add action" button
        string addActionLabel = L10n.T("Auto.AddAction");
        float addBtnW = MathF.Min(bodyW * 0.42f, MathF.Max(92f, MeasureAutoTextWidth(addActionLabel, 12f, 500) + 24f));
        var addTopRect = new UiRect(ex + bodyW - addBtnW, y, addBtnW, 28f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "edit.step.add.top", addTopRect, addActionLabel, fontSize: 12f);
        RegisterBtn("edit.step.add.top", addTopRect, _editorViewport, hit, AddNewStep);

        string stepsTitle = L10n.T("Auto.Action") + $" ({_editingSteps.Count})";
        g.DrawIcon(UiIcon.Play, new UiRect(ex, y + 6f, 16f, 16f), t.Accent, 1.8f);
        float stepsTitleW = MeasureAutoTextWidth(stepsTitle, 14f, 600) + 8f;
        g.DrawText(stepsTitle, new UiRect(ex + 22f, y, MathF.Min(stepsTitleW, MathF.Max(1f, addTopRect.X - ex - 28f)), 28f),
            t.TextPrimary, 14f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float hintX = ex + 22f + stepsTitleW + 6f;
        float hintW = addTopRect.X - hintX - 10f;
        if (hintW >= 120f)
        {
            string actionsHint = L10n.T("Auto.ActionsHint");
            var hintRect = new UiRect(hintX, y, hintW, 28f);
            g.DrawText(actionsHint, hintRect, t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            if (MeasureAutoTextWidth(actionsHint, 11.5f) > hintW)
                hit.Add("edit.actions.hint", UiHitMap.Intersect(hintRect, _editorViewport), UiCursorKind.Arrow, actionsHint);
        }
        y += 36f;

        for (int i = 0; i < _editingSteps.Count; i++)
        {
            y = RenderStepCard(g, t, hit, ex, y, bodyW, i, _editingSteps[i]);
            y += 8f;
        }

        // Bottom Add step button (shown when 2+ steps so long rules don't require scrolling back up)
        if (_editingSteps.Count >= 2)
        {
            var addStepRect = new UiRect(ex, y + 2f, MathF.Max(130f, addBtnW), 32f);
            UiPrimitives.DrawSecondaryButton(g, t, hit, "edit.step.add", addStepRect, addActionLabel, fontSize: 12f);
            RegisterBtn("edit.step.add", addStepRect, _editorViewport, hit, AddNewStep);
            y = addStepRect.Bottom + 10f;
        }

        hit.PopClip();
        g.PopClip();

        _editorScroll.ContentHeight = MathF.Max(0f, y - startY);
        _editorScroll.Clamp();
        if (_stepOrder.Retarget(_editorScroll, _editorViewport)) actions.Invalidate();
        _editorScroll.Draw(g, t, hit, "edit.scroll", _editorViewport);

        // Footer Save bar
        float fy = card.Bottom - footerH;
        g.DrawLine(card.X + pad, fy, card.Right - pad, fy, t.Border, 1f, roundCaps: false);
        float btnY = fy + 9f;
        float rightX = card.Right - pad;

        string saveLbl = L10n.T("Auto.Save");
        string cancelLbl = L10n.T("Auto.Cancel");
        float saveW = MathF.Max(92f, MeasureAutoTextWidth(saveLbl, 12.5f, 600) + 28f);
        float cancelW = MathF.Max(82f, MeasureAutoTextWidth(cancelLbl, 12.5f, 400) + 26f);

        var saveRect = new UiRect(rightX - saveW, btnY, saveW, 32f);
        UiPrimitives.DrawAccentButton(g, t, hit, "edit.save", saveRect, saveLbl);
        RegisterBtn("edit.save", saveRect, card, hit, SaveEditorRule);

        var cancelRect = new UiRect(saveRect.X - 10f - cancelW, btnY, cancelW, 32f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "edit.cancel", cancelRect, cancelLbl);
        RegisterBtn("edit.cancel", cancelRect, card, hit, CancelEditor);

        int totalDelay = _editingSteps.Sum(s => Math.Max(0, s.DelayMs));
        string footerInfo = string.Format(L10n.T("Auto.StepCountSummary"), _editingSteps.Count);
        if (totalDelay > 0) footerInfo += $" · {L10n.T("Auto.Delay")} {totalDelay} {L10n.T("Auto.DelayUnit")}";
        float footerInfoW = MathF.Max(0f, cancelRect.X - (card.X + pad) - 12f);
        if (footerInfoW >= 80f)
        {
            g.DrawText(footerInfo, new UiRect(card.X + pad, btnY, footerInfoW, 32f),
                t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }
    }

    private void AddNewStep()
    {
        _editingSteps.Add(new AutoRuleStep());
        actions.Invalidate();
    }

    private float RenderBasicAndTriggerCard(D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float w)
    {
        var rule = _editingRule!;
        const float pad = 12f, ctrlH = 32f, colGap = 12f;
        float innerW = MathF.Max(120f, w - pad * 2f);
        bool twoCols = innerW >= 500f;
        float row1H = twoCols ? ctrlH : ctrlH + 8f + ctrlH;

        string nameLabel = L10n.T("Auto.Name");
        string trigLabel = L10n.T("Auto.Trigger");
        float leftLabelW = MathF.Min(innerW * 0.28f, MathF.Max(66f, MeasureAutoTextWidth(nameLabel, 12f) + 10f));
        float hkLabelW = MathF.Min(innerW * 0.30f, MathF.Max(leftLabelW, MeasureAutoTextWidth(L10n.T("Auto.Hotkey"), 12f) + 10f));
        string appLbl = L10n.T("Auto.TriggerApp");
        float appLabelW = MathF.Min(innerW * 0.36f, MathF.Max(leftLabelW, MeasureAutoTextWidth(appLbl, 12f) + 10f));
        string modeLbl = L10n.T("Auto.ScheduleMode");
        float schedLabelW = MathF.Min(innerW * 0.30f, MathF.Max(leftLabelW, MeasureAutoTextWidth(modeLbl, 12f) + 10f));

#if SONICROUTE_PHONE
        bool isExternalTrigger = rule.Trigger is AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected;
        string extLbl = L10n.T("Auto.TriggerExternalSource");
        float extLabelW = MathF.Min(innerW * 0.36f, MathF.Max(leftLabelW, MeasureAutoTextWidth(extLbl, 12f) + 10f));
        bool supportsAutoRestore = rule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.ExternalAudioConnected;
        bool supportsCooldown = rule.Trigger is AutoRuleTrigger.Hotkey or AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit
            or AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected;
#else
        bool isExternalTrigger = false;
        bool supportsAutoRestore = rule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch;
        bool supportsCooldown = rule.Trigger is AutoRuleTrigger.Hotkey or AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit;
#endif
        supportsCooldown |= rule.Trigger == AutoRuleTrigger.Plugin;
        bool hasDynamic = rule.Trigger != AutoRuleTrigger.Startup;
        bool hasConflict = rule.Trigger == AutoRuleTrigger.Hotkey && HasHotkeyConflict(rule);
        bool schedTimeInline = false;
        float schedSegW = 0f;
        ReadOnlySpan<UiTextSegment> schedSegments =
        [
            new("edit.sched.mode.0", L10n.T("Auto.ScheduleOnce")),
            new("edit.sched.mode.1", L10n.T("Auto.ScheduleDaily")),
            new("edit.sched.mode.2", L10n.T("Auto.ScheduleWeekly")),
        ];
        Span<float> schedWeights = stackalloc float[3];
        if (rule.Trigger == AutoRuleTrigger.Schedule)
        {
            schedSegW = UiSegmentedSwitch.MeasureTextSegments(schedSegments, schedWeights, fontSize: 11.5f, horizontalPadding: 14f, minSegmentWidth: 46f);
            schedTimeInline = innerW - schedLabelW - schedSegW - 10f >= 134f;
        }

        string hkHintText = L10n.T(_capturingHotkey ? "Auto.HotkeyCapturing" : "Auto.HotkeyHint");
        float hkHintW = MathF.Max(80f, innerW - hkLabelW);
        float hkHintH = rule.Trigger == AutoRuleTrigger.Hotkey ? MathF.Max(16f, MeasureAutoTextHeight(hkHintText, hkHintW, 11f)) : 0f;
        float hkConflictH = hasConflict ? MathF.Max(16f, UiPrimitives.MeasureWrappedTextHeight(L10n.T("Auto.HotkeyConflict"), 11f, hkHintW, 600)) : 0f;

        float dynamicH = 0f;
        if (rule.Trigger == AutoRuleTrigger.Hotkey)
        {
            dynamicH = ctrlH + 4f + hkHintH + (hasConflict ? 4f + hkConflictH : 0f);
        }
        else if (rule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit or AutoRuleTrigger.Plugin || isExternalTrigger)
        {
            dynamicH = ctrlH;
        }
        else if (rule.Trigger == AutoRuleTrigger.Schedule)
        {
            dynamicH = (schedTimeInline ? ctrlH : ctrlH + 8f + ctrlH) + (rule.ScheduleMode == 2 ? 8f + 26f : 0f);
        }
        float extraOptsH = 0f;
        if (supportsAutoRestore) extraOptsH += 8f + 28f;
        if (supportsCooldown) extraOptsH += 8f + 30f;

        float cardH = pad * 2f + row1H + (hasDynamic ? 14f + dynamicH + extraOptsH : 0f);
        var cardRect = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, cardRect, 12f);

        float cx = x + pad;
        float cy = y + pad;

        if (twoCols)
        {
            float halfW = (innerW - colGap) * 0.5f;
            float trigLabelW = MathF.Min(halfW * 0.42f, MathF.Max(62f, MeasureAutoTextWidth(trigLabel, 12f) + 10f));
            float nameRowLabelW = MathF.Min(halfW * 0.42f, leftLabelW);

            g.DrawText(nameLabel, new UiRect(cx, cy, nameRowLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var nameRect = new UiRect(cx + nameRowLabelW, cy, MathF.Max(60f, halfW - nameRowLabelW), ctrlH);
            UiPrimitives.DrawTextBox(g, t, hit, "edit.name", nameRect, rule.Name, L10n.T("Auto.DefaultNameHint"),
                focused: actions.ActiveInlineEditTag == "edit.name", fontSize: 12.5f);
            RegisterBtn("edit.name", nameRect, _editorViewport, hit, () =>
            {
                actions.StartInlineEdit("edit.name", nameRect, rule.Name, null, (txt, _) => { rule.Name = txt.Trim(); actions.Invalidate(); });
            }, UiCursorKind.IBeam);

            float rx = cx + halfW + colGap;
            g.DrawText(trigLabel, new UiRect(rx, cy, trigLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var trigRect = new UiRect(rx + trigLabelW, cy, MathF.Max(60f, innerW - (rx - cx) - trigLabelW), ctrlH);
            UiPrimitives.DrawComboBox(g, t, hit, "edit.trigger", trigRect, AutomationTriggerTitle(rule.Trigger), fontSize: 12f);
            RegisterBtn("edit.trigger", trigRect, _editorViewport, hit, () => OpenTriggerCombo(trigRect));
            cy += ctrlH;
        }
        else
        {
            float stackLabelW = MathF.Max(leftLabelW, MathF.Min(innerW * 0.30f, MeasureAutoTextWidth(trigLabel, 12f) + 10f));
            g.DrawText(nameLabel, new UiRect(cx, cy, stackLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var nameRect = new UiRect(cx + stackLabelW, cy, MathF.Max(60f, innerW - stackLabelW), ctrlH);
            UiPrimitives.DrawTextBox(g, t, hit, "edit.name", nameRect, rule.Name, L10n.T("Auto.DefaultNameHint"),
                focused: actions.ActiveInlineEditTag == "edit.name", fontSize: 12.5f);
            RegisterBtn("edit.name", nameRect, _editorViewport, hit, () =>
            {
                actions.StartInlineEdit("edit.name", nameRect, rule.Name, null, (txt, _) => { rule.Name = txt.Trim(); actions.Invalidate(); });
            }, UiCursorKind.IBeam);
            cy += ctrlH + 8f;

            g.DrawText(trigLabel, new UiRect(cx, cy, stackLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var trigRect = new UiRect(cx + stackLabelW, cy, MathF.Max(60f, innerW - stackLabelW), ctrlH);
            UiPrimitives.DrawComboBox(g, t, hit, "edit.trigger", trigRect, AutomationTriggerTitle(rule.Trigger), fontSize: 12f);
            RegisterBtn("edit.trigger", trigRect, _editorViewport, hit, () => OpenTriggerCombo(trigRect));
            cy += ctrlH;
        }

        if (!hasDynamic) return cardRect.Bottom;

        cy += 7f;
        g.DrawLine(cx, cy, cardRect.Right - pad, cy, t.Border.WithAlphaFraction(0.60f), 1f, roundCaps: false);
        cy += 7f;

        float dynamicTopY = cy;
        if (rule.Trigger == AutoRuleTrigger.Hotkey)
        {
            g.DrawText(L10n.T("Auto.Hotkey"), new UiRect(cx, dynamicTopY, hkLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var hkRect = new UiRect(cx + hkLabelW, dynamicTopY, MathF.Max(80f, innerW - hkLabelW), ctrlH);
            string hkLabel = _capturingHotkey
                ? L10n.T("Auto.HotkeyCapturing")
                : string.IsNullOrWhiteSpace(rule.Hotkey) ? L10n.T("Auto.HotkeyUnbound") : rule.Hotkey;
            HotkeyBinding.Draw(g, t, hit, "edit.hk.rec", hkRect, hkLabel);
            RegisterBtn("edit.hk.rec", hkRect, _editorViewport, hit, ToggleHotkeyCapture);

            float hkY = dynamicTopY + ctrlH + 4f;
            g.DrawText(hkHintText, new UiRect(hkRect.X, hkY, hkRect.Width, hkHintH),
                t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
            if (hasConflict)
            {
                hkY += hkHintH + 4f;
                g.DrawText(L10n.T("Auto.HotkeyConflict"), new UiRect(hkRect.X, hkY, hkRect.Width, hkConflictH),
                    t.Fail, 11f, 600, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
            }
        }
        else if (rule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit)
        {
            g.DrawText(appLbl, new UiRect(cx, cy, appLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var pickRect = new UiRect(cx + appLabelW, cy, MathF.Max(80f, innerW - appLabelW), ctrlH);
            DrawAppPicker(g, t, hit, "edit.trigapp.pick", pickRect, rule.TriggerApp, fontSize: 12f);
            RegisterBtn("edit.trigapp.pick", pickRect, _editorViewport, hit, () =>
                OpenAppPickerCombo(pickRect, rule.TriggerApp, proc => { rule.TriggerApp = proc; actions.Invalidate(); },
                    includeWindowApps: rule.Trigger == AutoRuleTrigger.AppSwitch));
        }
#if SONICROUTE_PLUGINS
        else if (rule.Trigger == AutoRuleTrigger.Plugin)
            PluginPicker(g, t, hit, "edit.plugin", new UiRect(cx, cy, innerW, ctrlH), true, rule.TriggerApp, key => rule.TriggerApp = key);
#else
        else if (rule.Trigger == AutoRuleTrigger.Plugin)
            g.DrawText(string.IsNullOrWhiteSpace(rule.TriggerApp) ? L10n.T("History.Reason.plugin_unavailable") : rule.TriggerApp,
                new UiRect(cx, cy, innerW, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
#endif
#if SONICROUTE_PHONE
        else if (isExternalTrigger)
        {
            g.DrawText(extLbl, new UiRect(cx, cy, extLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var pickRect = new UiRect(cx + extLabelW, cy, MathF.Max(80f, innerW - extLabelW), ctrlH);
            string selectedExt = string.IsNullOrWhiteSpace(rule.TriggerApp) ? ExternalAudioSelectors.Any : rule.TriggerApp;
            DrawAppPicker(g, t, hit, "edit.trigext.pick", pickRect, selectedExt, fontSize: 12f);
            RegisterBtn("edit.trigext.pick", pickRect, _editorViewport, hit, () =>
                OpenExternalSourcePickerCombo(pickRect, selectedExt, picked => { rule.TriggerApp = picked; actions.Invalidate(); }));
        }
#endif
        else if (rule.Trigger == AutoRuleTrigger.Schedule)
        {
            g.DrawText(modeLbl, new UiRect(cx, cy, schedLabelW - 4f, ctrlH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);

            float ix = cx + schedLabelW;
            var segRect = new UiRect(ix, cy + 2f, MathF.Min(schedSegW, MathF.Max(60f, innerW - schedLabelW)), 28f);
            int curMode = Math.Clamp(rule.ScheduleMode, 0, 2);
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, segRect, schedSegments, schedWeights, curMode, enabled: true, fontSize: 11.5f, motion: _switches);
            _clicks["edit.sched.mode.0"] = () => { rule.ScheduleMode = 0; actions.Invalidate(); };
            _clicks["edit.sched.mode.1"] = () => { rule.ScheduleMode = 1; actions.Invalidate(); };
            _clicks["edit.sched.mode.2"] = () => { rule.ScheduleMode = 2; actions.Invalidate(); };

            ParseScheduleTime(rule.ScheduleTime, out int hh, out int mm);
            float timeX = schedTimeInline ? segRect.Right + 10f : ix;
            float timeY = schedTimeInline ? cy : cy + ctrlH + 8f;
            var hourRect = new UiRect(timeX, timeY, 60f, ctrlH);
            UiPrimitives.DrawComboBox(g, t, hit, "edit.sched.hr", hourRect, hh.ToString("00", CultureInfo.InvariantCulture), fontSize: 12f);
            RegisterBtn("edit.sched.hr", hourRect, _editorViewport, hit, () => OpenHourCombo(hourRect, hh, mm));

            g.DrawText(":", new UiRect(hourRect.Right + 2f, timeY, 10f, ctrlH), t.TextPrimary, 13f, 600, UiTextAlign.Center, UiVertAlign.Center);

            var minRect = new UiRect(hourRect.Right + 14f, timeY, 60f, ctrlH);
            UiPrimitives.DrawComboBox(g, t, hit, "edit.sched.min", minRect, mm.ToString("00", CultureInfo.InvariantCulture), fontSize: 12f);
            RegisterBtn("edit.sched.min", minRect, _editorViewport, hit, () => OpenMinuteCombo(minRect, hh, mm));

            if (curMode == 2)
            {
                float wdY = timeY + ctrlH + 8f;
                g.DrawText(L10n.T("Auto.ScheduleWeekday"), new UiRect(cx, wdY, schedLabelW - 4f, 26f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                float availW = MathF.Max(80f, innerW - schedLabelW);
                float pillW = MathF.Min(46f, (availW - 6f * 5f) / 7f);
                for (int wd = 0; wd < 7; wd++)
                {
                    int day = wd;
                    bool active = rule.ScheduleWeekdays.Contains(day);
                    var pillRect = new UiRect(ix + wd * (pillW + 5f), wdY, pillW, 26f);
                    UiPrimitives.DrawSecondaryButton(g, t, hit, "edit.sched.wd." + day, pillRect, L10n.T("Auto.Wd" + day), active: active, fontSize: 11f);
                    RegisterBtn("edit.sched.wd." + day, pillRect, _editorViewport, hit, () =>
                    {
                        if (rule.ScheduleWeekdays.Contains(day)) rule.ScheduleWeekdays.Remove(day);
                        else rule.ScheduleWeekdays.Add(day);
                        actions.Invalidate();
                    });
                }
            }
        }

        if (supportsAutoRestore || supportsCooldown)
        {
            float optY = dynamicTopY + dynamicH;
            if (supportsAutoRestore)
            {
                optY += 8f;
                var restoreRow = new UiRect(cx, optY, innerW, 28f);
                RegisterBtn("edit.autorestore", restoreRow, _editorViewport, hit, () =>
                {
                    rule.AutoRestoreOnEnd = !rule.AutoRestoreOnEnd;
                    actions.Invalidate();
                }, UiCursorKind.Hand, L10n.T("Auto.AutoRestoreHint"));
                g.DrawIcon(UiIcon.Reset, new UiRect(cx, optY + 6.5f, 15f, 15f),
                    rule.AutoRestoreOnEnd ? t.Accent : t.TextSecondary, 1.7f);
                g.DrawText(L10n.T("Auto.AutoRestore"), new UiRect(cx + 22f, optY, MathF.Max(40f, innerW - 64f), 28f),
                    t.TextPrimary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                UiPrimitives.DrawSwitch(g, t, hit, "edit.autorestore", new UiRect(cx + innerW - 36f, optY + 2f, 34f, 24f),
                    rule.AutoRestoreOnEnd, tooltip: L10n.T("Auto.AutoRestoreHint"));
                optY += 28f;
            }
            if (supportsCooldown)
            {
                optY += 8f;
                string cdLbl = L10n.T("Auto.Cooldown");
                float cdLabelW = MathF.Min(innerW * 0.45f, MathF.Max(leftLabelW, MeasureAutoTextWidth(cdLbl, 12f) + 10f));
                g.DrawText(cdLbl, new UiRect(cx, optY, cdLabelW - 4f, 30f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var cdRect = new UiRect(cx + cdLabelW, optY, 96f, 30f);
                string cdVal = Math.Clamp(rule.CooldownMs, 0, AutoRuleStore.MaxCooldownMs).ToString(CultureInfo.InvariantCulture);
                UiPrimitives.DrawTextBox(g, t, hit, "edit.cooldown", cdRect, cdVal, "0",
                    focused: actions.ActiveInlineEditTag == "edit.cooldown", fontSize: 12f);
                RegisterBtn("edit.cooldown", cdRect, _editorViewport, hit, () =>
                {
                    actions.StartInlineEdit("edit.cooldown", cdRect, cdVal, null, (txt, _) =>
                    {
                        if (int.TryParse(txt.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                            rule.CooldownMs = Math.Clamp(v, 0, AutoRuleStore.MaxCooldownMs);
                        actions.Invalidate();
                    }, maxLength: 6);
                }, UiCursorKind.IBeam, L10n.T("Auto.CooldownHint"));
                string delayUnit = L10n.T("Auto.DelayUnit");
                float unitW = MathF.Max(24f, MeasureAutoTextWidth(delayUnit, 11.5f) + 4f);
                g.DrawText(delayUnit, new UiRect(cdRect.Right + 6f, optY, unitW, 30f),
                    t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                float hintX = cdRect.Right + 6f + unitW + 8f;
                float hintW = cx + innerW - hintX;
                if (hintW >= 90f)
                {
                    g.DrawText(L10n.T("Auto.CooldownHint"), new UiRect(hintX, optY, hintW, 30f),
                        t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                }
            }
        }

        return cardRect.Bottom;
    }

    private float RenderConditionsCard(D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float w)
    {
        const float pad = 12f, headerH = 28f, rowH = 32f, rowGap = 8f;
        float innerW = MathF.Max(120f, w - pad * 2f);
        int count = _editingConditions.Count;
        float bodyH = count > 0 ? 10f + count * rowH + (count - 1) * rowGap : 0f;
        float cardH = pad * 2f + headerH + bodyH;
        var cardRect = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, cardRect, 12f);

        float cx = x + pad;
        float cy = y + pad;
        string addLbl = L10n.T("Auto.AddCondition");
        float addW = MathF.Min(innerW * 0.44f, MathF.Max(88f, MeasureAutoTextWidth(addLbl, 11.5f, 500) + 22f));
        var addRect = new UiRect(cx + innerW - addW, cy, addW, headerH);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "edit.cond.add", addRect, addLbl, fontSize: 11.5f, enabled: count < 16);
        if (count < 16)
        {
            RegisterBtn("edit.cond.add", addRect, _editorViewport, hit, () =>
            {
                _editingConditions.Add(new AutoRuleCondition { Kind = AutoRuleConditionKind.DeviceOnline });
                actions.Invalidate();
            });
        }

        g.DrawIcon(UiIcon.Filter, new UiRect(cx, cy + 6.5f, 15f, 15f), count > 0 ? t.Accent : t.TextSecondary, 1.7f);
        string title = count > 0
            ? $"{L10n.T("Auto.Conditions")} ({count})"
            : L10n.T("Auto.Conditions");
        float titleW = MeasureAutoTextWidth(title, 13f, 600) + 8f;
        g.DrawText(title, new UiRect(cx + 21f, cy, MathF.Min(titleW, MathF.Max(20f, addRect.X - cx - 26f)), headerH),
            t.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float hintX = cx + 21f + titleW + 6f;
        float hintW = addRect.X - hintX - 8f;
        if (hintW >= 90f)
        {
            g.DrawText(L10n.T("Auto.ConditionsHint"), new UiRect(hintX, cy, hintW, headerH),
                t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }

        if (count == 0) return cardRect.Bottom;

        cy += headerH + 10f;
        for (int i = 0; i < count; i++)
        {
            int idx = i;
            var cond = _editingConditions[i];
            const float delW = 28f, gap = 8f;
            float kindW = MathF.Min(138f, MathF.Max(92f, innerW * 0.28f));
            var kindRect = new UiRect(cx, cy, kindW, rowH);
            UiPrimitives.DrawComboBox(g, t, hit, $"edit.cond.kind.{idx}", kindRect, ConditionKindLabel(cond.Kind), fontSize: 11.5f);
            RegisterBtn($"edit.cond.kind.{idx}", kindRect, _editorViewport, hit, () => OpenConditionKindCombo(kindRect, cond));

            var delRect = new UiRect(cx + innerW - delW, cy + 2f, delW, 28f);
            UiPrimitives.DrawGhostIconButton(g, t, hit, $"edit.cond.del.{idx}", delRect, UiIcon.Close, 13f, tooltip: L10n.T("Auto.Delete"));
            RegisterBtn($"edit.cond.del.{idx}", delRect, _editorViewport, hit, () =>
            {
                if (idx >= 0 && idx < _editingConditions.Count) _editingConditions.RemoveAt(idx);
                actions.Invalidate();
            });

            float paramX = kindRect.Right + gap;
            float paramW = MathF.Max(60f, delRect.X - gap - paramX);
            if (cond.Kind == AutoRuleConditionKind.DeviceOnline)
            {
                var devRect = new UiRect(paramX, cy, paramW, rowH);
                string devLabel = string.IsNullOrWhiteSpace(cond.Target)
                    ? L10n.T("Auto.SelectDevice")
                    : ResolveConditionDeviceLabel(cond.Target);
                UiPrimitives.DrawComboBox(g, t, hit, $"edit.cond.dev.{idx}", devRect, devLabel, fontSize: 11.5f);
                RegisterBtn($"edit.cond.dev.{idx}", devRect, _editorViewport, hit, () => OpenConditionDeviceCombo(devRect, cond));
            }
            else if (cond.Kind == AutoRuleConditionKind.Plugin)
            {
                var box = new UiRect(paramX, cy, paramW, rowH);
#if SONICROUTE_PLUGINS
                var choices = PluginHost.Current?.Nodes("automation_condition")
                    .Select(p => new ComboChoice(p.Slot.Address(p.Node), p.Slot.Manifest.Title + " · " + p.Node.Label)).ToArray() ?? [];
#else
                ComboChoice[] choices = [];
#endif
                string tag = "edit.cond.plugin." + idx;
                string caption = choices.FirstOrDefault(c => c.Key == cond.Target).Label
                    ?? (string.IsNullOrWhiteSpace(cond.Target) ? L10n.T("Plugin.Pick") : cond.Target);
                UiPrimitives.DrawComboBox(g, t, hit, tag, box, caption, fontSize: 11.5f);
                RegisterBtn(tag, box, _editorViewport, hit, () =>
                {
                    if (choices.Length == 0) actions.ShowNotice(L10n.T("History.Reason.plugin_unavailable"));
                    else actions.ShowCombo(box, choices, cond.Target, c => { cond.Target = c.Key; actions.Invalidate(); });
                });
            }
            else if (cond.Kind == AutoRuleConditionKind.ProcessRunning)
            {
                var procRect = new UiRect(paramX, cy, paramW, rowH);
                UiPrimitives.DrawTextBox(g, t, hit, $"edit.cond.proc.{idx}", procRect, cond.Target,
                    L10n.T("Auto.ConditionProcHint"), focused: actions.ActiveInlineEditTag == $"edit.cond.proc.{idx}", fontSize: 11.5f);
                RegisterBtn($"edit.cond.proc.{idx}", procRect, _editorViewport, hit, () =>
                {
                    actions.StartInlineEdit($"edit.cond.proc.{idx}", procRect, cond.Target, null, (txt, _) =>
                    {
                        cond.Target = txt.Trim();
                        actions.Invalidate();
                    });
                }, UiCursorKind.IBeam);
            }
            else
            {
                float fieldW = MathF.Min(86f, (paramW - 22f) * 0.5f);
                var startRect = new UiRect(paramX, cy, fieldW, rowH);
                string startVal = string.IsNullOrWhiteSpace(cond.StartTime) ? "22:00" : cond.StartTime;
                UiPrimitives.DrawTextBox(g, t, hit, $"edit.cond.start.{idx}", startRect, startVal, "22:00",
                    focused: actions.ActiveInlineEditTag == $"edit.cond.start.{idx}", fontSize: 11.5f);
                RegisterBtn($"edit.cond.start.{idx}", startRect, _editorViewport, hit, () =>
                {
                    actions.StartInlineEdit($"edit.cond.start.{idx}", startRect, startVal, null, (txt, _) =>
                    {
                        cond.StartTime = txt.Trim();
                        actions.Invalidate();
                    }, maxLength: 5);
                }, UiCursorKind.IBeam);

                g.DrawText("–", new UiRect(startRect.Right + 2f, cy, 18f, rowH), t.TextSecondary, 12f, 500, UiTextAlign.Center, UiVertAlign.Center);

                var endRect = new UiRect(startRect.Right + 22f, cy, fieldW, rowH);
                string endVal = string.IsNullOrWhiteSpace(cond.EndTime) ? "07:00" : cond.EndTime;
                UiPrimitives.DrawTextBox(g, t, hit, $"edit.cond.end.{idx}", endRect, endVal, "07:00",
                    focused: actions.ActiveInlineEditTag == $"edit.cond.end.{idx}", fontSize: 11.5f);
                RegisterBtn($"edit.cond.end.{idx}", endRect, _editorViewport, hit, () =>
                {
                    actions.StartInlineEdit($"edit.cond.end.{idx}", endRect, endVal, null, (txt, _) =>
                    {
                        cond.EndTime = txt.Trim();
                        actions.Invalidate();
                    }, maxLength: 5);
                }, UiCursorKind.IBeam);
            }

            cy += rowH + rowGap;
        }
        return cardRect.Bottom;
    }

    private static string ConditionKindLabel(AutoRuleConditionKind kind) => kind switch
    {
        AutoRuleConditionKind.DeviceOnline => L10n.T("Auto.ConditionDevice"),
        AutoRuleConditionKind.ProcessRunning => L10n.T("Auto.ConditionProcess"),
        AutoRuleConditionKind.TimeWindow => L10n.T("Auto.ConditionTime"),
        AutoRuleConditionKind.Plugin => L10n.T("Plugin.Condition"),
        _ => L10n.T("Auto.ConditionDevice")
    };

    private string ResolveConditionDeviceLabel(string target)
    {
        var all = _outputs.Concat(_inputs);
        foreach (var d in all)
        {
            if (string.Equals(d.Id, target, StringComparison.OrdinalIgnoreCase))
                return actions.Config.DeviceNames.TryGetValue(d.Id, out var custom) && !string.IsNullOrWhiteSpace(custom) ? custom : d.Name;
        }
        return target;
    }

    private void OpenConditionKindCombo(UiRect anchor, AutoRuleCondition cond)
    {
        var choices = new List<ComboChoice>
        {
            new ComboChoice("0", L10n.T("Auto.ConditionDevice")),
            new ComboChoice("1", L10n.T("Auto.ConditionProcess")),
            new ComboChoice("2", L10n.T("Auto.ConditionTime")),
        };
#if SONICROUTE_PLUGINS
        if (PluginHost.Current?.Nodes("automation_condition").Any() == true || cond.Kind == AutoRuleConditionKind.Plugin)
            choices.Add(new ComboChoice("3", L10n.T("Plugin.Condition")));
#else
        if (cond.Kind == AutoRuleConditionKind.Plugin)
            choices.Add(new ComboChoice("3", L10n.T("Plugin.Condition")));
#endif
        actions.ShowCombo(anchor, choices, ((int)cond.Kind).ToString(CultureInfo.InvariantCulture), p =>
        {
            if (int.TryParse(p.Key, out int val))
            {
                var nextKind = (AutoRuleConditionKind)val;
                if (cond.Kind != nextKind)
                {
                    cond.Kind = nextKind;
                    cond.Target = "";
                }
                if (cond.Kind == AutoRuleConditionKind.TimeWindow)
                {
                    if (string.IsNullOrWhiteSpace(cond.StartTime)) cond.StartTime = "22:00";
                    if (string.IsNullOrWhiteSpace(cond.EndTime)) cond.EndTime = "07:00";
                }
                actions.Invalidate();
            }
        });
    }

    private void OpenConditionDeviceCombo(UiRect anchor, AutoRuleCondition cond)
    {
        var choices = new List<ComboChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _outputs.Concat(_inputs))
        {
            if (!seen.Add(d.Id)) continue;
            string name = actions.Config.DeviceNames.TryGetValue(d.Id, out var custom) && !string.IsNullOrWhiteSpace(custom) ? custom : d.Name;
            choices.Add(new ComboChoice(d.Id, name));
        }
        actions.ShowCombo(anchor, choices, cond.Target, p =>
        {
            cond.Target = p.Key;
            actions.Invalidate();
        });
    }

    private float RenderStepCard(D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float w, int index, AutoRuleStep step)
    {
        const float padL = 14f, padR = 12f, padV = 10f, headerH = 30f;
        float contentW = MathF.Max(120f, w - padL - padR);
        bool optOpen = _expandedStepOptions.Contains(step);
        float paramsH = MeasureStepParamsHeight(step, contentW);
        float optionsH = optOpen ? MeasureStepOptionsHeight(contentW) : 0f;
        float bodyGap = paramsH > 0f ? 10f : 0f;
        float cardH = padV + headerH + bodyGap + paramsH + optionsH + padV;
        var cardRect = new UiRect(x, y, w, cardH);
        _stepOrder.AddRow(index, cardRect, _editorScroll.Offset);

        bool isDragged = _stepOrder.IsSource(index);
        UiColor catColor = StepAccentColor(t.IsDark, step.Action);

        // Single-surface frosted glass card (no heavy opaque double-nested boxes!)
        UiPrimitives.DrawCard(g, t, cardRect, 10f, highlightBorder: isDragged);
        // Crisp 3px left semantic category strip
        g.FillRoundedRect(new UiRect(x + 1.5f, y + 6f, 3f, MathF.Max(8f, cardH - 12f)), 1.5f, catColor);
        _stepOrder.DrawInsertionLine(g, t, index, cardRect, gap: 4f);

        // Top bar: Grip + tinted #index badge + adaptive Action Combo + Options pill + Copy + optional Delete (flush right!)
        float ty = y + padV;
        float lx = x + padL;
        var gripRect = new UiRect(lx - 2f, ty + 1f, 20f, 28f);
        UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.grip.{index}", gripRect, UiIcon.Grip, 13f, tooltip: L10n.T("Auto.DragOrder"));

        string idxStr = $"#{index + 1}";
        float idxW = MathF.Max(34f, MeasureAutoTextWidth(idxStr, 11f, 600) + 16f);
        var idxBadgeRect = new UiRect(gripRect.Right + 2f, ty + 4f, idxW, 22f);
        UiPrimitives.DrawBadge(g, t, idxBadgeRect, idxStr,
            catColor.WithAlphaFraction(t.IsDark ? 0.16f : 0.12f), catColor, catColor.WithAlphaFraction(0.38f), 11f);

        float rx = cardRect.Right - padR;
        if (_editingSteps.Count > 1)
        {
            var delRect = new UiRect(rx - 28f, ty + 1f, 28f, 28f);
            UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.del.{index}", delRect, UiIcon.Delete, 14f, iconColor: t.Fail, tooltip: L10n.T("Auto.Delete"));
            RegisterBtn($"step.del.{index}", delRect, _editorViewport, hit, () =>
            {
                if (_editingSteps.Count > 1)
                {
                    _expandedStepOptions.Remove(step);
                    _editingSteps.RemoveAt(index);
                    _switches.Clear();
                    actions.Invalidate();
                }
            }, tooltip: L10n.T("Auto.Delete"));
            rx = delRect.X - 2f;
        }

        var copyRect = new UiRect(rx - 28f, ty + 1f, 28f, 28f);
        UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.cp.{index}", copyRect, UiIcon.Copy, 14f, tooltip: L10n.T("Auto.Copy"));
        RegisterBtn($"step.cp.{index}", copyRect, _editorViewport, hit,
            () => { _editingSteps.Insert(index + 1, step.Clone()); _switches.Clear(); actions.Invalidate(); }, tooltip: L10n.T("Auto.Copy"));
        rx = copyRect.X - 6f;

        // Progressive Step Options chip (shows configured delay / stop-on-failure summary, or subtle "Options" when default)
        bool hasNonDefaultOpt = step.DelayMs > 0 || step.StopOnFailure;
        string optSummary = BuildStepOptionsSummary(step);
        bool iconOnlyOpt = contentW < 360f && !hasNonDefaultOpt;
        float optW = iconOnlyOpt
            ? 28f
            : MathF.Min(contentW * 0.34f, MathF.Max(68f, MeasureAutoTextWidth(optSummary, 11.5f, 500) + 46f));
        var optRect = new UiRect(rx - optW, ty + 2f, optW, 26f);
        if (iconOnlyOpt)
        {
            UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.opt.{index}", optRect, UiIcon.Options, 13.5f,
                active: optOpen || hasNonDefaultOpt, tooltip: L10n.T("Auto.StepOptionsTooltip"));
        }
        else
        {
            UiPrimitives.DrawSecondaryButton(g, t, hit, $"step.opt.{index}", optRect, optSummary,
                fontSize: 11.5f, icon: UiIcon.Options, active: optOpen || hasNonDefaultOpt, tooltip: L10n.T("Auto.StepOptionsTooltip"));
        }
        RegisterBtn($"step.opt.{index}", optRect, _editorViewport, hit, () =>
        {
            if (!_expandedStepOptions.Add(step)) _expandedStepOptions.Remove(step);
            actions.Invalidate();
        }, tooltip: L10n.T("Auto.StepOptionsTooltip"));
        rx = optRect.X - 8f;

        float comboX = idxBadgeRect.Right + 8f;
        float comboW = MathF.Max(110f, rx - comboX);
        var actionComboRect = new UiRect(comboX, ty, comboW, headerH);
        UiPrimitives.DrawComboBox(g, t, hit, $"step.act.{index}", actionComboRect, L10n.T(AutoActionKey(step.Action)), fontSize: 12f);
        RegisterBtn($"step.act.{index}", actionComboRect, _editorViewport, hit, () => OpenActionCombo(actionComboRect, step));

        float curY = ty + headerH;
        if (paramsH > 0f)
        {
            curY += bodyGap;
            RenderStepParams(g, t, hit, new UiRect(lx, curY, contentW, paramsH), index, step);
            curY += paramsH;
        }
        if (optOpen)
        {
            RenderStepOptionsRow(g, t, hit, lx, curY, contentW, index, step);
        }

        return y + cardH;
    }

    private static string BuildStepOptionsSummary(AutoRuleStep step)
    {
        bool hasDelay = step.DelayMs > 0;
        bool hasStop = step.StopOnFailure;
        if (hasDelay && hasStop) return $"{step.DelayMs}{L10n.T("Auto.DelayUnit")} · {L10n.T("Auto.StopOnFailureShort")}";
        if (hasDelay) return $"{step.DelayMs}{L10n.T("Auto.DelayUnit")}";
        if (hasStop) return L10n.T("Auto.StopOnFailureShort");
        return L10n.T("Auto.StepAdvanced");
    }

    private static bool IsStepOptionsInline(float contentW, out float delayLblW, out float unitW, out float stopNeed)
    {
        delayLblW = MeasureAutoTextWidth(L10n.T("Auto.Delay"), 12f) + 8f;
        string unitText = L10n.T("Auto.DelayUnit") + " (" + L10n.T("Auto.DelayRange") + ")";
        unitW = MeasureAutoTextWidth(unitText, 11f) + 8f;
        stopNeed = MeasureAutoTextWidth(L10n.T("Auto.StopOnFailure"), 11.5f) + 46f;
        return delayLblW + 74f + 6f + unitW + 8f + stopNeed <= contentW;
    }

    private static float MeasureStepOptionsHeight(float contentW) =>
        16f + (IsStepOptionsInline(contentW, out _, out _, out _) ? 30f : 30f + 6f + 22f);

    private float ComputeStepLabelColumnWidth(AutoRuleStep step, float w)
    {
        float maxW = 70f;
        void Check(string key) => maxW = MathF.Max(maxW, MeasureAutoTextWidth(L10n.T(key), 12f) + 8f);
        if (AutoRuleActions.NeedsApp(step.Action))
            Check(actions.Config.AudioGroups.Length == 0 || !AutoRuleActions.CanTargetGroup(step.Action) ? "Auto.TargetApp" : "Group.Target");
        if (AutoRuleActions.NeedsDevice(step.Action)) Check("Auto.TargetDevice");
        if (AutoRuleActions.SetsVolume(step.Action) || AutoRuleActions.AdjustsVolume(step.Action)) Check("Auto.Volume");
        if (AutoRuleActions.SetsMute(step.Action)) Check("Auto.MuteState");
        if (step.Action == AutoRuleAction.ShowOsd) { Check("Auto.OsdTitle"); Check("Auto.OsdText"); }
        if (step.Action == AutoRuleAction.ExecuteRule) Check("Auto.TargetRule");
        if (step.Action == AutoRuleAction.LaunchProgram) Check("Auto.LaunchMode");
        return MathF.Min(w * 0.34f, MathF.Max(76f, maxW));
    }

    private static bool IsShowOsdInline(float w, out float titleLblW, out float textLblW)
    {
        titleLblW = MathF.Min(w * 0.22f, MeasureAutoTextWidth(L10n.T("Auto.OsdTitle"), 12f) + 8f);
        textLblW = MathF.Min(w * 0.22f, MeasureAutoTextWidth(L10n.T("Auto.OsdText"), 12f) + 8f);
        return w >= titleLblW + textLblW + 190f;
    }

    private bool IsLaunchTopInline(AutoRuleStep step, float w, float lw, out float lmTotalW, out float addFileW)
    {
        ReadOnlySpan<UiTextSegment> lmSegs = [new("a", L10n.T("Auto.LaunchModeAll")), new("b", L10n.T("Auto.LaunchModeRandom"))];
        Span<float> lmW = stackalloc float[2];
        lmTotalW = UiSegmentedSwitch.MeasureTextSegments(lmSegs, lmW, 11.5f, 14f, 64f);
        addFileW = MathF.Min(w * 0.44f, MathF.Max(104f, MeasureAutoTextWidth(L10n.T("Auto.AddFile"), 11.5f) + 22f));
        return lw + lmTotalW + 8f + addFileW <= w;
    }

    private float MeasureStepParamsHeight(AutoRuleStep step, float contentW)
    {
        float h = 0f;
        void AddBlock(float blockH) => h = h > 0f ? h + 8f + blockH : blockH;
        float lw = ComputeStepLabelColumnWidth(step, contentW);

        bool needsApp = AutoRuleActions.NeedsApp(step.Action);
        bool needsDev = AutoRuleActions.NeedsDevice(step.Action);
        if (needsApp && needsDev)
            AddBlock(contentW >= 480f ? 54f : 72f);
        else if (needsApp || needsDev)
            AddBlock(32f);

        if (AutoRuleActions.SetsVolume(step.Action) || AutoRuleActions.AdjustsVolume(step.Action))
            AddBlock(28f);
        if (AutoRuleActions.SetsMute(step.Action))
            AddBlock(28f);
        if (step.Action == AutoRuleAction.ShowOsd)
            AddBlock(IsShowOsdInline(contentW, out _, out _) ? 32f : 72f);
        if (step.Action is AutoRuleAction.ExecuteRule or AutoRuleAction.Plugin)
            AddBlock(32f);
        if (step.Action == AutoRuleAction.LaunchProgram)
        {
            float topH = IsLaunchTopInline(step, contentW, lw, out _, out _) ? 30f : 64f;
            AddBlock(topH + step.LaunchItems.Count * 36f);
        }
        else if (step.Action == AutoRuleAction.RunPowerShell)
        {
            AddBlock(28f + step.ProgramPaths.Count * 36f);
        }
        return h;
    }

    private void RenderStepParams(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect area, int index, AutoRuleStep step)
    {
        float x = area.X;
        float y = area.Y;
        float w = area.Width;
        float lw = ComputeStepLabelColumnWidth(step, w);
        float ix = x + lw;
        float iw = MathF.Max(100f, w - lw);

        bool needsApp = AutoRuleActions.NeedsApp(step.Action);
        bool needsDev = AutoRuleActions.NeedsDevice(step.Action);
        string appLabel = L10n.T(actions.Config.AudioGroups.Length == 0 || !AutoRuleActions.CanTargetGroup(step.Action) ? "Auto.TargetApp" : "Group.Target");

        if (needsApp && needsDev && w >= 480f)
        {
            float colW = (w - 10f) * 0.5f;
            g.DrawText(appLabel, new UiRect(x, y, colW, 18f), t.TextSecondary, 11.5f);
            g.DrawText(L10n.T("Auto.TargetDevice"), new UiRect(x + colW + 10f, y, colW, 18f), t.TextSecondary, 11.5f);
            float py = y + 22f;

            var pickRect = new UiRect(x, py, colW, 32f);
            DrawAppPicker(g, t, hit, $"step.{index}.apppick", pickRect, step.TargetApp, fontSize: 12f);
            RegisterBtn($"step.{index}.apppick", pickRect, _editorViewport, hit, () =>
                OpenAppPickerCombo(pickRect, step.TargetApp, proc =>
                {
                    step.TargetApp = proc;
                    if (!actions.Host.Audio.Groups.ValidOutputTarget(step)) step.TargetDeviceId = "";
                    actions.Invalidate();
                }, targetAction: step.Action));

            var devRect = new UiRect(x + colW + 10f, py, colW, 32f);
            string devLabel = ResolveDeviceLabel(step);
            UiPrimitives.DrawComboBox(g, t, hit, $"step.{index}.dev", devRect, devLabel, fontSize: 12f,
                appIcon: ComboAppIcon.ForGroup(actions.Host.Audio.Groups.CustomIcon(step.TargetDeviceId)),
                onAppIconLoaded: OnAppPickerIconLoaded);
            RegisterBtn($"step.{index}.dev", devRect, _editorViewport, hit, () => OpenStepDeviceCombo(devRect, step));
            y += 62f;
        }
        else
        {
            if (needsApp)
            {
                g.DrawText(appLabel, new UiRect(x, y, lw - 6f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var pickRect = new UiRect(ix, y, iw, 32f);
                DrawAppPicker(g, t, hit, $"step.{index}.apppick", pickRect, step.TargetApp, fontSize: 12f);
                RegisterBtn($"step.{index}.apppick", pickRect, _editorViewport, hit, () =>
                    OpenAppPickerCombo(pickRect, step.TargetApp, proc =>
                    {
                        step.TargetApp = proc;
                        if (!actions.Host.Audio.Groups.ValidOutputTarget(step)) step.TargetDeviceId = "";
                        actions.Invalidate();
                    }, targetAction: step.Action));
                y += 40f;
            }

            if (needsDev)
            {
                g.DrawText(L10n.T("Auto.TargetDevice"), new UiRect(x, y, lw - 6f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var devRect = new UiRect(ix, y, iw, 32f);
                string devLabel = ResolveDeviceLabel(step);
                UiPrimitives.DrawComboBox(g, t, hit, $"step.{index}.dev", devRect, devLabel, fontSize: 12f,
                    appIcon: ComboAppIcon.ForGroup(actions.Host.Audio.Groups.CustomIcon(step.TargetDeviceId)),
                    onAppIconLoaded: OnAppPickerIconLoaded);
                RegisterBtn($"step.{index}.dev", devRect, _editorViewport, hit, () => OpenStepDeviceCombo(devRect, step));
                y += 40f;
            }
        }

        bool isRel = AutoRuleActions.AdjustsVolume(step.Action);
        if (isRel || AutoRuleActions.SetsVolume(step.Action))
        {
            g.DrawText(L10n.T("Auto.Volume"), new UiRect(x, y, lw - 6f, 28f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            int val = isRel ? Math.Clamp(step.VolumeDelta, -100, 100) : Math.Clamp(step.Volume, 0, 100);
            float val01 = isRel ? (val + 100) / 200f : val / 100f;
            var slRect = new UiRect(ix, y + 2f, MathF.Max(80f, iw - 56f), 24f);
            _stepVolSliders[index] = slRect;
            UiPrimitives.DrawVolumeSlider(g, t, hit, $"step.{index}.vol", slRect, val01, 0f, false, false);
            if (slRect.Bottom > _editorViewport.Y && slRect.Y < _editorViewport.Bottom)
            {
                var clipped = UiHitMap.Intersect(slRect, _editorViewport);
                if (!clipped.IsEmpty) hit.Add($"step.{index}.vol", clipped, UiCursorKind.Hand);
            }

            string valStr = isRel ? $"{(val > 0 ? "+" : "")}{val}%" : $"{val}%";
            g.DrawText(valStr, new UiRect(slRect.Right + 6f, y, 50f, 28f), t.TextPrimary, 12.5f, 600, UiTextAlign.Trailing, UiVertAlign.Center);
            y += 36f;
        }

        if (AutoRuleActions.SetsMute(step.Action))
        {
            g.DrawText(L10n.T("Auto.MuteState"), new UiRect(x, y, lw - 6f, 28f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            string idOn = $"step.{index}.mute.1", idOff = $"step.{index}.mute.0";
            ReadOnlySpan<UiTextSegment> muteSegs = [new(idOn, L10n.T("Auto.MuteOn")), new(idOff, L10n.T("Auto.MuteOff"))];
            Span<float> muteW = stackalloc float[2];
            float totalW = MathF.Min(iw, UiSegmentedSwitch.MeasureTextSegments(muteSegs, muteW, 11.5f, 18f, 56f));
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, new UiRect(ix, y, totalW, 28f), muteSegs, muteW, step.Muted ? 0 : 1, enabled: true, fontSize: 11.5f, motion: _switches);
            _clicks[idOn] = () => { step.Muted = true; actions.Invalidate(); };
            _clicks[idOff] = () => { step.Muted = false; actions.Invalidate(); };
            y += 36f;
        }

        if (step.Action == AutoRuleAction.ShowOsd)
        {
            if (IsShowOsdInline(w, out float titleLblW, out float textLblW))
            {
                float halfW = (w - titleLblW - textLblW - 14f) * 0.5f;
                g.DrawText(L10n.T("Auto.OsdTitle"), new UiRect(x, y, titleLblW - 4f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var tRect = new UiRect(x + titleLblW, y, MathF.Max(60f, halfW), 32f);
                string tTag = $"step.{index}.osdt";
                UiPrimitives.DrawTextBox(g, t, hit, tTag, tRect, step.OsdTitle, L10n.T("Auto.OsdDefaultTitle"), focused: actions.ActiveInlineEditTag == tTag, fontSize: 12f);
                RegisterBtn(tTag, tRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(tTag, tRect, step.OsdTitle, null, (s, _) => { step.OsdTitle = s; actions.Invalidate(); }), UiCursorKind.IBeam);

                float rx = tRect.Right + 10f;
                g.DrawText(L10n.T("Auto.OsdText"), new UiRect(rx, y, textLblW - 4f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var xRect = new UiRect(rx + textLblW, y, MathF.Max(60f, x + w - (rx + textLblW)), 32f);
                string xTag = $"step.{index}.osdx";
                UiPrimitives.DrawTextBox(g, t, hit, xTag, xRect, step.OsdText, "", focused: actions.ActiveInlineEditTag == xTag, fontSize: 12f);
                RegisterBtn(xTag, xRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(xTag, xRect, step.OsdText, null, (s, _) => { step.OsdText = s; actions.Invalidate(); }), UiCursorKind.IBeam);
                y += 40f;
            }
            else
            {
                g.DrawText(L10n.T("Auto.OsdTitle"), new UiRect(x, y, lw - 6f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var tRect = new UiRect(ix, y, iw, 32f);
                string tTag = $"step.{index}.osdt";
                UiPrimitives.DrawTextBox(g, t, hit, tTag, tRect, step.OsdTitle, L10n.T("Auto.OsdDefaultTitle"), focused: actions.ActiveInlineEditTag == tTag, fontSize: 12f);
                RegisterBtn(tTag, tRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(tTag, tRect, step.OsdTitle, null, (s, _) => { step.OsdTitle = s; actions.Invalidate(); }), UiCursorKind.IBeam);
                y += 40f;

                g.DrawText(L10n.T("Auto.OsdText"), new UiRect(x, y, lw - 6f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                var xRect = new UiRect(ix, y, iw, 32f);
                string xTag = $"step.{index}.osdx";
                UiPrimitives.DrawTextBox(g, t, hit, xTag, xRect, step.OsdText, "", focused: actions.ActiveInlineEditTag == xTag, fontSize: 12f);
                RegisterBtn(xTag, xRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(xTag, xRect, step.OsdText, null, (s, _) => { step.OsdText = s; actions.Invalidate(); }), UiCursorKind.IBeam);
                y += 40f;
            }
        }

#if SONICROUTE_PLUGINS
        if (step.Action == AutoRuleAction.Plugin)
            PluginPicker(g, t, hit, $"step.plugin.{index}", new UiRect(x, y, w, 32f), false,
                PluginHost.Option(step.TargetApp, step.TargetDeviceId), key =>
                {
                    int split = key.IndexOf(':', 7);
                    step.TargetApp = split < 0 ? key : key[..split];
                    step.TargetDeviceId = split < 0 ? "" : key[(split + 1)..];
                }, step);
#else
        if (step.Action == AutoRuleAction.Plugin)
            g.DrawText(string.IsNullOrWhiteSpace(step.TargetApp) ? L10n.T("History.Reason.plugin_unavailable") : step.TargetApp,
                new UiRect(x, y, w, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
#endif
        if (step.Action == AutoRuleAction.ExecuteRule)
        {
            g.DrawText(L10n.T("Auto.TargetRule"), new UiRect(x, y, lw - 6f, 32f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var trRect = new UiRect(ix, y, iw, 32f);
            var target = _rules.FirstOrDefault(r => r.Id == step.TargetRuleId);
            UiPrimitives.DrawComboBox(g, t, hit, $"step.{index}.trule", trRect, target?.Name ?? L10n.T("Auto.MissingRule"), fontSize: 12f);
            RegisterBtn($"step.{index}.trule", trRect, _editorViewport, hit, () =>
            {
                var choices = _rules.Where(r => r.Id != _editingRule?.Id).Select(r => new ComboChoice(r.Id, r.Name)).ToList();
                actions.ShowCombo(trRect, choices, step.TargetRuleId, p => { step.TargetRuleId = p.Key; actions.Invalidate(); });
            });
            y += 40f;
        }

        if (step.Action == AutoRuleAction.LaunchProgram)
        {
            string idAll = $"step.{index}.lm.0", idRand = $"step.{index}.lm.1";
            ReadOnlySpan<UiTextSegment> lmSegs = [new(idAll, L10n.T("Auto.LaunchModeAll")), new(idRand, L10n.T("Auto.LaunchModeRandom"))];
            Span<float> lmW = stackalloc float[2];
            UiSegmentedSwitch.MeasureTextSegments(lmSegs, lmW, 11.5f, 14f, 64f);
            string addFileLabel = L10n.T("Auto.AddFile");
            bool topInline = IsLaunchTopInline(step, w, lw, out float lmTotalW, out float addFileW);

            g.DrawText(L10n.T("Auto.LaunchMode"), new UiRect(x, y, lw - 6f, 28f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            float lmDrawW = MathF.Min(lmTotalW, topInline ? MathF.Max(80f, w - lw - addFileW - 8f) : iw);
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, new UiRect(ix, y, lmDrawW, 28f), lmSegs, lmW, step.LaunchMode == 1 ? 1 : 0, enabled: true, fontSize: 11.5f, motion: _switches);
            _clicks[idAll] = () => { step.LaunchMode = 0; actions.Invalidate(); };
            _clicks[idRand] = () => { step.LaunchMode = 1; actions.Invalidate(); };

            var addFileRect = topInline
                ? new UiRect(x + w - addFileW, y, addFileW, 28f)
                : new UiRect(x, y + 34f, MathF.Min(w, MathF.Max(104f, MeasureAutoTextWidth(addFileLabel, 11.5f) + 22f)), 28f);
            string addTag = $"step.{index}.liadd";
            _fileDropTargets[addTag] = (step, step.Action);
            UiPrimitives.DrawSecondaryButton(g, t, hit, addTag, addFileRect, addFileLabel, fontSize: 11.5f);
            RegisterBtn(addTag, addFileRect, _editorViewport, hit, () =>
            {
                var files = NativeDialogs.OpenMultiple(actions.OwnerWindow.Handle,
                    L10n.T("Auto.FileFilterAll") + " (*.*)|*.*|" + L10n.T("Auto.FileFilterExe") + " (*.exe)|*.exe", L10n.T("Auto.AddFileTitle"));
                AppendStepFiles(step, files);
                actions.Invalidate();
            });
            y += topInline ? 36f : 70f;

            for (int li = 0; li < step.LaunchItems.Count; li++)
            {
                int itemIdx = li;
                var item = step.LaunchItems[li];
                float choiceW = MathF.Min(185f, w * 0.36f);
                var pathRect = new UiRect(x, y, MathF.Max(60f, w - choiceW - 70f), 30f);
                string pTag = $"step.{index}.li.{li}";
                _fileDropTargets[pTag] = (step, step.Action);
                UiPrimitives.DrawTextBox(g, t, hit, pTag, pathRect, item.Path, "C:\\...", focused: actions.ActiveInlineEditTag == pTag, fontSize: 11.5f);
                RegisterBtn(pTag, pathRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(pTag, pathRect, item.Path, null, (s, _) => { item.Path = s.Trim(); actions.Invalidate(); }, acceptFileDrop: true), UiCursorKind.IBeam);

                var brRect = new UiRect(pathRect.Right + 4f, y, 28f, 30f);
                string browseTip = L10n.T("Auto.AddFileTitle");
                UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.{index}.libr.{li}", brRect, UiIcon.File, 13f, tooltip: browseTip);
                RegisterBtn($"step.{index}.libr.{li}", brRect, _editorViewport, hit, () =>
                {
                    if (NativeDialogs.Open(actions.OwnerWindow.Handle, L10n.T("Auto.FileFilterAll") + " (*.*)|*.*|" + L10n.T("Auto.FileFilterExe") + " (*.exe)|*.exe") is { } f)
                    {
                        item.Path = f;
                        actions.Invalidate();
                    }
                }, tooltip: browseTip);

                string openId = $"step.{index}.openwith.{li}";
                var openRect = new UiRect(brRect.Right + 4f, y, choiceW, 30f);
                string label = item.OpenWith.Length == 0 ? L10n.T("Auto.OpenWithDefault")
                    : string.IsNullOrWhiteSpace(item.OpenWithName) ? Path.GetFileNameWithoutExtension(item.OpenWith) : item.OpenWithName;
                UiPrimitives.DrawComboBox(g, t, hit, openId, openRect, label, fontSize: 12f,
                    appIcon: item.OpenWith.Length == 0 ? null : ComboAppIcon.ForExecutable(item.OpenWith),
                    onAppIconLoaded: OnAppPickerIconLoaded);
                RegisterBtn(openId, openRect, _editorViewport, hit, () => OpenWithMenu(item, openRect),
                    tooltip: string.IsNullOrEmpty(item.OpenWith) ? L10n.T("Auto.OpenWith") : item.OpenWith);
                var rmRect = new UiRect(openRect.Right + 2f, y, 28f, 30f);
                string deleteTip = L10n.T("Auto.Delete");
                UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.{index}.lirm.{li}", rmRect, UiIcon.Close, 13f, iconColor: t.Fail, tooltip: deleteTip);
                RegisterBtn($"step.{index}.lirm.{li}", rmRect, _editorViewport, hit,
                    () => { step.LaunchItems.RemoveAt(itemIdx); step.ProgramPaths.Clear(); actions.Invalidate(); }, tooltip: deleteTip);
                y += 36f;
            }
        }
        else if (step.Action == AutoRuleAction.RunPowerShell)
        {
            string addPathLabel = L10n.T("Auto.AddPath");
            float addPathW = MathF.Min(w * 0.42f, MathF.Max(92f, MeasureAutoTextWidth(addPathLabel, 11.5f) + 22f));
            g.DrawText(L10n.T("Auto.Script"), new UiRect(x, y, MathF.Max(40f, w - addPathW - 8f), 28f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var addPathRect = new UiRect(x + w - addPathW, y, addPathW, 28f);
            string addTag = $"step.{index}.psadd";
            _fileDropTargets[addTag] = (step, step.Action);
            UiPrimitives.DrawSecondaryButton(g, t, hit, addTag, addPathRect, addPathLabel, fontSize: 11.5f);
            RegisterBtn(addTag, addPathRect, _editorViewport, hit, () => { step.ProgramPaths.Add(""); actions.Invalidate(); });
            y += 34f;

            for (int pi = 0; pi < step.ProgramPaths.Count; pi++)
            {
                int pathIdx = pi;
                var pRect = new UiRect(x, y, MathF.Max(80f, w - 34f), 30f);
                string psTag = $"step.{index}.ps.{pi}";
                _fileDropTargets[psTag] = (step, step.Action);
                UiPrimitives.DrawTextBox(g, t, hit, psTag, pRect, step.ProgramPaths[pi], "script.ps1 / command", focused: actions.ActiveInlineEditTag == psTag, mono: true, fontSize: 11.5f);
                RegisterBtn(psTag, pRect, _editorViewport, hit, () =>
                    actions.StartInlineEdit(psTag, pRect, step.ProgramPaths[pathIdx], null, (s, _) => { step.ProgramPaths[pathIdx] = s; actions.Invalidate(); }, mono: true, acceptFileDrop: true), UiCursorKind.IBeam);

                var rmRect = new UiRect(pRect.Right + 4f, y, 28f, 30f);
                string deleteTip = L10n.T("Auto.Delete");
                UiPrimitives.DrawGhostIconButton(g, t, hit, $"step.{index}.psrm.{pi}", rmRect, UiIcon.Close, 13f, iconColor: t.Fail, tooltip: deleteTip);
                RegisterBtn($"step.{index}.psrm.{pi}", rmRect, _editorViewport, hit,
                    () => { step.ProgramPaths.RemoveAt(pathIdx); actions.Invalidate(); }, tooltip: deleteTip);
                y += 36f;
            }
        }
    }

    private void RenderStepOptionsRow(D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float w, int index, AutoRuleStep step)
    {
        float divY = y + 8f;
        g.DrawLine(x, divY, x + w, divY, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
        float ry = divY + 8f;

        bool inlineStop = IsStepOptionsInline(w, out float delayLblW, out float unitW, out float stopNeed);
        string delayLabel = L10n.T("Auto.Delay");
        g.DrawText(delayLabel, new UiRect(x, ry, delayLblW, 30f), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        var delayRect = new UiRect(x + delayLblW, ry, 74f, 30f);
        string delayTag = $"step.{index}.delay";
        UiPrimitives.DrawTextBox(g, t, hit, delayTag, delayRect, step.DelayMs.ToString(CultureInfo.InvariantCulture), "0", focused: actions.ActiveInlineEditTag == delayTag, fontSize: 12f);
        RegisterBtn(delayTag, delayRect, _editorViewport, hit, () =>
        {
            void UpdateDelay(string text)
            {
                text = text.Trim();
                if (text.Length == 0) return;
                bool valid = int.TryParse(text, out int value);
                step.DelayMs = Math.Clamp(valid ? value : step.DelayMs, 0, 60000);
                if (!valid || value != step.DelayMs || text.Length > 5)
                    actions.SetInlineEditText(delayTag, step.DelayMs.ToString(CultureInfo.InvariantCulture));
            }
            actions.StartInlineEdit(delayTag, delayRect, step.DelayMs.ToString(CultureInfo.InvariantCulture),
                UpdateDelay, (text, _) => UpdateDelay(text));
        }, UiCursorKind.IBeam);

        string unitText = L10n.T("Auto.DelayUnit") + " (" + L10n.T("Auto.DelayRange") + ")";
        g.DrawText(unitText, new UiRect(delayRect.Right + 6f, ry, unitW, 30f), t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);

        string stopLabel = L10n.T("Auto.StopOnFailure");
        if (inlineStop)
        {
            float availStopW = MathF.Max(120f, (x + w) - (delayRect.Right + 6f + unitW + 8f));
            float stopW = MathF.Min(availStopW, stopNeed);
            var stopRect = new UiRect(x + w - stopW, ry + 3f, stopW, 24f);
            UiPrimitives.DrawCheckBox(g, t, hit, $"step.{index}.stop", stopRect, step.StopOnFailure, stopLabel, 11.5f);
            RegisterBtn($"step.{index}.stop", stopRect, _editorViewport, hit, () => { step.StopOnFailure = !step.StopOnFailure; actions.Invalidate(); });
        }
        else
        {
            var stopRect = new UiRect(x, ry + 36f, w, 22f);
            UiPrimitives.DrawCheckBox(g, t, hit, $"step.{index}.stop", stopRect, step.StopOnFailure, stopLabel, 11.5f);
            RegisterBtn($"step.{index}.stop", stopRect, _editorViewport, hit, () => { step.StopOnFailure = !step.StopOnFailure; actions.Invalidate(); });
        }
    }

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (_editingRule == null || targetId == null || !_fileDropTargets.TryGetValue(targetId, out var target)
            || target.Step.Action != target.Action || !_editingSteps.Contains(target.Step)) return;
        actions.CloseInlineEdit(commit: true);
        AppendStepFiles(target.Step, paths);
    }

    private static void AppendStepFiles(AutoRuleStep step, string[] paths)
    {
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (step.Action == AutoRuleAction.LaunchProgram)
            {
                if (!step.LaunchItems.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
                    step.LaunchItems.Add(new AutoLaunchItem { Path = path });
            }
            else if (step.Action == AutoRuleAction.RunPowerShell && !step.ProgramPaths.Contains(path))
                step.ProgramPaths.Add(path);
        }
    }

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        if (_listScroll.DragMove(y) || _editorScroll.DragMove(y))
            return true;

        if (_draggingVolStepIndex >= 0)
        {
            if (!leftDown) { _draggingVolStepIndex = -1; return true; }
            if ((uint)_draggingVolStepIndex < (uint)_editingSteps.Count)
            {
                UpdateStepVolumeFromX(_editingSteps[_draggingVolStepIndex], _draggingVolSliderRect, x);
                return true;
            }
        }

        if (_dragRuleId != null)
        {
            if (!leftDown) { CommitOrCancelRuleDrag(commit: _ruleDragging); return true; }
            _ruleDragPointerY = y;
            if (!_ruleDragging && MathF.Abs(y - _ruleDragStartY) >= 6f)
                _ruleDragging = true;
            if (_ruleDragging) UpdateRuleDropTarget();
            return true;
        }

        if (_stepOrder.Pressed)
        {
            if (leftDown) return _stepOrder.Move(y, _editorScroll, _editorViewport);
            CommitOrCancelStepDrag(commit: false);
            return true;
        }

        return false;
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        _openWithRequest++;
        if (_recordingListRuleId != null)
        {
            if (HotkeyBinding.MouseButton(e.Button) is string listMouseBtn)
            {
                CommitListRuleHotkey(HotkeyBinding.Format(listMouseBtn, e.Ctrl, e.Alt, e.Shift));
                return true;
            }
            if (e.Button == UiMouseButton.Left && (targetId == null || !targetId.StartsWith("auto.hk.", StringComparison.Ordinal)))
                CancelListRuleHotkeyCapture();
        }
        if (_capturingHotkey && _editingRule != null)
        {
            if (HotkeyBinding.MouseButton(e.Button) is string button)
            {
                _editingRule.Hotkey = HotkeyBinding.Format(button, e.Ctrl, e.Alt, e.Shift);
                CancelHotkeyCapture();
                return true;
            }
            if (targetId != "edit.hk.rec") CancelHotkeyCapture();
        }
        if (e.Button != UiMouseButton.Left) return false;

        if (targetId == "auto.list.scroll" && _listScroll.BeginDrag(e.Y)) return true;
        if (targetId == "edit.scroll" && _editorScroll.BeginDrag(e.Y)) return true;

        // Rule grip drag start
        if (_listViewport.Contains(e.X, e.Y))
        {
            foreach (var row in _visibleRuleRows)
            {
                if (targetId == "auto.grip." + row.RuleId)
                {
                    _dragRuleId = row.RuleId;
                    _ruleDragStartY = _ruleDragPointerY = e.Y;
                    _ruleDragging = false;
                    return true;
                }
            }
        }

        // Step grip or volume slider drag start
        if (_editorViewport.Contains(e.X, e.Y))
        {
            const string gripPrefix = "step.grip.";
            if (targetId?.StartsWith(gripPrefix, StringComparison.Ordinal) == true &&
                int.TryParse(targetId.AsSpan(gripPrefix.Length), out int index) && (uint)index < (uint)_editingSteps.Count)
            {
                _stepOrder.Begin(index, e.Y);
                return true;
            }
            foreach (var kv in _stepVolSliders)
            {
                if (targetId == $"step.{kv.Key}.vol" && (uint)kv.Key < (uint)_editingSteps.Count)
                {
                    _draggingVolStepIndex = kv.Key;
                    _draggingVolSliderRect = kv.Value;
                    UpdateStepVolumeFromX(_editingSteps[kv.Key], kv.Value, e.X);
                    return true;
                }
            }
        }

        return false;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (_listScroll.Dragging) { _listScroll.EndDrag(); return true; }
        if (_editorScroll.Dragging) { _editorScroll.EndDrag(); return true; }

        if (_draggingVolStepIndex >= 0)
        {
            _draggingVolStepIndex = -1;
            return true;
        }

        if (_dragRuleId != null)
        {
            CommitOrCancelRuleDrag(commit: _ruleDragging);
            return true;
        }

        if (_stepOrder.Pressed)
        {
            if (_stepOrder.Dragging) _stepOrder.Move(e.Y, _editorScroll, _editorViewport);
            CommitOrCancelStepDrag(commit: true);
            return true;
        }

        if (clickId == null || !_clicks.TryGetValue(clickId, out var click)) return false;
        click();
        return true;
    }

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        _openWithRequest++;
        if (horizontal) return false;
        if (_recordingListRuleId != null && delta != 0)
        {
            CommitListRuleHotkey(HotkeyBinding.Wheel(delta));
            return true;
        }
        if (_capturingHotkey && _editingRule != null && delta != 0)
        {
            _editingRule.Hotkey = HotkeyBinding.Wheel(delta);
            CancelHotkeyCapture();
            return true;
        }

        if (_listViewport.Contains(x, y)) { _listScroll.OnWheel(delta); return true; }
        if (_editorViewport.Contains(x, y))
        {
            foreach (var kv in _stepVolSliders)
            {
                if (kv.Value.Contains(x, y) && (uint)kv.Key < (uint)_editingSteps.Count)
                {
                    var st = _editingSteps[kv.Key];
                    int d = delta > 0 ? 5 : -5;
                    if (AutoRuleActions.AdjustsVolume(st.Action))
                        st.VolumeDelta = Math.Clamp(st.VolumeDelta + d, -100, 100);
                    else
                        st.Volume = Math.Clamp(st.Volume + d, 0, 100);
                    return true;
                }
            }
            _editorScroll.OnWheel(delta);
            return true;
        }
        return false;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        _openWithRequest++;
        if (vk == 0x1B /*VK_ESCAPE*/)
        {
            if (_ruleDragging || _dragRuleId != null)
            {
                CommitOrCancelRuleDrag(commit: false);
                return true;
            }
            if (_stepOrder.Pressed)
            {
                CommitOrCancelStepDrag(commit: false);
                return true;
            }
            if (_recordingListRuleId != null)
            {
                CommitListRuleHotkey("");
                return true;
            }
            if (_capturingHotkey && _editingRule != null)
            {
                _editingRule.Hotkey = "";
                CancelHotkeyCapture();
                actions.Invalidate();
                return true;
            }
        }

        if (_recordingListRuleId != null)
        {
            if (HotkeyBinding.Keyboard(vk, ctrl, alt, shift) is string listCombo)
                CommitListRuleHotkey(listCombo);
            return true;
        }

        if (_capturingHotkey && _editingRule != null)
        {
            if (HotkeyBinding.Keyboard(vk, ctrl, alt, shift) is string combo)
            {
                _editingRule.Hotkey = combo;
                CancelHotkeyCapture();
            }
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        OnDeactivated();
    }

    private void UpdateRuleDropTarget()
    {
        _dropRuleId = null;
        _dropRuleAfter = false;
        float y = _ruleDragPointerY + _listScroll.Offset - _ruleRowsOffset;
        foreach (var row in _visibleRuleRows)
        {
            _dropRuleId = row.RuleId;
            _dropRuleAfter = y >= row.RowRect.CenterY;
            if (y < row.RowRect.Bottom) break;
        }
    }

    private void CommitOrCancelRuleDrag(bool commit)
    {
        if (commit && _dropRuleId != null && _dragRuleId != null && _dropRuleId != _dragRuleId)
        {
            var ids = _rules.Select(rule => rule.Id).ToList();
            bool removed = ids.Remove(_dragRuleId);
            int index = ids.IndexOf(_dropRuleId);
            if (removed && index >= 0)
            {
                ids.Insert(index + (_dropRuleAfter ? 1 : 0), _dragRuleId);
                actions.Config.AutomationRuleOrder = ids;
                if (actions.CommitSettings()) actions.Host.ViewSettingsChanged();
                LoadRules();
            }
        }
        _dragRuleId = _dropRuleId = null;
        _ruleDragging = false;
        actions.Invalidate();
    }

    private void CommitOrCancelStepDrag(bool commit)
    {
        if (_stepOrder.End(commit) is { } drop &&
            (uint)drop.Source < (uint)_editingSteps.Count && (uint)drop.Anchor < (uint)_editingSteps.Count)
        {
            var step = _editingSteps[drop.Source];
            _editingSteps.RemoveAt(drop.Source);
            int target = drop.Anchor + (drop.After ? 1 : 0) - (drop.Source < drop.Anchor ? 1 : 0);
            _editingSteps.Insert(target, step);
            _switches.Clear();
        }
        actions.Invalidate();
    }

    private void ToggleHotkeyCapture()
    {
        if (_capturingHotkey) CancelHotkeyCapture();
        else
        {
            _capturingHotkey = true;
            actions.Host.HoldHotkeys(true);
        }
        actions.Invalidate();
    }

    private void CancelHotkeyCapture()
    {
        if (!_capturingHotkey) return;
        _capturingHotkey = false;
        actions.Host.HoldHotkeys(false);
        actions.Invalidate();
    }

    private void StartListRuleHotkeyCapture(string ruleId)
    {
        if (_recordingListRuleId == ruleId)
        {
            CancelListRuleHotkeyCapture();
            return;
        }
        actions.CloseInlineEdit(commit: true);
        _recordingListRuleId = ruleId;
        _listRegsBeforeCapture ??= new(actions.Host.HotkeyStatuses, StringComparer.Ordinal);
        actions.Host.HoldHotkeys(true);
        actions.Invalidate();
    }

    private void CancelListRuleHotkeyCapture()
    {
        if (_recordingListRuleId == null) return;
        _recordingListRuleId = null;
        _listRegsBeforeCapture = null;
        actions.Host.HoldHotkeys(false);
        actions.Invalidate();
    }

    private void CommitListRuleHotkey(string combo)
    {
        if (_recordingListRuleId is not string ruleId) return;
        _recordingListRuleId = null;
        _listRegsBeforeCapture = null;
        actions.Host.HoldHotkeys(false);
        if (HotkeyBinding.CommitRuleHotkey(actions, ruleId, combo))
            LoadRules();
        actions.Invalidate();
    }

    private void OpenRuleInEditor(AutoRule rule, bool isNewDraft, string? templateHint)
    {
        CancelHotkeyCapture();
        CancelListRuleHotkeyCapture();
        _selectedRuleId = rule.Id;
        _editingRule = rule.Clone();
        _editingRule.Name ??= string.Empty;
        _editingRule.Hotkey ??= string.Empty;
        _editingRule.TriggerApp ??= string.Empty;
        _editingSteps = _editingRule.CloneSteps();
        if (_editingSteps.Count == 0) _editingSteps.Add(new AutoRuleStep());
        _editingConditions = _editingRule.Conditions?.Select(c => c.Clone()).ToList() ?? new List<AutoRuleCondition>();
        _expandedStepOptions.Clear();
        _isNewDraft = isNewDraft;
        _templateHint = templateHint;
        _editorScroll.Offset = 0f;
        actions.Invalidate();
    }

    private void NewRule()
    {
        var draft = new AutoRule { Name = "", Enabled = true, Trigger = AutoRuleTrigger.Hotkey };
        draft.SetSteps([new AutoRuleStep()]);
        OpenRuleInEditor(draft, isNewDraft: true, templateHint: null);
    }

    private void OpenTemplatesMenu(UiRect anchor)
    {
        var items = AutoRuleTemplates.All.Select(tpl => new UiMenuItem
        {
            Text = L10n.T(tpl.NameKey),
            Icon = UiIcon.Templates,
            Click = () => OpenTemplateDraft(tpl)
        }).ToList();
        items.Add(UiMenuItem.Separator());
        items.Add(new() { Text = L10n.T("Auto.ImportRuleFile"), Icon = UiIcon.File, Click = ImportSingleRuleFromFile });
        items.Add(new() { Text = L10n.T("Auto.ImportRuleClipboard"), Icon = UiIcon.Copy, Click = ImportSingleRuleFromClipboard });
        actions.ShowMenu(anchor, items);
    }

    private void ShowRuleExtras(string id, UiRect anchor)
    {
        var rule = _rules.FirstOrDefault(r => r.Id == id);
        var items = new List<UiMenuItem>();
        if (rule != null)
            items.Add(new() { Text = L10n.T("Auto.Edit"), Icon = UiIcon.Edit, Click = () => OpenRuleInEditor(rule, false, null) });
        items.Add(new() { Text = L10n.T("Auto.Copy"), Icon = UiIcon.Copy, Click = () => DuplicateRule(id) });
        items.Add(new() { Text = L10n.T("Auto.Favorite"), Checked = actions.Config.FavoriteRuleIds.Contains(id), Click = () => ToggleFavorite(id) });
        items.Add(new()
        {
            Text = L10n.T("Auto.CopyCommand"),
            Click = () => actions.ShowNotice(L10n.T(NativeTextClipboard.TryWrite(actions.OwnerWindow.Handle, RuleCommandLine.BuildShortCommand(id))
                ? "Auto.CommandCopied" : "Auto.CommandCopyFailed"))
        });
        items.Add(UiMenuItem.Separator());
        items.Add(new() { Text = L10n.T("Auto.ExportRuleFile"), Icon = UiIcon.File, Click = () => ExportSingleRuleToFile(id) });
        items.Add(new() { Text = L10n.T("Auto.CopyRuleJson"), Icon = UiIcon.Copy, Click = () => CopySingleRuleJson(id) });
        items.Add(UiMenuItem.Separator());
        items.Add(new() { Text = L10n.T("Auto.Delete"), Icon = UiIcon.Delete, Click = () => DeleteRule(id) });
        actions.ShowMenu(anchor, items);
    }

    private void ExportSingleRuleToFile(string id)
    {
        var rule = AutoRuleStore.Find(id);
        if (rule == null) return;
        string? path = NativeDialogs.Save(
            actions.OwnerWindow.Handle,
            "SonicRoute Rule (*.srrule)|*.srrule|JSON (*.json)|*.json",
            AutoRuleStore.SingleRuleExtension,
            L10n.T("Auto.ExportRuleFile"));
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string json = AutoRuleStore.SerializeSingleRuleShare(rule);
            AutoRuleStore.WriteTextAtomically(path, json);
            actions.ShowNotice(L10n.T("Auto.ExportRuleSuccess"));
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Automation.ExportSingleRule", ex);
            actions.ShowNotice(L10n.T("Auto.ExportRuleFailed"));
        }
    }

    private void CopySingleRuleJson(string id)
    {
        var rule = AutoRuleStore.Find(id);
        if (rule == null) return;
        try
        {
            string json = AutoRuleStore.SerializeSingleRuleShare(rule);
            actions.ShowNotice(L10n.T(NativeTextClipboard.TryWrite(actions.OwnerWindow.Handle, json)
                ? "Auto.RuleJsonCopied" : "Auto.ExportRuleFailed"));
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Automation.CopySingleRule", ex);
            actions.ShowNotice(L10n.T("Auto.ExportRuleFailed"));
        }
    }

    private void ImportSingleRuleFromFile()
    {
        string? path = NativeDialogs.Open(
            actions.OwnerWindow.Handle,
            "SonicRoute Rule (*.srrule;*.json)|*.srrule;*.json",
            L10n.T("Auto.ImportRuleFile"));
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > AutoRuleStore.MaxSingleRuleShareBytes)
            {
                actions.ShowNotice(L10n.T("Auto.ImportRuleInvalid"));
                return;
            }
            ImportSingleRuleJson(File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Automation.ImportSingleRuleFile", ex);
            actions.ShowNotice(L10n.T("Auto.ImportRuleInvalid"));
        }
    }

    private void ImportSingleRuleFromClipboard()
    {
        string? text = NativeTextClipboard.ReadBoundedText(AutoRuleStore.MaxSingleRuleShareBytes);
        if (string.IsNullOrWhiteSpace(text))
        {
            actions.ShowNotice(L10n.T("Auto.ImportRuleInvalid"));
            return;
        }
        ImportSingleRuleJson(text);
    }

    private void ImportSingleRuleJson(string json)
    {
        AutoRule imported;
        bool hasScripts;
        try
        {
            imported = AutoRuleStore.ParseSingleRuleShare(json, out hasScripts);
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Automation.ImportSingleRuleParse", ex);
            actions.ShowNotice(L10n.T("Auto.ImportRuleInvalid"));
            return;
        }

        if (string.IsNullOrWhiteSpace(imported.Name))
            imported.Name = L10n.T("Auto.DefaultNamePrefix");
        var occupied = new HashSet<string>(_rules.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        string baseName = imported.Name;
        string finalName = baseName;
        for (int suffix = 2; occupied.Contains(finalName); suffix++)
            finalName = $"{baseName} ({suffix})";
        imported.Name = finalName;

        if (!actions.WriteRule(() => AutoRuleStore.Save(imported, L10n.T("Auto.DefaultNamePrefix")))) return;
        actions.Host.ViewSettingsChanged();
        LoadRules();
        _selectedRuleId = imported.Id;
        actions.Invalidate();
        actions.ShowNotice(L10n.T(hasScripts ? "Auto.ImportRuleScriptDisabled" : "Auto.ImportRuleSuccess"));
    }

    private void DuplicateRule(string id)
    {
        var rule = AutoRuleStore.Find(id);
        if (rule == null) return;
        var occupied = new HashSet<string>(_rules.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        string baseName = string.Format(L10n.T("Auto.CopyName"), rule.Name);
        string name = baseName;
        for (int suffix = 2; occupied.Contains(name); suffix++) name = $"{baseName} ({suffix})";
        var copy = rule.CopyAsNew(name);
        if (!actions.WriteRule(() => AutoRuleStore.Save(copy))) return;
        actions.Host.ViewSettingsChanged();
        LoadRules();
        actions.Invalidate();
        actions.ShowNotice(L10n.T("Auto.Copied"));
    }

    private void DeleteRule(string id)
    {
        if (_recordingListRuleId == id) CancelListRuleHotkeyCapture();
        if (!actions.WriteRule(() => AutoRuleStore.Delete(id))) return;
        actions.Config.FavoriteRuleIds.Remove(id);
        actions.Config.AutomationRuleOrder.Remove(id);
        actions.CommitSettings(); // deletion already committed to the rule store; refresh even if metadata failed
        actions.Host.ViewSettingsChanged();
        if (_editingRule?.Id == id) { _editingRule = null; _editingSteps.Clear(); }
        LoadRules();
        actions.Invalidate();
    }

    private void ToggleRuleEnabled(string id)
    {
        AutoRule? rule = null;
        if (!actions.WriteRule(() => rule = AutoRuleStore.ToggleEnabled(id)) || rule == null) return;
        if (_editingRule?.Id == id) _editingRule.Enabled = rule.Enabled;
        actions.Host.ViewSettingsChanged();
        LoadRules();
        actions.Invalidate();
    }

    private void ToggleFavorite(string id)
    {
        if (actions.Config.FavoriteRuleIds.Contains(id)) actions.Config.FavoriteRuleIds.Remove(id);
        else actions.Config.FavoriteRuleIds.Add(id);
        if (!actions.CommitSettings()) return;
        actions.Host.ViewSettingsChanged();
        actions.Invalidate();
    }

    private void RunRuleById(string id)
    {
        _ = Task.Run(async () =>
        {
            string reply = await actions.Host.RunRule(id).ConfigureAwait(false);
            var parsed = RuleCommandLine.ReadResult(reply);
            string msg = parsed == null ? L10n.T("Auto.RunFailed") : parsed.Code switch
            {
                "rule_busy" => L10n.T("Auto.Running"),
                "canceled" => L10n.T("Auto.RunCanceled"),
                "ok" => string.Format(L10n.T("Auto.RunDone"), parsed.Succeeded),
                _ => parsed.Succeeded > 0
                    ? string.Format(L10n.T("Auto.RunPartial"), parsed.Succeeded, parsed.Failed)
                    : L10n.T("Auto.RunFailed")
            };
            actions.Host.TryPost(() =>
            {
                if (!_disposed)
                {
                    actions.ShowNotice(msg);
                    actions.RefreshHistoryIfOpen();
                    actions.Invalidate();
                }
            });
        });
    }

    private void SaveEditorRule()
    {
        if (_editingRule == null) return;
        actions.CloseInlineEdit(commit: true);
        if (!ValidateEditor(out string errMsg))
        {
            actions.ShowNotice(errMsg);
            return;
        }
        _editingRule.Name = _editingRule.Name.Trim();
        _editingRule.Hotkey = _editingRule.Hotkey.Trim();
        _editingRule.TriggerApp = _editingRule.Trigger == AutoRuleTrigger.Plugin ? _editingRule.TriggerApp
            : _editingRule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit
            ? _editingRule.TriggerApp.Trim()
            : _editingRule.Trigger is AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected
                ? (string.IsNullOrWhiteSpace(_editingRule.TriggerApp) ? ExternalAudioSelectors.Any : _editingRule.TriggerApp.Trim())
                : "";
        if (_editingRule.Trigger != AutoRuleTrigger.Schedule)
        {
            _editingRule.ScheduleMode = 0;
            _editingRule.ScheduleTime = "";
            _editingRule.ScheduleWeekdays.Clear();
        }
        else if (string.IsNullOrWhiteSpace(_editingRule.ScheduleTime))
        {
            _editingRule.ScheduleTime = "08:00";
        }
        _editingRule.CooldownMs = _editingRule.Trigger is AutoRuleTrigger.Hotkey or AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit
            or AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected or AutoRuleTrigger.Plugin
            ? Math.Clamp(_editingRule.CooldownMs, 0, AutoRuleStore.MaxCooldownMs) : 0;
        if (_editingRule.Trigger is not (AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.ExternalAudioConnected))
            _editingRule.AutoRestoreOnEnd = false;
        _editingRule.Conditions = _editingConditions.Count > 0
            ? _editingConditions.Select(c => c.Clone()).ToList() : null;
        _editingRule.SetSteps(_editingSteps);
        if (!actions.WriteRule(() =>
        {
            string prefix = L10n.T("Auto.DefaultNamePrefix");
            if (_isNewDraft) AutoRuleStore.Save(_editingRule, prefix);
            else AutoRuleStore.SaveEditedRule(_editingRule, prefix);
        })) return;
        CancelHotkeyCapture();
        _isNewDraft = false;
        _templateHint = null;
        _selectedRuleId = _editingRule.Id;
        _editingRule = null;
        _editingSteps.Clear();
        _editingConditions.Clear();
        _expandedStepOptions.Clear();
        actions.Host.ViewSettingsChanged();
        LoadRules();
        actions.ShowNotice(L10n.T("Auto.Saved"));
        actions.Invalidate();
    }

    private void CancelEditor()
    {
        CancelHotkeyCapture();
        actions.CloseInlineEdit(commit: false);
        _templateHint = null;
        _editingRule = null;
        _editingSteps.Clear();
        _editingConditions.Clear();
        _expandedStepOptions.Clear();
        _isNewDraft = false;
        actions.Invalidate();
    }

    private bool ValidateEditor(out string message)
    {
        message = "";
        if (_editingRule == null) return false;
        if (_editingSteps.Count == 0) { message = L10n.T("Auto.AddAction"); return false; }
        if (_editingRule.Trigger is AutoRuleTrigger.AppStart or AutoRuleTrigger.AppSwitch or AutoRuleTrigger.AppExit
            && !HasTriggerApp(_editingRule))
        { message = L10n.T("Auto.TriggerAppRequired"); return false; }
        if (_editingRule.Trigger == AutoRuleTrigger.Schedule && _editingRule.ScheduleMode == 2 && _editingRule.ScheduleWeekdays.Count == 0)
        { message = L10n.T("Auto.ScheduleWeekdayRequired"); return false; }

#if SONICROUTE_PLUGINS
        if (_editingRule.Trigger == AutoRuleTrigger.Plugin && !PluginHost.IsSink(_editingRule.TriggerApp))
        { message = L10n.T("Plugin.Pick"); return false; }
#else
        if (_editingRule.Trigger == AutoRuleTrigger.Plugin && string.IsNullOrWhiteSpace(_editingRule.TriggerApp))
        { message = L10n.T("History.Reason.plugin_unavailable"); return false; }
#endif
        for (int c = 0; c < _editingConditions.Count; c++)
        {
            var cond = _editingConditions[c];
            if (cond.Kind == AutoRuleConditionKind.TimeWindow)
            {
                if (!AutoRuleConditionEvaluator.TryParseTime(cond.StartTime, out _) ||
                    !AutoRuleConditionEvaluator.TryParseTime(cond.EndTime, out _))
                {
                    message = L10n.T("Auto.ConditionInvalidTime");
                    return false;
                }
            }
            else if (string.IsNullOrWhiteSpace(cond.Target))
            {
                message = L10n.T("Auto.ConditionTargetRequired");
                return false;
            }
        }

        for (int i = 0; i < _editingSteps.Count; i++)
        {
            var s = _editingSteps[i];
            string? key = null;
#if SONICROUTE_PLUGINS
            if (s.Action == AutoRuleAction.Plugin && !PluginHost.IsSink(s.TargetApp)) key = "Plugin.Pick";
#else
            if (s.Action == AutoRuleAction.Plugin && string.IsNullOrWhiteSpace(s.TargetApp)) key = "History.Reason.plugin_unavailable";
#endif
            else if (s.Action == AutoRuleAction.ExecuteRule && (string.IsNullOrWhiteSpace(s.TargetRuleId) || s.TargetRuleId == _editingRule.Id || AutoRuleStore.Find(s.TargetRuleId) == null))
                key = "Auto.RuleRequired";
            else if (AutoRuleActions.NeedsApp(s.Action) && (AutoRuleActions.GroupOnly(s.Action) ||
                s.TargetApp?.StartsWith("group:", StringComparison.Ordinal) == true) &&
                (!AutoRuleActions.CanTargetGroup(s.Action) || !actions.Config.AudioGroups.Any(g => g.Target == s.TargetApp)))
                key = "Group.Missing";
            else if (AutoRuleActions.NeedsApp(s.Action) && (string.IsNullOrWhiteSpace(s.TargetApp) || (_templateHint != null
                && !s.TargetApp.StartsWith("group:", StringComparison.Ordinal)
                && !_apps.Any(app => string.Equals(app.ProcessName, s.TargetApp, StringComparison.OrdinalIgnoreCase)))))
                key = "Auto.ActionAppRequired";
            else if (AutoRuleActions.NeedsDevice(s.Action) && !actions.Host.Audio.Groups.ValidOutputTarget(s))
                key = "Group.Missing";
            else if (AutoRuleActions.NeedsDevice(s.Action) && (string.IsNullOrWhiteSpace(s.TargetDeviceId)
                || (_templateHint != null && !AudioGroup.IsTarget(s.TargetDeviceId) && !AudioService.IsSystemDefault(s.TargetDeviceId) && !(AutoRuleActions.UsesCaptureDevice(s.Action) ? _inputs : _outputs)
                    .Any(endpoint => string.Equals(endpoint.Id, s.TargetDeviceId, StringComparison.OrdinalIgnoreCase)))
                || (s.Action is not (AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput)
#if SONICROUTE_PLUGINS
                    && (AudioService.IsSystemDefault(s.TargetDeviceId) || PcRoutingApi.IsPhoneOutputDevice(s.TargetDeviceId) || PluginHost.IsSink(s.TargetDeviceId)))))
#else
                    && (AudioService.IsSystemDefault(s.TargetDeviceId) || PcRoutingApi.IsPhoneOutputDevice(s.TargetDeviceId)))))
#endif
                key = "Auto.DeviceRequired";
            else if ((s.Action == AutoRuleAction.LaunchProgram && s.CurrentLaunchItems().Count == 0)
                || (s.Action == AutoRuleAction.RunPowerShell && s.ProgramPaths.All(string.IsNullOrWhiteSpace)))
                key = "Auto.ProgramRequired";

            if (key != null)
            {
                message = string.Format(L10n.T("Template.StepRequired"), i + 1, L10n.T(key));
                return false;
            }
        }
        return true;
    }

    private void OpenListOptionsMenu(UiRect anchor)
    {
        var items = new List<UiMenuItem>
        {
            new() { Text = L10n.T("Auto.ImportRuleFile"), Icon = UiIcon.File, Click = ImportSingleRuleFromFile },
            new() { Text = L10n.T("Auto.ImportRuleClipboard"), Icon = UiIcon.Copy, Click = ImportSingleRuleFromClipboard },
            UiMenuItem.Separator(),
            new() { Text = L10n.T("Auto.ResetFilters"), Click = () => { _searchText = ""; _stateFilter = 0; _triggerFilter = -1; _listScroll.Offset = 0f; actions.Invalidate(); } },
            new() { Text = L10n.T("Auto.ResetRuleOrder"), Enabled = actions.Config.AutomationRuleOrder.Count > 0, Click = () =>
            {
                actions.Config.AutomationRuleOrder.Clear();
                if (!actions.CommitSettings()) return;
                actions.Host.ViewSettingsChanged();
                LoadRules();
                actions.Invalidate();
            }},
            new() { Text = L10n.T("Auto.OpenFolder"), Click = () =>
            {
                if (!ShellOpen.Folder(AutoRuleStore.RulesDir)) actions.ShowNotice(L10n.T("Auto.OpenFolderFail"));
            }}
        };
        actions.ShowMenu(anchor, items);
    }

    private void OpenTriggerCombo(UiRect anchor)
    {
        if (_editingRule == null) return;
        var choices = new List<ComboChoice>
        {
            new ComboChoice(((int)AutoRuleTrigger.Hotkey).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerHotkey")),
            new ComboChoice(((int)AutoRuleTrigger.AppStart).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerAppStart")),
            new ComboChoice(((int)AutoRuleTrigger.AppSwitch).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerAppSwitch")),
            new ComboChoice(((int)AutoRuleTrigger.AppExit).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerAppExit")),
            new ComboChoice(((int)AutoRuleTrigger.Schedule).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerSchedule")),
            new ComboChoice(((int)AutoRuleTrigger.Startup).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerStartup")),
        };
#if SONICROUTE_PHONE
        choices.Add(new ComboChoice(((int)AutoRuleTrigger.ExternalAudioConnected).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerExternalConnected")));
        choices.Add(new ComboChoice(((int)AutoRuleTrigger.ExternalAudioDisconnected).ToString(CultureInfo.InvariantCulture), L10n.T("Auto.TriggerExternalDisconnected")));
#endif
#if SONICROUTE_PLUGINS
        if (PluginHost.Current?.Nodes("automation_trigger").Any() == true)
            choices.Add(new("8", L10n.T("Plugin.Trigger")));
#endif
        actions.ShowCombo(anchor, choices, ((int)_editingRule.Trigger).ToString(CultureInfo.InvariantCulture), p =>
        {
            if (int.TryParse(p.Key, out int val))
            {
                CancelHotkeyCapture();
                if (_editingRule.Trigger != (AutoRuleTrigger)val && (_editingRule.Trigger == AutoRuleTrigger.Plugin || val == 8))
                    _editingRule.TriggerApp = "";
                _editingRule.Trigger = (AutoRuleTrigger)val;
#if SONICROUTE_PHONE
                if (_editingRule.Trigger is AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected &&
                    !ExternalAudioSelectors.IsExternalSelector(_editingRule.TriggerApp))
                    _editingRule.TriggerApp = ExternalAudioSelectors.Any;
#endif
                actions.Invalidate();
            }
        });
    }

    private void OpenHourCombo(UiRect anchor, int curH, int curM)
    {
        if (_editingRule == null) return;
        var choices = Enumerable.Range(0, 24).Select(h => new ComboChoice(h.ToString("00", CultureInfo.InvariantCulture), h.ToString("00", CultureInfo.InvariantCulture))).ToList();
        actions.ShowCombo(anchor, choices, curH.ToString("00", CultureInfo.InvariantCulture), p =>
        {
            _editingRule.ScheduleTime = $"{p.Key}:{curM:00}";
            actions.Invalidate();
        });
    }

    private void OpenMinuteCombo(UiRect anchor, int curH, int curM)
    {
        if (_editingRule == null) return;
        var choices = Enumerable.Range(0, 60).Select(m => new ComboChoice(m.ToString("00", CultureInfo.InvariantCulture), m.ToString("00", CultureInfo.InvariantCulture))).ToList();
        actions.ShowCombo(anchor, choices, curM.ToString("00", CultureInfo.InvariantCulture), p =>
        {
            _editingRule.ScheduleTime = $"{curH:00}:{p.Key}";
            actions.Invalidate();
        });
    }

    private void DrawAppPicker(D2dTarget g, UiThemePalette theme, UiHitMap hit, string id, UiRect rect, string process, float fontSize = 12.5f)
    {
        if (process.StartsWith("group:", StringComparison.Ordinal))
        {
            var groups = actions.Host.Audio.Groups;
            var group = groups.Find(process[6..]);
            UiPrimitives.DrawComboBox(g, theme, hit, id, rect, group == null ? L10n.T("Group.Missing") :
                groups.Label(group), fontSize: fontSize,
                appIcon: group == null ? null : ComboAppIcon.ForGroup(groups.CustomIcon(group)), onAppIconLoaded: OnAppPickerIconLoaded);
            return;
        }
        var app = Array.Find(_apps, a =>
            string.Equals(a.ProcessName, process, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(a.ExternalPreferenceKey) &&
             string.Equals(a.ExternalPreferenceKey, process, StringComparison.OrdinalIgnoreCase)));
        string label = app != null ? AppDisplayName.Get(app, actions.Config) : FormatExternalSelectorLabel(process, actions.Config);
        ComboAppIcon? icon = app != null ? ComboAppIcon.ForApp(app, actions.Config) :
            string.IsNullOrWhiteSpace(process) ? null : ExternalSelectorIcon(process);
        UiPrimitives.DrawComboBox(g, theme, hit, id, rect, label, fontSize: fontSize,
            appIcon: icon, onAppIconLoaded: OnAppPickerIconLoaded);
    }

    private static ComboAppIcon ExternalSelectorIcon(string selector)
    {
#if SONICROUTE_PHONE
        if (string.Equals(selector, ExternalAudioSelectors.Any, StringComparison.OrdinalIgnoreCase))
            return new ComboAppIcon(UiIcon.Speaker);
        string cat = ExternalAudioSelectors.DetectCategory(selector, selector, selector);
        if (cat == ExternalAudioSelectors.Bluetooth) return new ComboAppIcon(UiIcon.Bluetooth);
        if (cat == ExternalAudioSelectors.Android) return new ComboAppIcon(UiIcon.Phone);
        if (cat == ExternalAudioSelectors.AirPlay) return new ComboAppIcon(UiIcon.AirPlay);
        if (cat == ExternalAudioSelectors.WindowsLink) return new ComboAppIcon(WindowsLinkUi.DeviceIcon);
#endif
        return new ComboAppIcon(UiIcon.Application);
    }

    private static string FormatExternalSelectorLabel(string? value, AppConfig? config = null)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string v = value.Trim();
        if (string.Equals(v, ExternalAudioSelectors.Any, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAny");
        if (string.Equals(v, ExternalAudioSelectors.Bluetooth, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceBluetooth");
        if (string.Equals(v, ExternalAudioSelectors.Android, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAndroid");
        if (string.Equals(v, ExternalAudioSelectors.AirPlay, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceAirPlay");
        if (string.Equals(v, ExternalAudioSelectors.WindowsLink, StringComparison.OrdinalIgnoreCase))
            return L10n.T("Auto.ExtSourceWindows");
        return config != null ? AppDisplayName.Get(v, v, config) : AppDisplayName.Get(v, v);
    }

#if SONICROUTE_PHONE
    private void AppendExternalChoices(List<ComboChoice> choices, HashSet<string> seen)
    {
        (string Key, string LabelKey, UiIcon Icon)[] categories =
        [
            (ExternalAudioSelectors.Any, "Auto.ExtSourceAny", UiIcon.Speaker),
            (ExternalAudioSelectors.Bluetooth, "Auto.ExtSourceBluetooth", UiIcon.Bluetooth),
            (ExternalAudioSelectors.Android, "Auto.ExtSourceAndroid", UiIcon.Phone),
            (ExternalAudioSelectors.AirPlay, "Auto.ExtSourceAirPlay", UiIcon.AirPlay),
            (ExternalAudioSelectors.WindowsLink, "Auto.ExtSourceWindows", WindowsLinkUi.DeviceIcon),
        ];
        foreach (var cat in categories)
        {
            if (seen.Add(cat.Key))
                choices.Add(new(cat.Key, L10n.T(cat.LabelKey), AppIcon: new ComboAppIcon(cat.Icon)));
        }
        if (actions.Host.Audio.ExternalAudio is { } bridge)
        {
            foreach (var ext in bridge.GetKnownExternalSources())
            {
                string key = !string.IsNullOrWhiteSpace(ext.ExternalPreferenceKey)
                    ? ext.ExternalPreferenceKey!
                    : ext.ProcessName ?? "";
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key)) continue;
                string label = AppDisplayName.Get(ext, actions.Config);
                if (!string.IsNullOrWhiteSpace(ext.SourceLabel) &&
                    !label.Contains(ext.SourceLabel, StringComparison.OrdinalIgnoreCase))
                    label += $" · {ext.SourceLabel}";
                choices.Add(new(key, label, AppIcon: ComboAppIcon.ForApp(ext, actions.Config)));
            }
        }
    }

    private void OpenExternalSourcePickerCombo(UiRect anchor, string current, Action<string> onPick)
    {
        var choices = new List<ComboChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AppendExternalChoices(choices, seen);
        actions.ShowCombo(anchor, choices, current, p => { if (!string.IsNullOrEmpty(p.Key)) onPick(p.Key); });
    }
#endif

    private void OnAppPickerIconLoaded() => actions.Host.TryPost(actions.Invalidate);

    private IEnumerable<AudioAppInfo> AppPickerSources(bool includeWindowApps)
    {
#if SONICROUTE_PHONE
        if (includeWindowApps && actions.Host.Audio.ExternalAudio is { } bridge)
            return _apps.Concat(bridge.GetWindowTriggerApps());
#endif
        return _apps;
    }

    private bool HasTriggerApp(AutoRule rule)
    {
        string? app = rule.TriggerApp?.Trim();
        if (string.IsNullOrEmpty(app)) return false;
        bool switchesApp = rule.Trigger == AutoRuleTrigger.AppSwitch;
        if (AppPickerSources(switchesApp).Any(entry =>
            string.Equals(entry.ProcessName, app, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(entry.ExternalPreferenceKey) &&
             string.Equals(entry.ExternalPreferenceKey, app, StringComparison.OrdinalIgnoreCase))))
            return true;
        return switchesApp && !_isNewDraft && AutoRuleStore.Find(rule.Id) is { Trigger: AutoRuleTrigger.AppSwitch } saved
            && string.Equals(saved.TriggerApp?.Trim(), app, StringComparison.OrdinalIgnoreCase);
    }

    private void OpenAppPickerCombo(UiRect anchor, string current, Action<string> onPick, bool includeWindowApps = false, AutoRuleAction? targetAction = null)
    {
        var choices = new List<ComboChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (targetAction.HasValue && AutoRuleActions.CanTargetGroup(targetAction.Value))
            foreach (var group in actions.Config.AudioGroups)
                choices.Add(new(group.Target, actions.Host.Audio.Groups.Label(group) + " · " + L10n.T("Group.Title"),
                    AppIcon: ComboAppIcon.ForGroup(actions.Host.Audio.Groups.CustomIcon(group))));
        if (!targetAction.HasValue || !AutoRuleActions.GroupOnly(targetAction.Value))
        {
            bool supportsExternalTarget = targetAction is AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppVolume
                or AutoRuleAction.AdjustAppVolume or AutoRuleAction.SetAppMute or AutoRuleAction.ToggleAppMute;
#if SONICROUTE_PHONE
            if (supportsExternalTarget)
                AppendExternalChoices(choices, seen);
#endif
            foreach (var app in AppPickerSources(includeWindowApps))
            {
#if SONICROUTE_PHONE
                if (app.IsExternal && targetAction.HasValue && !supportsExternalTarget) continue;
#endif
#if SONICROUTE_PLUGINS
                if (PluginHost.IsSource(app))
                {
                    string plugin = "ext:" + app.ExternalSourceId;
                    if (supportsExternalTarget && seen.Add(plugin)) choices.Add(new(plugin, app.Label));
                    continue;
                }
#endif
                string proc = app.IsExternal && !string.IsNullOrWhiteSpace(app.ExternalPreferenceKey)
                    ? app.ExternalPreferenceKey!
                    : app.ProcessName ?? "";
                if (string.IsNullOrWhiteSpace(proc) || !seen.Add(proc)) continue;
                string label = AppDisplayName.Get(app, actions.Config);
                if (!app.IsExternal && !string.Equals(label, proc, StringComparison.OrdinalIgnoreCase)) label += $" ({proc})";
#if SONICROUTE_PHONE
                if (ExternalAudioBridge.IsSystemStream(proc)) label += $" · {app.SourceLabel}";
#endif
                choices.Add(new(proc, label, AppIcon: ComboAppIcon.ForApp(app, actions.Config)));
            }
        }
        actions.ShowCombo(anchor, choices, current, p => { if (!string.IsNullOrEmpty(p.Key)) onPick(p.Key); });
    }

    private void OpenActionCombo(UiRect anchor, AutoRuleStep step)
    {
        var choices = new List<ComboChoice>();
        foreach (var group in AutoActionDisplay.Groups)
        {
            if (group.Key == "Group.Title" && actions.Config.AudioGroups.Length == 0) continue;
#if SONICROUTE_PLUGINS
            if (group.Key == "Plugin.Title" && PluginHost.Current?.Nodes("automation_action").Any() != true &&
                !PluginUi.Pages().Any(p => !p.Hidden)) continue;
#else
            if (group.Key == "Plugin.Title") continue;
#endif
            string groupLabel = L10n.T(group.Key);
            foreach (var act in group.Actions)
            {
                choices.Add(new ComboChoice(((int)act).ToString(CultureInfo.InvariantCulture), $"{groupLabel} · {L10n.T(AutoActionKey(act))}"));
            }
        }
        actions.ShowCombo(anchor, choices, ((int)step.Action).ToString(CultureInfo.InvariantCulture), p =>
        {
            if (int.TryParse(p.Key, out int val))
            {
                if (step.Action != (AutoRuleAction)val && (step.Action == AutoRuleAction.Plugin || val == 43))
                {
                    step.TargetApp = step.TargetDeviceId = "";
                    step.PluginParameters = null;
                }
                step.Action = (AutoRuleAction)val;
                if (AutoRuleActions.GroupOnly(step.Action) && !AudioGroup.IsTarget(step.TargetApp) ||
                    !AutoRuleActions.CanTargetGroup(step.Action) && AudioGroup.IsTarget(step.TargetApp))
                    step.TargetApp = "";
                if (step.Action != AutoRuleAction.Plugin && !actions.Host.Audio.Groups.ValidOutputTarget(step)) step.TargetDeviceId = "";
                if (step.Action == AutoRuleAction.LaunchProgram && step.LaunchItems.Count == 0 && step.ProgramPaths.Count > 0)
                    step.LaunchItems = step.EffectiveLaunchItems();
                actions.Invalidate();
            }
        });
    }

    private async void OpenWithMenu(AutoLaunchItem item, UiRect anchor)
    {
        int request = ++_openWithRequest;
        string path = item.Path;
        List<ComboChoice> choices;
        try { choices = await Task.Run(() => OpenWithChoices.ForFile(path)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("Native.OpenWith", ex);
            choices = [];
        }
        actions.Host.TryPost(() =>
        {
            if (request != _openWithRequest || _disposed || !_observed || !_editingSteps.Any(step => step.LaunchItems.Contains(item))) return;
            choices.Insert(0, new("", L10n.T("Auto.OpenWithDefault")));
            if (item.OpenWith.Length > 0 && !choices.Any(c => string.Equals(item.OpenWith, c.Key, StringComparison.OrdinalIgnoreCase)))
                choices.Add(new(item.OpenWith, string.IsNullOrEmpty(item.OpenWithName) ? Path.GetFileNameWithoutExtension(item.OpenWith) : item.OpenWithName,
                    AppIcon: ComboAppIcon.ForExecutable(item.OpenWith)));
            const string chooseProgram = "<pick>";
            choices.Add(new(chooseProgram, L10n.T("Auto.OpenWithPick")));
            actions.ShowCombo(anchor, choices, item.OpenWith, picked =>
            {
                if (picked.Key == chooseProgram)
                {
                    string? exe = NativeDialogs.Open(actions.OwnerWindow.Handle, L10n.T("Auto.FileFilterExe") + "|*.exe");
                    if (exe == null) return;
                    item.OpenWith = exe;
                    item.OpenWithName = Path.GetFileNameWithoutExtension(exe);
                }
                else
                {
                    item.OpenWith = picked.Key;
                    item.OpenWithName = picked.Key.Length == 0 ? "" : picked.Label;
                }
                actions.Invalidate();
            });
        });
    }

    private void OpenStepDeviceCombo(UiRect anchor, AutoRuleStep step)
    {
        bool capture = AutoRuleActions.UsesCaptureDevice(step.Action);
        var flow = capture ? Flow.Capture : Flow.Render;
        var list = new List<ComboChoice>();
        if (step.Action is AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput)
        {
            string sysId = capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
            if (actions.Config.IsDeviceShown((EDataFlow)flow, sysId))
                list.Add(new ComboChoice(sysId, L10n.T(capture ? "Dev.SystemDefaultIn" : "Dev.SystemDefaultOut")));
        }
        var endpoints = capture ? _inputs : _outputs;
        if (step.Action == AutoRuleAction.SetAppOutput && !AudioGroup.IsTarget(step.TargetApp))
            endpoints = actions.Host.Audio.AppOutputChoices(null, endpoints);
        foreach (var ep in endpoints)
        {
            if (!actions.Config.IsDeviceShown((EDataFlow)flow, ep.PreferenceId)) continue;
#if SONICROUTE_PLUGINS
            if (step.Action is not (AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput) && (PcRoutingApi.IsPhoneOutputDevice(ep.Id) || PluginHost.IsSink(ep.Id))) continue;
#else
            if (step.Action is not (AutoRuleAction.SetAppOutput or AutoRuleAction.SetAppInput) && PcRoutingApi.IsPhoneOutputDevice(ep.Id)) continue;
#endif
            string name = actions.Config.DeviceNames.TryGetValue(ep.Id, out var alias) && !string.IsNullOrWhiteSpace(alias) ? alias : ep.Name;
            list.Add(new ComboChoice(ep.Id, name, AppIcon: ComboAppIcon.ForGroup(actions.Host.Audio.Groups.CustomIcon(ep.Id))));
        }
        actions.ShowCombo(anchor, list, step.TargetDeviceId, p =>
        {
            if (!string.IsNullOrEmpty(p.Key)) { step.TargetDeviceId = p.Key; actions.Invalidate(); }
        });
    }

    private string ResolveDeviceLabel(AutoRuleStep step)
    {
        if (string.IsNullOrWhiteSpace(step.TargetDeviceId)) return L10n.T("Auto.DeviceRequired");
        if (AudioGroup.IsTarget(step.TargetDeviceId))
            return actions.Host.Audio.Groups.Target(step.TargetDeviceId)?.Name ?? L10n.T("Group.Missing");
        if (AudioService.IsSystemDefault(step.TargetDeviceId))
            return L10n.T(AutoRuleActions.UsesCaptureDevice(step.Action) ? "Dev.SystemDefaultIn" : "Dev.SystemDefaultOut");
        if (actions.Config.DeviceNames.TryGetValue(step.TargetDeviceId, out var alias) && !string.IsNullOrWhiteSpace(alias))
            return alias;
        var ep = (AutoRuleActions.UsesCaptureDevice(step.Action) ? _inputs : _outputs)
            .FirstOrDefault(d => string.Equals(d.Id, step.TargetDeviceId, StringComparison.OrdinalIgnoreCase));
        return ep?.Name ?? step.TargetDeviceId;
    }

    private static void UpdateStepVolumeFromX(AutoRuleStep step, UiRect sliderRect, float mouseX)
    {
        int pct = UiPrimitives.VolumeSliderValueFromX(sliderRect, mouseX);
        if (AutoRuleActions.AdjustsVolume(step.Action))
            step.VolumeDelta = Math.Clamp((int)MathF.Round((pct / 100f) * 200f - 100f), -100, 100);
        else
            step.Volume = Math.Clamp(pct, 0, 100);
    }

    private static void ParseScheduleTime(string? time, out int hour, out int minute)
    {
        hour = 8;
        minute = 0;
        if (!string.IsNullOrWhiteSpace(time) && TimeSpan.TryParse(time.Trim(), out var ts))
        {
            hour = Math.Clamp(ts.Hours, 0, 23);
            minute = Math.Clamp(ts.Minutes, 0, 59);
        }
    }

    private bool HasHotkeyConflict(AutoRule rule)
    {
        if (!rule.Enabled || rule.Trigger != AutoRuleTrigger.Hotkey || string.IsNullOrWhiteSpace(rule.Hotkey))
            return false;

        string hk = rule.Hotkey.Trim();
        var persisted = _rules.Find(other => other.Id == rule.Id);
        if (!_capturingHotkey && persisted is { Enabled: true, Trigger: AutoRuleTrigger.Hotkey }
            && string.Equals(persisted.Hotkey, hk, StringComparison.OrdinalIgnoreCase)
            && (!actions.Host.HotkeyStatuses.TryGetValue(AutoRuleService.HotkeyPrefix + rule.Id, out var status)
                || string.IsNullOrEmpty(status))) return true;

        foreach (string action in HotkeyActions.All)
        {
            if (!actions.Config.ExperimentalMic && action is HotkeyActions.ActSwitchInput or HotkeyActions.ActSwitchAllInput) continue;
            string configured = actions.Config.Hotkeys.GetValueOrDefault(action, HotkeyActions.Defaults[action]);
            if (string.Equals(configured, hk, StringComparison.OrdinalIgnoreCase)) return true;
        }

        foreach (var other in _rules)
        {
            if (other.Id != rule.Id && other.Enabled && other.Trigger == AutoRuleTrigger.Hotkey
                && !string.IsNullOrWhiteSpace(other.Hotkey)
                && string.Equals(other.Hotkey.Trim(), hk, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private string RuleActionSummary(AutoRule rule)
    {
        var steps = rule.Actions.Count > 0 ? rule.Actions : rule.CloneSteps();
        return string.Join(L10n.T("Auto.ActionListSeparator"), steps.Select(step =>
        {
            string label = L10n.T(AutoActionKey(step.Action));
            if (AutoRuleActions.NeedsApp(step.Action) && step.TargetApp.StartsWith("group:", StringComparison.Ordinal))
                label += " · " + (actions.Host.Audio.Groups.Find(step.TargetApp[6..])?.Name ?? L10n.T("Group.Missing"));
            if (step.Action == AutoRuleAction.SetAppOutput && AudioGroup.IsTarget(step.TargetDeviceId))
                label += " · " + ResolveDeviceLabel(step);
            if (AutoRuleActions.SetsMute(step.Action)) label += "·" + L10n.T(step.Muted ? "Auto.MuteOn" : "Auto.MuteOff");
            if (AutoRuleActions.AdjustsVolume(step.Action))
                label += " " + string.Format(L10n.T("Auto.VolumeDeltaValue"), (step.VolumeDelta > 0 ? "+" : "") + step.VolumeDelta);
            if (AutoRuleActions.SetsVolume(step.Action)) label += " " + step.Volume + "%";
            if (step.Action == AutoRuleAction.LaunchProgram && step.LaunchMode == 1) label += " · " + L10n.T("Auto.LaunchModeRandom");
            return label;
        }));
    }

    private static string AutomationTriggerTitle(AutoRuleTrigger trigger) => L10n.T(trigger switch
    {
        AutoRuleTrigger.AppStart => "Auto.TriggerAppStart",
        AutoRuleTrigger.AppSwitch => "Auto.TriggerAppSwitch",
        AutoRuleTrigger.AppExit => "Auto.TriggerAppExit",
        AutoRuleTrigger.Schedule => "Auto.TriggerSchedule",
        AutoRuleTrigger.Startup => "Auto.TriggerStartup",
        AutoRuleTrigger.Plugin => "Plugin.Trigger",
        AutoRuleTrigger.ExternalAudioConnected => "Auto.TriggerExternalConnected",
        AutoRuleTrigger.ExternalAudioDisconnected => "Auto.TriggerExternalDisconnected",
        _ => "Auto.TriggerHotkey",
    });

    private static string AutomationTriggerDetail(AutoRule rule)
    {
        if (rule.Trigger == AutoRuleTrigger.Hotkey)
            return string.IsNullOrWhiteSpace(rule.Hotkey) ? L10n.T("Auto.HotkeyUnbound") : rule.Hotkey;
        if (rule.Trigger == AutoRuleTrigger.Startup)
            return "SonicRoute.exe";
        if (rule.Trigger == AutoRuleTrigger.Schedule)
            return string.IsNullOrWhiteSpace(rule.ScheduleTime) ? "08:00" : rule.ScheduleTime;
        if (rule.Trigger is AutoRuleTrigger.ExternalAudioConnected or AutoRuleTrigger.ExternalAudioDisconnected)
            return FormatExternalSelectorLabel(string.IsNullOrWhiteSpace(rule.TriggerApp) ? ExternalAudioSelectors.Any : rule.TriggerApp);
        return string.IsNullOrWhiteSpace(rule.TriggerApp) ? "*" : rule.TriggerApp;
    }

    internal static string AutoActionKey(AutoRuleAction action) => action switch
    {
        AutoRuleAction.SetSystemOutput => "Auto.ActionSystemOutput",
        AutoRuleAction.SetSystemInput => "Auto.ActionSystemInput",
        AutoRuleAction.SetSystemVolume => "Auto.ActionSystemVolume",
        AutoRuleAction.ToggleSystemMute => "Auto.ActionSystemMute",
        AutoRuleAction.CycleGroupOutput => "Group.CycleOutput",
        AutoRuleAction.CycleGroupInput => "Group.CycleInput",
        AutoRuleAction.SetAppVolume => "Auto.ActionAppVolume",
        AutoRuleAction.ToggleAppMute => "Auto.ActionAppMute",
        AutoRuleAction.SetAppOutput => "Auto.ActionAppOutput",
        AutoRuleAction.SetAppInput => "Auto.ActionAppInput",
        AutoRuleAction.LaunchProgram => "Auto.ActionLaunch",
        AutoRuleAction.RunPowerShell => "Auto.ActionPowerShell",
        AutoRuleAction.ExecuteRule => "Auto.ActionExecuteRule",
        AutoRuleAction.Plugin => "Plugin.Action",
        AutoRuleAction.ShowOsd => "Auto.ActionShowOsd",
        AutoRuleAction.SetSystemMute => "Auto.ActionSetSystemMute",
        AutoRuleAction.SetAppMute => "Auto.ActionSetAppMute",
        AutoRuleAction.AdjustSystemVolume => "Auto.ActionAdjustSystemVolume",
        AutoRuleAction.AdjustAppVolume => "Auto.ActionAdjustAppVolume",
        AutoRuleAction.SetGlobalMicMute => "Auto.ActionSetMicMute",
        AutoRuleAction.ToggleGlobalMicMute => "Auto.ActionToggleMicMute",
        AutoRuleAction.SetMicrophoneMute => "Auto.ActionSetMicrophoneMute",
        AutoRuleAction.ToggleMicrophoneMute => "Auto.ActionToggleMicrophoneMute",
        AutoRuleAction.SetPlaybackDeviceVolume => "Auto.ActionSetPlaybackDeviceVolume",
        AutoRuleAction.AdjustPlaybackDeviceVolume => "Auto.ActionAdjustPlaybackDeviceVolume",
        AutoRuleAction.SetPlaybackDeviceMute => "Auto.ActionSetPlaybackDeviceMute",
        AutoRuleAction.TogglePlaybackDeviceMute => "Auto.ActionTogglePlaybackDeviceMute",
        AutoRuleAction.SetDefaultInputVolume => "Auto.ActionSetDefaultInputVolume",
        AutoRuleAction.AdjustDefaultInputVolume => "Auto.ActionAdjustDefaultInputVolume",
        AutoRuleAction.SetDefaultInputMute => "Auto.ActionSetDefaultInputMute",
        AutoRuleAction.ToggleDefaultInputMute => "Auto.ActionToggleDefaultInputMute",
        AutoRuleAction.SetAppInputMute => "Auto.ActionSetAppInputMute",
        AutoRuleAction.ToggleAppInputMute => "Auto.ActionToggleAppInputMute",
        AutoRuleAction.SetCurrentAppInputMute => "Auto.ActionSetCurrentAppInputMute",
        AutoRuleAction.ToggleCurrentAppInputMute => "Auto.ActionToggleCurrentAppInputMute",
        AutoRuleAction.SetAllAppsVolume => "Auto.ActionSetAllAppsVolume",
        AutoRuleAction.AdjustAllAppsVolume => "Auto.ActionAdjustAllAppsVolume",
        AutoRuleAction.SetAllAppsMute => "Auto.ActionSetAllAppsMute",
        AutoRuleAction.ToggleAllAppsMute => "Auto.ActionToggleAllAppsMute",
        AutoRuleAction.ResetAllAppRouting => "Auto.ActionResetAllAppRouting",
        AutoRuleAction.ShowQuickPanel => "Auto.ActionShowQuickPanel",
        AutoRuleAction.HideQuickPanel => "Auto.ActionHideQuickPanel",
        _ => "Auto.Action"
    };

    private static UiColor StepAccentColor(bool dark, AutoRuleAction a)
    {
        int group = a switch
        {
            AutoRuleAction.SetSystemOutput or AutoRuleAction.SetSystemInput or AutoRuleAction.SetSystemVolume
                or AutoRuleAction.ToggleSystemMute or AutoRuleAction.SetSystemMute or AutoRuleAction.AdjustSystemVolume
                or AutoRuleAction.SetGlobalMicMute or AutoRuleAction.ToggleGlobalMicMute
                or AutoRuleAction.SetMicrophoneMute or AutoRuleAction.ToggleMicrophoneMute
                or AutoRuleAction.SetPlaybackDeviceVolume or AutoRuleAction.AdjustPlaybackDeviceVolume
                or AutoRuleAction.SetPlaybackDeviceMute or AutoRuleAction.TogglePlaybackDeviceMute
                or AutoRuleAction.SetDefaultInputVolume or AutoRuleAction.AdjustDefaultInputVolume
                or AutoRuleAction.SetDefaultInputMute or AutoRuleAction.ToggleDefaultInputMute => 0,
            AutoRuleAction.SetAppVolume or AutoRuleAction.ToggleAppMute or AutoRuleAction.SetAppOutput
                or AutoRuleAction.SetAppInput or AutoRuleAction.SetAppMute or AutoRuleAction.AdjustAppVolume
                or AutoRuleAction.SetAppInputMute or AutoRuleAction.ToggleAppInputMute
                or AutoRuleAction.SetCurrentAppInputMute or AutoRuleAction.ToggleCurrentAppInputMute
                or AutoRuleAction.SetAllAppsVolume or AutoRuleAction.AdjustAllAppsVolume
                or AutoRuleAction.SetAllAppsMute or AutoRuleAction.ToggleAllAppsMute or AutoRuleAction.ResetAllAppRouting => 1,
            AutoRuleAction.LaunchProgram or AutoRuleAction.RunPowerShell => 2,
            _ => 3
        };
        return group switch
        {
            0 => dark ? UiColor.FromRgb(0x60, 0xA5, 0xFA) : UiColor.FromRgb(0x25, 0x63, 0xEB),
            1 => dark ? UiColor.FromRgb(0xFB, 0xBF, 0x24) : UiColor.FromRgb(0xD9, 0x77, 0x06),
            2 => dark ? UiColor.FromRgb(0xC0, 0x84, 0xFC) : UiColor.FromRgb(0x7C, 0x3A, 0xED),
            _ => dark ? UiColor.FromRgb(0x2D, 0xD4, 0xBF) : UiColor.FromRgb(0x0D, 0x94, 0x88),
        };
    }

}
