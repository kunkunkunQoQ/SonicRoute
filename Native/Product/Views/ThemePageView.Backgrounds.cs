using System.Diagnostics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class ThemePageView
{
    private static readonly UiSwitchSegment[] BackgroundPreviewTabs =
    [
        new("th.bg.preview.main", "Th.PreviewMain", UiIcon.Monitor),
        new("th.bg.preview.shared", "Th.PreviewQuick", UiIcon.Apps)
    ];
    private const float PreviewInset = 10f;
    private const float PreviewSwitchHeight = 26f;
    private const string MainBackgroundLabel = "Th.BgMain";
    private const string QuickBackgroundLabel = "Th.BgQuick";
    private const string MainImageButton = "th.bg.main";
    private const string SharedImageButton = "th.bg.shared";
    private const string ClearMainImageButton = "th.bg.clear.main";
    private const string ClearSharedImageButton = "th.bg.clear.shared";
    private static readonly TimeSpan RemoveHoldDuration = TimeSpan.FromMilliseconds(750);
    private const int HoldProgressSteps = 20;
    private bool _previewShared;
    private UiTransition _previewTabSlide;
    private UiHitMap? _previewTabsHit;
    private UiRect _previewTabsBounds, _accentCardBounds, _previewPanelBounds;
    private float _previewMainFraction;
    private int SelectedPreviewTab => _previewShared ? 1 : 0;
    private UiRect _mainImageButtonBounds, _sharedImageButtonBounds;
    private string? _backgroundPressId;
    private bool _backgroundKeyboardPress;
    private long _backgroundHoldStarted;
    private int _backgroundHoldProgress;

    private bool HasBackgroundImage(bool shared) => BackgroundImageId(shared) != null;

    private static bool IsBackgroundButton(string? id) => id is MainImageButton or SharedImageButton;

    private void RenderBackgroundButton(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect slot, string title, bool shared)
    {
        string id = shared ? SharedImageButton : MainImageButton;
        string clearId = shared ? ClearSharedImageButton : ClearMainImageButton;
        bool hasImage = HasBackgroundImage(shared);
        float clearWidth = hasImage ? 28f : 0f;
        var mainRect = new UiRect(slot.X, slot.Y, MathF.Max(1f, slot.Width - clearWidth), slot.Height);
        var clearRect = hasImage ? new UiRect(slot.Right - clearWidth, slot.Y, clearWidth, slot.Height) : default;

        if (shared) _sharedImageButtonBounds = mainRect;
        else _mainImageButtonBounds = mainRect;

        bool holding = _backgroundPressId == id && _backgroundHoldStarted != 0;
        string fullTitle = L10n.T(shared ? QuickBackgroundLabel : MainBackgroundLabel);
        string instruction = L10n.T(hasImage ? "Th.BgDropOrHold" : "Th.BgDropOrClick");
        string statusText = L10n.T(hasImage ? "Th.BgStatusSet" : "Th.BgStatusEmpty");

        hit.Add(id, mainRect, UiCursorKind.Hand, fullTitle + "\n" + instruction);
        hit.DescribeControl(id, mainRect, $"{fullTitle} · {statusText}", UiAccessibleRole.Button, _previewShared == shared ? true : null, true);

        bool mainHot = hit.IsHover(id) || hit.IsActive(id);
        bool mainFocused = hit.ShowFocus && hit.FocusId == id;
        bool clearHot = hasImage && (hit.IsHover(clearId) || hit.IsActive(clearId));
        bool clearFocused = hasImage && hit.ShowFocus && hit.FocusId == clearId;
        bool previewActive = _previewShared == shared;

        var fill = holding ? t.Fail.WithAlphaFraction(0.16f) : mainHot ? t.NavHover : t.Field(g);
        var border = holding ? t.Fail
            : mainHot || clearHot || mainFocused || clearFocused ? t.Accent
            : previewActive ? t.Accent.WithAlphaFraction(0.45f)
            : t.Edge(g);

        g.FillRoundedRect(slot, 8f, fill);
        g.DrawRoundedRect(slot, 8f, border, 1f);

        float dotX = mainRect.X + 12f;
        g.FillEllipse(dotX, mainRect.CenterY, 3.5f, 3.5f, hasImage ? t.Accent : t.TextSecondary.WithAlphaFraction(0.38f));

        float titleX = mainRect.X + 22f;
        float titleMaxW = MathF.Max(0f, mainRect.Right - titleX - 8f);
        float titleW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(title, UiMetrics.FontFamily,
            AccentButtonFont, 500, MathF.Max(1f, titleMaxW), mainRect.Height, false).Width);
        g.DrawText(title, new UiRect(titleX, mainRect.Y, MathF.Min(titleW, titleMaxW), mainRect.Height),
            holding ? t.Fail : t.TextPrimary, AccentButtonFont, 500, UiTextAlign.Leading, UiVertAlign.Center);

        float statusX = titleX + titleW + 6f;
        float statusW = mainRect.Right - statusX - 8f;
        if (statusW >= 24f)
        {
            g.DrawText(statusText, new UiRect(statusX, mainRect.Y, statusW, mainRect.Height),
                t.TextSecondary, 11.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }

        if (holding && _backgroundHoldProgress > 0)
        {
            float width = MathF.Max(0f, mainRect.Width - 16f) * _backgroundHoldProgress / HoldProgressSteps;
            g.FillRoundedRect(new UiRect(mainRect.X + 8f, mainRect.Bottom - 4f, width, 2f), 1f, t.Fail);
        }

        _clicks[id] = () => ChooseBackground(shared);

        if (hasImage)
        {
            string removeLabel = L10n.T("Th.BgRemove");
            hit.Add(clearId, clearRect, UiCursorKind.Hand, removeLabel);
            hit.DescribeControl(clearId, clearRect, $"{fullTitle} · {removeLabel}", UiAccessibleRole.Button, null, true);
            g.DrawLine(clearRect.X, slot.Y + 6f, clearRect.X, slot.Bottom - 6f, t.Rule(g), 1f, roundCaps: false);
            if (clearHot)
                g.FillRoundedRect(clearRect.Deflate(2f), 6f, t.Fail.WithAlphaFraction(0.16f));
            if (clearFocused)
                g.DrawRoundedRect(clearRect.Deflate(2f), 6f, t.Accent, 1f);
            g.DrawIcon(UiIcon.Close, new UiRect(clearRect.CenterX - 5.5f, clearRect.CenterY - 5.5f, 11f, 11f),
                clearHot ? t.Fail : t.TextSecondary, 1.8f);
            _clicks[clearId] = () => RemoveBackground(shared);
        }
    }

    private bool BeginBackgroundHold(string? id, bool keyboard)
    {
        if (!IsBackgroundButton(id) || !HasBackgroundImage(id == SharedImageButton)) return false;
        if (_backgroundPressId == id && _backgroundKeyboardPress == keyboard) return true;
        _backgroundPressId = id;
        _backgroundKeyboardPress = keyboard;
        _backgroundHoldStarted = Stopwatch.GetTimestamp();
        _backgroundHoldProgress = 0;
        return true;
    }

    private bool CancelBackgroundHold()
    {
        if (_backgroundHoldStarted == 0) return false;
        _backgroundHoldStarted = 0;
        _backgroundHoldProgress = 0;
        return true;
    }

    private bool ClearBackgroundPress()
    {
        bool changed = CancelBackgroundHold();
        _backgroundPressId = null;
        _backgroundKeyboardPress = false;
        return changed;
    }

    private bool FinishBackgroundPress(string? id, bool keyboard)
    {
        if (_backgroundPressId is not string pressed || _backgroundKeyboardPress != keyboard) return false;
        long started = _backgroundHoldStarted;
        ClearBackgroundPress();
        if (started != 0 && id == pressed)
        {
            bool shared = pressed == SharedImageButton;
            if (Stopwatch.GetElapsedTime(started) >= RemoveHoldDuration) RemoveBackground(shared);
            else ChooseBackground(shared);
        }
        return true;
    }

    public bool NeedsAnimationTick => _backgroundHoldStarted != 0;

    public bool TickAnimation(long now, float elapsedSeconds)
    {
        var elapsed = Stopwatch.GetElapsedTime(_backgroundHoldStarted, now);
        if (elapsed >= RemoveHoldDuration)
        {
            bool shared = _backgroundPressId == SharedImageButton;
            CancelBackgroundHold();
            RemoveBackground(shared);
            return true;
        }
        int progress = (int)(HoldProgressSteps * elapsed.TotalMilliseconds / RemoveHoldDuration.TotalMilliseconds);
        if (progress == _backgroundHoldProgress) return false;
        _backgroundHoldProgress = progress;
        return true;
    }

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (paths.Length == 0) return;
        bool? shared = targetId switch
        {
            MainImageButton or ClearMainImageButton => false,
            SharedImageButton or ClearSharedImageButton => true,
            _ => null
        };
        if (shared is not bool targetShared) return;
        CancelBackgroundHold();
        if (paths.Length == 1) ImportBackground(targetShared, paths[0]);
        else _actions.ShowNotice(L10n.T("Th.BgSingleImage"));
    }

    private readonly record struct PreviewTabsSizing(float MainWidth, float QuickWidth)
    {
        internal float SwitchWidth => MainWidth + QuickWidth + 2f * UiSegmentedSwitch.Padding;
        internal float RequiredWidth => 2f * PreviewInset + SwitchWidth + 34f;
    }

    private static PreviewTabsSizing MeasurePreviewTabs(float width)
    {
        return new(Measure(BackgroundPreviewTabs[0]), Measure(BackgroundPreviewTabs[1]));

        float Measure(UiSwitchSegment segment) => MathF.Ceiling(D2dSharedContext.Instance.MeasureText(L10n.T(segment.LabelKey),
            UiMetrics.FontFamily, 11f, 600, width, PreviewSwitchHeight, false).Width) + 26f;
    }

    private void RenderBackgroundPreviewTabs(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, PreviewTabsSizing sizing)
    {
        _previewTabsHit = hit;
        _previewTabsBounds = new UiRect(inner.X, inner.Y, sizing.SwitchWidth, PreviewSwitchHeight);
        _previewMainFraction = sizing.MainWidth / (sizing.MainWidth + sizing.QuickWidth);
        DrawBackgroundPreviewTabs(g, t, hit, registerTargets: true);
        _clicks[BackgroundPreviewTabs[0].Id] = () => SelectBackgroundPreview(shared: false);
        _clicks[BackgroundPreviewTabs[1].Id] = () => SelectBackgroundPreview(shared: true);
    }

    private void DrawBackgroundPreviewTabs(D2dTarget g, UiThemePalette t, UiHitMap hit, bool registerTargets)
    {
        int selected = SelectedPreviewTab;
        UiSegmentedSwitch.Draw(g, t, hit, _previewTabsBounds, BackgroundPreviewTabs, [_previewMainFraction, 1f - _previewMainFraction],
            selected, _previewTabSlide.Running ? _previewTabSlide.Value : selected, tooltips: true, registerTargets: registerTargets);
    }

    public bool NeedsAnimationPatch => _previewTabSlide.Running || _switches.Running;

    public void FinishAnimationPatches()
    {
        _previewTabSlide.Set(SelectedPreviewTab);
        _switches.Finish();
    }

    public int AdvanceAnimationPatches(long now, Span<UiRect> patches)
    {
        bool switchMoved = _switches.Advance(now);
        bool previewMoved = _previewTabSlide.Advance(now);
        if (switchMoved) return -1;
        if (!previewMoved || _previewTabsBounds.IsEmpty) return 0;
        var patch = _previewTabsBounds.Deflate(-1.5f);
        var visible = UiHitMap.Intersect(patch, _viewportRect);
        if (visible.IsEmpty) return 0;
        if (visible != patch) return -1;
        patches[0] = patch;
        return 1;
    }

    public void RenderAnimationPatch(D2dTarget g, UiThemePalette t, UiRect patch)
    {
        if (g.Surfaces != null)
        {
            // BindDC clips to the dirty patch. Reuse the full gradient's coordinates.
            UiPrimitives.DrawCard(g, t, _accentCardBounds, UiMetrics.CardCornerRadius);
            g.FillRoundedRect(_previewPanelBounds, 11f, t.Inset(g));
        }
        else g.FillRect(patch, t.SurfaceAlt);
        if (_previewTabsHit is { } hit) DrawBackgroundPreviewTabs(g, t, hit, registerTargets: false);
    }

    private void SelectBackgroundPreview(bool shared)
    {
        int previous = SelectedPreviewTab;
        _previewShared = shared;
        UiSegmentedSwitch.SlideSelection(ref _previewTabSlide, previous, SelectedPreviewTab, UiSegmentedSwitch.ModeSlideDuration);
        UpdateSharedPreviewVisibility(shared);
        _actions.Invalidate();
    }

    private void UpdateSharedPreviewVisibility(bool visible)
    {
        var host = _actions.Host;
        host.Backgrounds.SetSharedPreviewVisible(visible);
        if (!host.Backgrounds.SharedPreviewVisible) host.ReleaseSharedBackgroundIfUnused();
    }

    private void ChooseBackground(bool shared)
    {
        string filter = L10n.T("Th.BgImageFiles") + " (*.png, *.jpg, *.bmp, …)|*.png;*.jpg;*.jpeg;*.bmp;*.dib;*.gif;*.tif;*.tiff;*.webp;*.heic;*.avif|"
            + L10n.T("Th.BgAllFiles") + " (*.*)|*.*";
        var owner = _actions.OwnerWindow;
        string? path = NativeDialogs.Open(owner.Handle, filter, L10n.T(shared ? QuickBackgroundLabel : MainBackgroundLabel));
        if (path != null) ImportBackground(shared, path);
    }

    private void ImportBackground(bool shared, string path)
    {
        var owner = _actions.OwnerWindow;
        var canvas = shared ? _actions.Host.GetSharedBackgroundPreviewLayout()?.Canvas : null;
        if (_actions.Host.Backgrounds.TryImport(shared, path, canvas?.Width ?? owner.WidthPx,
            canvas?.Height ?? owner.HeightPx, () => _actions.CommitSettings(), out bool saveFailed))
        {
            SelectBackgroundPreview(shared);
            _actions.Host.RefreshBackgrounds();
        }
        else if (!saveFailed) _actions.ShowNotice(L10n.T("Th.BgImportFailed"));
    }

    private void RemoveBackground(bool shared)
    {
        if (!_actions.Host.Backgrounds.TryRemove(shared, () => _actions.CommitSettings())) return;
        SelectBackgroundPreview(shared);
        _actions.Host.RefreshBackgrounds();
    }

}
