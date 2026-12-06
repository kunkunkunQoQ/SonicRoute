using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell
{
    private static readonly string[] Modes = ["system", "light", "dark"];
    private static readonly UiSwitchSegment[] ThemeSegments =
    [
        new("shell.mode.system", "St.ThemeSystem", UiIcon.Monitor, "Th.SystemShort"),
        new("shell.mode.light", "St.ThemeLight", UiIcon.Sun),
        new("shell.mode.dark", "St.ThemeDark", UiIcon.Moon)
    ];

    private UiTransition _modeSlide;
    private UiRect _themeSwitchBounds;
    private UiRect ThemeSwitchPatch => _themeSwitchBounds.Deflate(-1.5f);
    private bool _themeSwitchVertical, _themeSwitchLabels;
    private (float System, float Light, float Dark) _themeSwitchWidths;

    private int SelectedMode => string.Equals(_config.ThemeMode, "dark", StringComparison.OrdinalIgnoreCase) ? 2
        : string.Equals(_config.ThemeMode, "light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    private void SelectThemeMode(string id)
    {
        int next = Array.FindIndex(ThemeSegments, segment => segment.Id == id);
        int old = SelectedMode;
        if (next < 0 || next == old) return;
        _config.ThemeMode = Modes[next];
        if (!this.CommitSettings()) return;
        UiSegmentedSwitch.SlideSelection(ref _modeSlide, old, next, UiSegmentedSwitch.ModeSlideDuration);
        NotifyThemeChanged();
        if (_modeSlide.Running) RequestAnimationFrame();
        Invalidate();
    }

    private void DrawThemeSwitch(D2dTarget g, UiRect nav)
    {
        bool rail = nav.Width < 118f;
        float width = rail ? 40f : nav.Width - 16f;
        float height = rail ? 82f : 32f;
        var track = new UiRect(nav.CenterX - width / 2f, nav.Bottom - 12f - height, width, height);
        bool showLabels = nav.Width >= 154f;
        Span<float> fractions = stackalloc float[] { .42f, .29f, .29f };
        if (showLabels)
        {
            float available = width - 2f * UiSegmentedSwitch.Padding;
            float total = 0f;
            for (int i = 0; i < ThemeSegments.Length; ++i)
            {
                var segment = ThemeSegments[i];
                string label = L10n.T(segment.ShortLabelKey ?? segment.LabelKey);
                float textWidth = D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily,
                    11f, 600, available, height, false).Width;
                fractions[i] = MathF.Ceiling(textWidth) + 24f;
                total += fractions[i];
            }
            float spare = MathF.Max(0f, available - total) / ThemeSegments.Length;
            for (int i = 0; i < fractions.Length; ++i)
                fractions[i] = (fractions[i] + spare) / MathF.Max(available, total);
        }
        _themeSwitchBounds = track;
        _themeSwitchVertical = rail;
        _themeSwitchLabels = showLabels;
        _themeSwitchWidths = (fractions[0], fractions[1], fractions[2]);
        DrawThemeSelector(g, registerTargets: true);
    }

    protected override void OnRenderAnimationPatch(D2dTarget g, UiRect patch)
    {
        if (patch == _pageViewport)
        {
            DrawPageMotionPatch(g);
            return;
        }

        DrawMainBackdrop(g, new UiRect(0, 0, WidthDip, HeightDip), 0f);
        if (patch == _navigationPatch || patch == ThemeSwitchPatch) DrawNavigationBackdrop(g, _navigationBounds);
        if (patch == _navigationPatch) DrawNavigationItems(g, registerTargets: false);
        else if (patch == ThemeSwitchPatch) DrawThemeSelector(g, registerTargets: false);
        else if (_activePage is IViewAnimationPatch page) page.RenderAnimationPatch(g, _theme, patch);
    }

    private void DrawThemeSelector(D2dTarget g, bool registerTargets)
    {
        int selected = SelectedMode;
        var (system, light, dark) = _themeSwitchWidths;
        ReadOnlySpan<float> fractions = stackalloc float[] { system, light, dark };
        UiSegmentedSwitch.Draw(g, _theme, _hit, _themeSwitchBounds, ThemeSegments, fractions, selected,
            _modeSlide.Running ? _modeSlide.Value : selected, vertical: _themeSwitchVertical,
            showLabels: _themeSwitchLabels, tooltips: true, registerTargets: registerTargets);
    }
}
