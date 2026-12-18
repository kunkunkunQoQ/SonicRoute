using System;
using System.Collections.Generic;
using System.Linq;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed class HotkeysPageView : IViewPage
{
    private const float RowH = 34f;
    private const float CardPadX = 14f;
    private const float CardPadY = 10f;
    private const float CardGap = 9f;
    private const float GroupHeaderH = 26f;
    private Dictionary<string, string>? _registrationsBeforeCapture;

    private readonly IViewHostActions _actions;
    private readonly UiScrollState _scroll = new();
    private readonly Dictionary<string, Action> _buttons = new(StringComparer.Ordinal);
    private UiRect _viewportRect;

    private List<AutoRule> _hotkeyRules = new();
    private string? _recordingAction;
    private string? _recordingRuleId;

    internal HotkeysPageView(IViewHostActions actions)
    {
        _actions = actions;
    }

    public void OnActivated()
    {
        RefreshData();
    }

    public void OnDeactivated()
    {
        CancelRecording();
    }

    public void OnFocusLost() => CancelRecording();

    public void OnCaptureLost()
    {
        _scroll.EndDrag();
    }

    public void RefreshData()
    {
        LoadHotkeyRules();
        _actions.Invalidate();
    }

    private void LoadHotkeyRules()
    {
        var orderMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string id in _actions.Config.AutomationRuleOrder ?? new List<string>())
            if (!string.IsNullOrWhiteSpace(id) && !orderMap.ContainsKey(id))
                orderMap[id] = orderMap.Count;

        _hotkeyRules = AutoRuleStore.LoadAll()
            .Where(r => r.Trigger == AutoRuleTrigger.Hotkey)
            .OrderBy(r => orderMap.TryGetValue(r.Id, out int idx) ? idx : int.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static float MeasureHkWidth(string text, float size, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, 800f, 40f, false).Width);

    private static UiIcon GroupIcon(string l10nKey) => l10nKey switch
    {
        "Hk.CatVolume" => UiIcon.Speaker,
        "Hk.CatApp" => UiIcon.Application,
        "Hk.CatGlobal" => UiIcon.Monitor,
        _ => UiIcon.Keyboard,
    };

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _buttons.Clear();
        if (PluginUi.Find("hotkeys.register") is { } keys)
        {
            PluginPainter.Paint(_actions.OwnerWindow,g,t,contentRect with {Height=36},keys);
            contentRect=contentRect.Deflate(0,42,0,0);
        }
        _viewportRect = contentRect;

        bool expMic = _actions.Config.ExperimentalMic;
        string title = L10n.T("Nav.Hotkeys");
        string hint = L10n.T("Hk.Hint");
        string addLabel = L10n.T("Hk.AddCustom");

        bool GroupFitsTwoColumns(IReadOnlyList<string> labels, float innerW)
        {
            if (innerW < 580f || labels.Count <= 1) return false;
            float cellW = (innerW - 18f) * 0.5f;
            float budget = cellW - 160f; // typical combo pill + 10px gap
            if (budget < 120f) return false;
            for (int i = 0; i < labels.Count; i++)
                if (MeasureHkWidth(labels[i], 12.5f) > budget) return false;
            return true;
        }

        float MeasureTotalHeight(float availW)
        {
            float addW = MathF.Min(availW * 0.48f, UiPrimitives.MeasureSecondaryButtonWidth(addLabel, 12f, hasIcon: true, minWidth: 118f));
            bool addBeside = availW - addW - 14f >= 220f;
            float hintW = addBeside ? availW - addW - 14f : availW;
            float hintH = MathF.Max(16f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(hint, UiMetrics.FontFamily, 12f, 400, MathF.Max(40f, hintW), 80f, wrap: true).Height));
            float headerH = addBeside ? MathF.Max(34f, 32f + hintH) + 14f : 32f + hintH + 10f + 32f + 14f;

            float innerW = MathF.Max(120f, availW - CardPadX * 2f);
            float total = headerH;
            int groupsDrawn = 0;
            foreach (var (_, groupActions) in HotkeyActions.Groups)
            {
                var visible = groupActions
                    .Where(a => (a != HotkeyActions.ActSwitchInput && a != HotkeyActions.ActSwitchAllInput) || expMic)
                    .ToArray();
                if (visible.Length == 0) continue;
                bool useGrid = GroupFitsTwoColumns(visible.Select(HotkeyActions.DisplayName).ToArray(), innerW);
                int rows = useGrid ? (visible.Length + 1) / 2 : visible.Length;
                if (groupsDrawn > 0) total += CardGap;
                total += CardPadY * 2f + GroupHeaderH + 4f + rows * RowH;
                groupsDrawn++;
            }
            if (_hotkeyRules.Count > 0)
            {
                var ruleLabels = _hotkeyRules.Select(r =>
                {
                    string n = string.IsNullOrWhiteSpace(r.Name) ? L10n.T("Auto.DefaultNamePrefix") : r.Name;
                    return r.Enabled ? n : n + " · " + L10n.T("Auto.Disabled");
                }).ToArray();
                bool useGrid = GroupFitsTwoColumns(ruleLabels, innerW);
                int ruleRows = useGrid ? (_hotkeyRules.Count + 1) / 2 : _hotkeyRules.Count;
                if (groupsDrawn > 0) total += CardGap;
                total += CardPadY * 2f + GroupHeaderH + 4f + ruleRows * RowH;
            }
            return total + 4f;
        }

        float estH = MeasureTotalHeight(contentRect.Width);
        bool needsScroll = estH > contentRect.Height + 0.5f;
        float w = needsScroll ? MathF.Max(160f, contentRect.Width - UiMetrics.ScrollBarWidth - 6f) : contentRect.Width;
        float totalH = needsScroll ? MeasureTotalHeight(w) : estH;

        _scroll.ViewportHeight = contentRect.Height;
        _scroll.ContentHeight = totalH;
        _scroll.Clamp();

        var registered = _registrationsBeforeCapture ?? _actions.Host.HotkeyStatuses;

        g.PushClip(contentRect);
        hit.PushClip(contentRect);
        float y = contentRect.Y - _scroll.Offset;

        // Unified Page Header (Title + Hint on left, "+ Add Custom Hotkey" right-aligned!)
        float addBtnW = MathF.Min(w * 0.48f, UiPrimitives.MeasureSecondaryButtonWidth(addLabel, 12f, hasIcon: true, minWidth: 118f));
        bool addRight = w - addBtnW - 14f >= 220f;
        float titleAreaW = addRight ? w - addBtnW - 14f : w;
        float hintHeight = MathF.Max(16f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(hint, UiMetrics.FontFamily, 12f, 400, MathF.Max(40f, titleAreaW), 80f, wrap: true).Height));

        g.DrawText(title, new UiRect(contentRect.X, y, titleAreaW, 30f), t.TextPrimary, 22f, 600);
        g.DrawText(hint, new UiRect(contentRect.X, y + 32f, titleAreaW, hintHeight), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);

        var addRect = addRight
            ? new UiRect(contentRect.X + w - addBtnW, y + 2f, addBtnW, 34f)
            : new UiRect(contentRect.X, y + 32f + hintHeight + 10f, addBtnW, 32f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "hk.addCustom", addRect, addLabel, fontSize: 12f, icon: UiIcon.Plus, tooltip: addLabel);
        _buttons["hk.addCustom"] = _actions.OpenNewHotkeyRule;

        y += addRight ? MathF.Max(34f, 32f + hintHeight) + 14f : 32f + hintHeight + 10f + 32f + 14f;

        // 4 Built-in Grouped Cards + Optional Automation Hotkey Rules Card
        float cardInnerW = MathF.Max(120f, w - CardPadX * 2f);
        const float colGap = 18f;

        foreach (var (l10nKey, groupActions) in HotkeyActions.Groups)
        {
            var visible = groupActions
                .Where(a => (a != HotkeyActions.ActSwitchInput && a != HotkeyActions.ActSwitchAllInput) || expMic)
                .ToArray();
            if (visible.Length == 0) continue;

            bool useGrid = GroupFitsTwoColumns(visible.Select(HotkeyActions.DisplayName).ToArray(), cardInnerW);
            int rows = useGrid ? (visible.Length + 1) / 2 : visible.Length;
            float cardH = CardPadY * 2f + GroupHeaderH + 4f + rows * RowH;
            var groupCard = new UiRect(contentRect.X, y, w, cardH);

            if (groupCard.Bottom >= contentRect.Y - 4f && groupCard.Y <= contentRect.Bottom + 4f)
            {
                float cy = DrawGroupCardShell(g, t, groupCard, GroupIcon(l10nKey), L10n.T(l10nKey), visible.Length, cardInnerW);
                float cx = groupCard.X + CardPadX;
                float cellW = useGrid ? (cardInnerW - colGap) * 0.5f : cardInnerW;
                for (int i = 0; i < visible.Length; i++)
                {
                    string action = visible[i];
                    string combo = GetConfiguredCombo(action);
                    bool isRecording = _recordingAction == action;
                    HotkeyBinding.ResolveStatus(action, combo, registered, out string display, out string? tip);
                    string actCopy = action;

                    int col = useGrid ? i % 2 : 0;
                    int row = useGrid ? i / 2 : i;
                    var cellRect = new UiRect(cx + col * (cellW + colGap), cy + row * RowH, cellW, RowH);

                    DrawHotkeyRow(
                        g, t, hit,
                        "hk.act." + action,
                        cellRect,
                        HotkeyActions.DisplayName(action),
                        display,
                        isRecording,
                        tip,
                        muted: false,
                        () => StartRecordingAction(actCopy));
                }
            }

            y += cardH + CardGap;
        }

        // Custom Hotkey-triggered Automation Rules (direct inline editing without opening rule editor!)
        if (_hotkeyRules.Count > 0)
        {
            var ruleLabels = _hotkeyRules.Select(r =>
            {
                string n = string.IsNullOrWhiteSpace(r.Name) ? L10n.T("Auto.DefaultNamePrefix") : r.Name;
                return r.Enabled ? n : n + " · " + L10n.T("Auto.Disabled");
            }).ToArray();
            bool useGrid = GroupFitsTwoColumns(ruleLabels, cardInnerW);
            int rows = useGrid ? (_hotkeyRules.Count + 1) / 2 : _hotkeyRules.Count;
            float cardH = CardPadY * 2f + GroupHeaderH + 4f + rows * RowH;
            var rulesCard = new UiRect(contentRect.X, y, w, cardH);

            if (rulesCard.Bottom >= contentRect.Y - 4f && rulesCard.Y <= contentRect.Bottom + 4f)
            {
                float cy = DrawGroupCardShell(g, t, rulesCard, UiIcon.Automation, L10n.T("Nav.Automation"), _hotkeyRules.Count, cardInnerW);
                float cx = rulesCard.X + CardPadX;
                float cellW = useGrid ? (cardInnerW - colGap) * 0.5f : cardInnerW;
                for (int i = 0; i < _hotkeyRules.Count; i++)
                {
                    var rule = _hotkeyRules[i];
                    bool isRecording = _recordingRuleId == rule.Id;
                    HotkeyBinding.ResolveStatus(AutoRuleService.HotkeyPrefix + rule.Id, rule.Hotkey ?? "",
                        registered, out string display, out string? tip, checkRegistration: rule.Enabled);
                    string ruleName = string.IsNullOrWhiteSpace(rule.Name) ? L10n.T("Auto.DefaultNamePrefix") : rule.Name;
                    if (!rule.Enabled) ruleName += " · " + L10n.T("Auto.Disabled");
                    string ruleIdCopy = rule.Id;

                    int col = useGrid ? i % 2 : 0;
                    int row = useGrid ? i / 2 : i;
                    var cellRect = new UiRect(cx + col * (cellW + colGap), cy + row * RowH, cellW, RowH);

                    DrawHotkeyRow(
                        g, t, hit,
                        "hk.rule." + rule.Id,
                        cellRect,
                        ruleName,
                        display,
                        isRecording,
                        tip,
                        muted: !rule.Enabled,
                        () => StartRecordingRule(ruleIdCopy));
                }
            }
        }

        hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, t, hit, "hk.scroll", contentRect);
    }

    private static float DrawGroupCardShell(D2dTarget g, UiThemePalette t, UiRect card, UiIcon icon, string title, int count, float cardInnerW)
    {
        UiPrimitives.DrawCard(g, t, card, UiMetrics.CardCornerRadius);
        float cx = card.X + CardPadX;
        float cy = card.Y + CardPadY;

        g.DrawIcon(icon, new UiRect(cx, cy + 4f, 15f, 15f), t.Accent, 1.8f);
        float nameW = MeasureHkWidth(title, 13f, 600) + 6f;
        g.DrawText(title, new UiRect(cx + 21f, cy, MathF.Min(nameW, cardInnerW - 44f), 22f),
            t.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawText($"({count})", new UiRect(cx + 21f + nameW, cy, 34f, 22f),
            t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);

        float divY = cy + GroupHeaderH - 1f;
        g.DrawLine(cx, divY, card.Right - CardPadX, divY, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
        return divY + 5f;
    }

    private void DrawHotkeyRow(D2dTarget g, UiThemePalette theme, UiHitMap hit, string idPrefix, UiRect row,
        string label, string display, bool recording, string? tooltip, bool muted, Action record)
    {
        string id = idPrefix + ".pill";
        if (hit.IsHover(id) || recording)
            g.FillRoundedRect(row.Deflate(-4f, 1f), 7f, recording ? theme.NavSelected.WithAlphaFraction(0.55f) : theme.SurfaceAlt);

        float maxPillW = MathF.Min(row.Width >= 380f ? 214f : 182f, row.Width * 0.54f);
        float pillW = HotkeyBinding.MeasurePillWidth(display, recording, maxPillW);

        var box = new UiRect(row.Right - pillW, row.CenterY - 14f, pillW, 28f);
        var labelRect = new UiRect(row.X, row.Y, MathF.Max(20f, box.X - row.X - 10f), row.Height);
        g.DrawText(label, labelRect,
            muted ? theme.TextSecondary : theme.TextPrimary, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        if (MeasureHkWidth(label, 12.5f) > labelRect.Width)
            hit.Add(idPrefix + ".lbl", labelRect, UiCursorKind.Arrow, label);

        HotkeyBinding.DrawPill(g, theme, hit, id, box, display, recording, tooltip);
        _buttons[id] = record;
    }

    private bool IsRecording => _recordingAction != null || _recordingRuleId != null;

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        return leftDown && _scroll.DragMove(y);
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (IsRecording)
        {
            string? mouseName = HotkeyBinding.MouseButton(e.Button);
            if (mouseName != null)
            {
                CommitRecordedCombo(HotkeyBinding.Format(mouseName, e.Ctrl, e.Alt, e.Shift));
                return true;
            }
        }

        if (e.Button == UiMouseButton.Left && (targetId == null || !targetId.EndsWith(".pill", StringComparison.Ordinal)))
            CancelRecording();

        if (e.Button == UiMouseButton.Left && _scroll.TrackRect.Contains(e.X, e.Y) && _scroll.BeginDrag(e.Y))
            return true;

        return false;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            return true;
        }
        if (clickId == null || !_buttons.TryGetValue(clickId, out var click)) return false;
        click();
        return true;
    }

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (IsRecording)
        {
            if (horizontal || delta == 0) return false;
            CommitRecordedCombo(HotkeyBinding.Wheel(delta));
            return true;
        }
        if (_viewportRect.Contains(x, y))
        {
            _scroll.OnWheel(delta);
            return true;
        }
        return false;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (!IsRecording) return false;

        if (vk == 0x1B /*VK_ESCAPE*/)
        {
            CommitRecordedCombo("");
            return true;
        }

        if (HotkeyBinding.Keyboard(vk, ctrl, alt, shift) is string combo)
            CommitRecordedCombo(combo);
        return true;
    }

    private void StartRecordingAction(string action)
    {
        _recordingAction = action;
        _recordingRuleId = null;
        _registrationsBeforeCapture ??= new(_actions.Host.HotkeyStatuses, StringComparer.Ordinal);
        _actions.Host.HoldHotkeys(true);
        _actions.Invalidate();
    }

    private void StartRecordingRule(string ruleId)
    {
        _recordingAction = null;
        _recordingRuleId = ruleId;
        _registrationsBeforeCapture ??= new(_actions.Host.HotkeyStatuses, StringComparer.Ordinal);
        _actions.Host.HoldHotkeys(true);
        _actions.Invalidate();
    }

    private void CancelRecording()
    {
        if (!IsRecording) return;
        _recordingAction = null;
        _recordingRuleId = null;
        _registrationsBeforeCapture = null;
        _actions.Host.HoldHotkeys(false);
        _actions.Invalidate();
    }

    private void CommitRecordedCombo(string combo)
    {
        if (_recordingAction is string action)
        {
            _actions.Config.Hotkeys[action] = combo;
            bool saved = _actions.CommitSettings();
            CancelRecording();
            if (saved)
            {
                HotkeyBinding.ResolveStatus(action, combo, _actions.Host.HotkeyStatuses, out _, out string? warning);
                _actions.ShowNotice(warning ?? L10n.T("Hk.Updated"));
            }
            return;
        }
        if (_recordingRuleId is string ruleId)
        {
            CancelRecording();
            if (HotkeyBinding.CommitRuleHotkey(_actions, ruleId, combo))
                LoadHotkeyRules();
            _actions.Invalidate();
        }
    }

    private string GetConfiguredCombo(string action) =>
        _actions.Config.Hotkeys.TryGetValue(action, out var c) ? c
        : HotkeyActions.Defaults.TryGetValue(action, out var d) ? d : "";

    public void Dispose()
    {
        CancelRecording();
    }
}
