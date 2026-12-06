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
    private static readonly TimeSpan RemoveHoldDuration = TimeSpan.FromMilliseconds(750);
    private const int HoldProgressSteps = 20;
    private bool _previewShared;
    private UiTransition _previewTabSlide;
    private UiHitMap? _previewTabsHit;
    private UiRect _previewTabsBounds;
    private float _previewMainFraction;
    private int SelectedPreviewTab => _previewShared ? 1 : 0;
    private UiRect _mainImageButtonBounds, _sharedImageButtonBounds;
    private string? _backgroundPressId;
    private bool _backgroundKeyboardPress;
    private long _backgroundHoldStarted;
    private int _backgroundHoldProgress;

    private bool HasBackgroundImage(bool shared) => BackgroundImageId(shared) != null;

    private static bool IsBackgroundButton(string? id) => id is MainImageButton or SharedImageButton;

    private void RenderBackgroundButton(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect button, string title, bool shared)
    {
        string id = shared ? SharedImageButton : MainImageButton;
        if (shared) _sharedImageButtonBounds = button;
        else _mainImageButtonBounds = button;

        bool hasImage = HasBackgroundImage(shared);
        bool holding = _backgroundPressId == id && _backgroundHoldStarted != 0;
        string instruction = L10n.T(hasImage ? "Th.BgDropOrHold" : "Th.BgDropOrClick");
        UiPrimitives.DrawSecondaryButton(g, t, hit, id, button, title, fontSize: AccentButtonFont, icon: UiIcon.File,
            danger: holding, tooltip: title + "\n" + instruction);
        if (holding && _backgroundHoldProgress > 0)
        {
            float width = (button.Width - 16f) * _backgroundHoldProgress / HoldProgressSteps;
            g.FillRoundedRect(new UiRect(button.X + 8f, button.Bottom - 4f, width, 2f), 1f, t.Fail);
        }

        _clicks[id] = () => ChooseBackground(shared);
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
        if (!IsBackgroundButton(targetId) || paths.Length == 0) return;
        CancelBackgroundHold();
        if (paths.Length == 1) ImportBackground(targetId == SharedImageButton, paths[0]);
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

    public bool NeedsAnimationPatch => _previewTabSlide.Running;

    public void FinishAnimationPatches() => _previewTabSlide.Set(SelectedPreviewTab);

    public int AdvanceAnimationPatches(long now, Span<UiRect> patches)
    {
        if (!_previewTabSlide.Advance(now) || _previewTabsBounds.IsEmpty) return 0;
        var patch = _previewTabsBounds.Deflate(-1.5f);
        var visible = UiHitMap.Intersect(patch, _viewportRect);
        if (visible.IsEmpty) return 0;
        if (visible != patch) return -1;
        patches[0] = patch;
        return 1;
    }

    public void RenderAnimationPatch(D2dTarget g, UiThemePalette t, UiRect patch)
    {
        g.FillRect(patch, t.SurfaceAlt);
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
