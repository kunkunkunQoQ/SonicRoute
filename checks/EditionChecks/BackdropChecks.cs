using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Product;
using SonicRoute.Native.Product.Views;
using SonicRoute.Native.Ui;

internal static partial class Program
{
    // Opt in separately from offline edition checks. Never switch the input desktop.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(long point);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);

    private delegate uint RunOnDesktop(nint desktop);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateThread(nint security, nuint stack, RunOnDesktop start, nint arg, uint flags, nint tid);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    private static int CheckBackdrops()
    {
        nint desktop = CreateDesktopW($"BackdropChecks-{Guid.NewGuid():N}", 0, 0, 0, 0x1ff, 0);
        if (desktop == 0) throw new System.ComponentModel.Win32Exception();
        Exception? failure = null;
        try
        {
            // Bind before COM creates its hidden window, as in GraphicsProbe.
            RunOnDesktop run = target =>
            {
                try
                {
                    if (!SetThreadDesktop(target)) throw new System.ComponentModel.Win32Exception();
                    using var shell = new NativeApplicationWindow("Backdrop checks", "BackdropChecks", "", trayEnabled: false);
                    TestBackdrops(shell);
                }
                catch (Exception e) { failure = e; }
                return 0;
            };
            nint thread = CreateThread(0, 0, run, desktop, 0, 0);
            if (thread == 0) throw new System.ComponentModel.Win32Exception();
            try
            {
                if (WaitForSingleObject(thread, 30000) != 0) throw new TimeoutException("Backdrop checks timed out");
            }
            finally { GC.KeepAlive(run); CloseHandle(thread); }
        }
        finally { CloseDesktop(desktop); }
        if (failure != null) throw new Exception("Backdrop checks failed", failure);
        Console.WriteLine($"PASS {_checks} backdrop assertions");
        return 0;
    }

    private static T WindowField<T>(LayeredWindow window, string name) =>
        (T)typeof(LayeredWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

    private static bool Hit(LayeredWindow window, int x, int y) =>
        WindowFromPoint((uint)(window.LeftPx + x) | ((long)(window.TopPx + y) << 32)) == window.Handle;

    private static void CheckOpacityDrag(MainWindowShell main, AppConfig cfg, UiRect slider)
    {
        int Point(float x) => ((int)MathF.Round(slider.CenterY * main.DpiScale) << 16)
            | (int)MathF.Round(x * main.DpiScale);
        int start = Point(slider.X + 2);
        SendMessageW(main.Handle, 0x200, 0, start); // Hover before pressing.
        SendMessageW(main.Handle, 0x201, 1, start);
        main.RenderNow();
        Check(cfg.BackgroundOpacity == 0, "pressing the start of the opacity track applies zero");
        SendMessageW(main.Handle, 0x200, 1, Point(slider.X + 3));
        Check(!WindowField<bool>(main, "_paintPending"), "same slider value does not request another frame");
        SendMessageW(main.Handle, 0x200, 1, Point(slider.CenterX));
        Check(cfg.BackgroundOpacity == 50 && WindowField<bool>(main, "_paintPending"),
            "crossing a slider step requests a live preview");
        main.RenderNow();
        SendMessageW(main.Handle, 0x202, 0, Point(slider.CenterX));
        SendMessageW(main.Handle, 0x200, 1, start);
        Check(cfg.BackgroundOpacity == 50, "release ends the opacity drag");
    }

    private static void CheckComboSelection(QuickPanelWindow owner, UiThemePalette theme)
    {
        string? committed = null;
        using var combo = ComboPopupWindow.ShowFor(theme, owner, new UiRect(10, 48, 230, 32),
            [new("a", "Speaker"), new("b", "Headphones"), new("c", "Display")], "a",
            choice => committed = choice.Key);
        int Point(int x, int y) => ((int)(y * combo.DpiScale) << 16) | (int)(x * combo.DpiScale);
        SendMessageW(combo.Handle, 0x200, 0, Point(24, 55)); // Hover over the second row.
        combo.RenderNow();
        var target = WindowField<D2dTarget>(combo, "_target");
        Check(target.Surfaces == theme.ResolveSurfaces(false, combo.AcrylicActive),
            "dropdown resolves its material independently of the panel image");
        if (target.Surfaces != null)
        {
            nint pixels = WindowField<nint>(combo, "_dibPixels");
            int stride = WindowField<int>(combo, "_bufWidthPx");
            int RowPixel(int y) => Marshal.ReadInt32(pixels,
                4 * ((int)(y * combo.DpiScale) * stride + (int)(190 * combo.DpiScale)));
            Check(RowPixel(20) != RowPixel(59) && RowPixel(59) != RowPixel(98),
                "selected, hovered and idle dropdown backgrounds are distinct");
        }
        SendMessageW(combo.Handle, 0x100, 0x28, 0); // Down, then Enter.
        combo.RenderNow();
        Check(committed == null, "hover and keyboard focus do not commit a selection");
        SendMessageW(combo.Handle, 0x100, 0x0d, 0);
        Check(committed == "c", "Enter commits the focused choice");
    }

    // An owner can remain visible at zero opacity until its companion finishes closing.
    private sealed class ClosingPanel(UiThemePalette theme) : LayeredWindow(160, 90, 100, 60)
    {
        protected override bool CanFinishPanelClose => false;
        internal void Open(bool animate) => ShowAnimatedPanel(activate: false, animate: animate);
        protected override void OnRender(D2dTarget target, float width, float height) =>
            DrawPopupSurface(target, theme, width, height, 8f);
    }

    private static void CheckGlassReadability(string mode)
    {
        var cfg = new AppConfig { ThemeMode = mode, AcrylicEnabled = true, Accent = "#00FFFF", HolidayAutoAccent = false };
        int lastAlpha = 0;
        for (int opacity = 0; opacity <= 100; opacity++)
        {
            cfg.BackgroundOpacity = opacity;
            var theme = UiThemePalette.Resolve(cfg);
            var tint = theme.Acrylic ? theme.AcrylicTint : theme.WindowBgAlpha;
            if (tint.A < lastAlpha || (opacity == 0 && tint.A != 1) || (opacity == 100 && tint.A != 255))
                throw new Exception($"{mode} glass alpha {lastAlpha} -> {tint.A} at {opacity}%");
            lastAlpha = tint.A;
            if (opacity is not (14 or 20)) continue;

            foreach (string hex in new[] { "#00FFFF", "#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#F472B6", "#808080" })
            {
                cfg.Accent = hex;
                theme = UiThemePalette.Resolve(cfg);
                var color = theme.AcrylicTint;
                var accent = UiThemePalette.ResolveAccent(hex);
                static bool Ordered(int a, int b, int x, int y) => Math.Sign(a - b) == Math.Sign(x - y);
                int spread = Math.Max(color.R, Math.Max(color.G, color.B)) - Math.Min(color.R, Math.Min(color.G, color.B));
                Check(theme.Accent == accent && color.A == tint.A && theme.OsdFill(true) == color
                    && spread <= 8
                    && Ordered(accent.R, accent.G, color.R, color.G) && Ordered(accent.G, accent.B, color.G, color.B)
                    && Ordered(accent.R, accent.B, color.R, color.B), $"{mode} {opacity}% glass follows {hex}");
                // Model the hardest solid background for each text polarity, independent of DWM.
                var bg = UiColor.Blend(theme.IsDark ? UiColor.White : UiColor.Black, color, color.A / 255d);
                double primary = UiThemePalette.ContrastRatio(theme.TextPrimary, bg);
                double caption = UiThemePalette.ContrastRatio(theme.ResolveSurfaces(false, true)!.Caption, bg);
                double ink = UiThemePalette.ContrastRatio(theme.OsdInk(true).Accent, bg);
                Check(primary >= 4.5 && caption >= 4.5 && ink >= 3,
                    $"{mode} {opacity}% {hex} contrast primary={primary:F2}, caption={caption:F2}, accent={ink:F2}");
            }
        }
    }

    private static void TestBackdrops(NativeApplicationWindow shell)
    {
        var env = CandidateEnvironment.Open();
        Check(env.IsIsolated, "isolated profile");
        using var instance = new ProductInstance(env);
        var cfg = new AppConfig { ThemeMode = "dark", AcrylicEnabled = false, BackgroundOpacity = 0,
            ShowAppPeakMeter = false, QuickPanelShowPhoneAudio = false };
        using var host = new ApplicationHost(env, shell, instance, cfg);
        ThemePageView? page = null;
        using var main = new MainWindowShell(host, cfg, (_, actions) => page = new ThemePageView(actions));
        main.MovePx(10, 10);
        main.Show(activate: false);
        Check(Hit(main, main.WidthPx / 2, main.HeightPx / 2), "zero opacity still receives input on empty space");
        Check(!Hit(main, 0, 0), "rounded corner remains click-through");
        var id = Guid.NewGuid();
        cfg.MainBackgroundImage = id.ToString("N");
        string asset = ThemeBackgroundResources.PathFor(id);
        Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
        using (var source = typeof(ApplicationHost).Assembly.GetManifestResourceStream("SonicRoute.SonicRoute.png")!)
        using (var file = File.Create(asset)) source.CopyTo(file);
        main.NavigateTo(MainNavTab.Theme);
        main.RenderNow();
        Check(typeof(ApplicationHost).GetField("_backgroundResources", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(host) == null, "zero opacity skips background and preview image lookup");
        typeof(ThemePageView).GetMethod("OpenBackgroundCrop", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, null);
        var editor = (BackgroundCropWindow?)typeof(ThemePageView).GetField("_cropWindow", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page);
        Check(editor is { IsVisible: true }, "crop editor can explicitly load the image at zero opacity");
        editor!.CloseWindow();
        UiRect Slider() => (UiRect)typeof(ThemePageView).GetField("_opacitySliderRect", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
        var slider = Slider();
        Check(!slider.IsEmpty, "theme page exposes an opacity slider");
        bool supported = LayeredWindow.AcrylicAvailable;
        Console.WriteLine($"Acrylic support={LayeredWindow.AcrylicSupportStatus}");
        string? originalImage = cfg.MainBackgroundImage;
        cfg.MainBackgroundImage = null;
        foreach (var mode in new[] { "dark", "light" })
        {
            cfg.ThemeMode = mode;
            cfg.AcrylicEnabled = false;
            cfg.BackgroundOpacity = 70;
            host.RefreshViewThemes();
            main.RenderNow();
            var target = WindowField<D2dTarget>(main, "_target");
            var plain = main.Theme.HighContrastScrollInk != null ? null : mode == "dark" ? UiSurfaces.Dark : UiSurfaces.Light;
            Check(!main.AcrylicActive && target.Surfaces == plain && Slider() == slider,
                $"{mode} retains the main surfaces and control layout with blur disabled");
            cfg.AcrylicEnabled = true;
            cfg.BackgroundOpacity = 100;
            host.RefreshViewThemes();
            main.RenderNow();
            Check(!main.AcrylicActive && target.Surfaces == plain && Slider() == slider,
                $"{mode} keeps the same surfaces when fully opaque");
            cfg.BackgroundOpacity = 20;
            host.RefreshViewThemes();
            main.RenderNow();
            if (!supported || main.Theme.HighContrastScrollInk != null)
            {
                Check(target.Surfaces == plain, "unavailable blur keeps the base theme");
                continue;
            }
            Check(main.AcrylicActive && target.Surfaces == (mode == "dark" ? UiSurfaces.DarkGlass : UiSurfaces.LightGlass),
                $"{mode} floating glass follows actual compositor activation");
            CheckGlassReadability(mode);
            var card = (UiRect)typeof(ThemePageView).GetField("_accentCardBounds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            nint pixels = WindowField<nint>(main, "_dibPixels");
            int stride = WindowField<int>(main, "_bufWidthPx");
            int Alpha(float x, float y) => Marshal.ReadByte(pixels,
                4 * ((int)(y * main.DpiScale) * stride + (int)(x * main.DpiScale)) + 3);
            int windowAlpha = Alpha(main.WidthDip * .5f, 14);
            int cardAlpha = Alpha(card.X + 9, card.Y + 35);
            int railAlpha = Alpha(9, card.Y + 35);
            Check(windowAlpha is > 0 and < 190 && cardAlpha > windowAlpha && cardAlpha < 255
                && railAlpha > windowAlpha && railAlpha < 255,
                $"{mode} 20% alpha window={windowAlpha}, card={cardAlpha}, rail={railAlpha}");
        }
        cfg.MainBackgroundImage = originalImage;
        cfg.AcrylicEnabled = false;
        cfg.ThemeMode = "dark";
        cfg.BackgroundOpacity = 0;
        host.RefreshViewThemes();
        main.RenderNow();
        // Provide selection state only. Do not start services, endpoint discovery or hotkeys.
        typeof(ApplicationHost).GetProperty("CurrentApp", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(host, new ProductCurrentApp(host.Audio, host, new FeedbackState()));
        using var panel = new QuickPanelWindow(host, cfg);
        cfg.SharedBackgroundImage = cfg.MainBackgroundImage;
        panel.ApplyConfiguredBounds();
        panel.Show(activate: false);
        panel.ApplyConfiguredBounds();
        var position = (panel.LeftPx, panel.TopPx, panel.WidthPx);
        Check(Hit(panel, panel.WidthPx / 2, 2), "transparent quick panel retains resize grip");
        using var popup = new OutputVolumesPopupWindow(host, cfg, _ => { }, () => { });
        popup.Show(activate: false);
        foreach (bool enabled in new[] { false, true })
        {
            cfg.AcrylicEnabled = enabled;
            cfg.ThemeMode = enabled ? "light" : "dark";
            bool active = enabled && supported && main.Theme.HighContrastScrollInk == null;
            foreach (int opacity in new[] { 85, 100, 0, 85 })
            {
                cfg.BackgroundOpacity = opacity;
                host.RefreshViewThemes();
                main.RenderNow();
                panel.RenderNow();
                popup.RenderNow();
                bool blur = active && opacity < 100;
                Check(main.AcrylicActive == blur && panel.AcrylicActive == blur && popup.AcrylicActive == blur,
                    $"main, panel and popup agree at {opacity}% with acrylic={enabled}");
                Check(Slider() == slider && position == (panel.LeftPx, panel.TopPx, panel.WidthPx),
                    "slider and panel stay anchored");
                Check(WindowField<D2dTarget>(main, "_target").HasCustomBackdrop == (blur || opacity > 0),
                    "main background matches the requested opacity");
                var expected = main.Theme.HighContrastScrollInk != null ? null
                    : opacity > 0 ? (enabled ? UiSurfaces.LightImage : UiSurfaces.DarkImage)
                    : blur ? UiSurfaces.LightGlass : enabled ? UiSurfaces.Light : UiSurfaces.Dark;
                Check(WindowField<D2dTarget>(main, "_target").Surfaces == expected,
                    "image, glass and plain backgrounds select the matching main material");
                Check(WindowField<D2dTarget>(panel, "_target").Surfaces == expected,
                    "shared image and plain backgrounds use the same material rules as the main window");
                var independent = main.Theme.HighContrastScrollInk != null ? null
                    : blur ? UiSurfaces.LightGlass : enabled ? UiSurfaces.Light : UiSurfaces.Dark;
                Check(WindowField<D2dTarget>(popup, "_target").Surfaces == independent,
                    "unattached output popup resolves its own background without the shared image");
                Check(WindowField<D2dTarget>(panel, "_target").HasCustomBackdrop == (blur || opacity > 0),
                    "shared background matches the requested opacity");
            }
            CheckComboSelection(panel, main.Theme);
            CheckOpacityDrag(main, cfg, slider);
            var originalBounds = (panel.TopPx, panel.HeightPx);
            SendMessageW(panel.Handle, 0x201, 1, (2 << 16) | (panel.WidthPx / 2)); // WM_LBUTTONDOWN, top grip
            Check(!active || WindowField<int>(panel, "_acrylicAccentState") == 3, "resize uses lightweight blur");
            panel.SetBoundsPx(panel.LeftPx, panel.TopPx - 8, panel.WidthDip, panel.HeightDip + 8);
            panel.ReleasePointerCapture();
            Check(originalBounds == (panel.TopPx, panel.HeightPx) && (!active || WindowField<int>(panel, "_acrylicAccentState") == 4),
                "cancelled resize restores panel bounds and material");
            panel.HideImmediately();
            popup.HideImmediately();
            ShowWindow(main.Handle, 3);
            Check(main.IsMaximized && (!active || WindowField<int>(main, "_acrylicCornerPref") == 1), "maximized window has square corners");
            ShowWindow(main.Handle, 9);
            Check(!main.IsMaximized && (!active || WindowField<int>(main, "_acrylicCornerPref") == 2), "restore returns rounded corners");
            ShowWindow(main.Handle, 6);
            LayeredWindow.ReleaseMinimizedGraphics();
            Check(main.IsMinimized && !main.AcrylicActive && WindowField<nint>(main, "_memDc") == 0,
                "minimized window releases graphics and blur");
            ShowWindow(main.Handle, 9);
            Check(main.IsVisible && main.AcrylicActive == active && WindowField<nint>(main, "_memDc") != 0,
                "restore recreates graphics and applies current policy");
            panel.Show(activate: false);
            popup.Show(activate: false);
            using var osd = new OsdWindow(cfg, () => { });
            osd.ShowOsd(shell.Handle, "Test", "55%", volume: 55);
            Check(osd.AcrylicActive == active, "OSD has expected initial material");
            Check(WindowField<D2dTarget>(osd, "_target").Surfaces == main.Theme.ResolveSurfaces(false, active),
                "OSD follows the window material without inheriting images");
            osd.FadeTo(0, 1000, osd.Hide);
            long start = (long)typeof(OsdWindow).GetField("_fadeStart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(osd)!;
            int generation = WindowField<int>(osd, "_renderGeneration");
            osd.AdvanceFrame(start + Stopwatch.Frequency / 2);
            Check(osd.CurrentAlpha is > 0 and < 255 && WindowField<int>(osd, "_renderGeneration") == generation,
                "OSD fade alone does not rerender content");
            osd.Invalidate();
            osd.AdvanceFrame(start + Stopwatch.Frequency * 99 / 100);
            Check(osd.CurrentAlpha is > 0 and < 20 && !osd.AcrylicActive, "redraw during fade-out cannot re-enable blur");
            osd.FadeTo(255, 100);
            osd.AdvanceFrame(Stopwatch.GetTimestamp() + Stopwatch.Frequency);
            Check(osd.CurrentAlpha == 255 && osd.AcrylicActive == active && osd.IsVisible, "reversed fade restores material");
            osd.FadeTo(0, 100, osd.Hide);
            osd.AdvanceFrame(Stopwatch.GetTimestamp() + Stopwatch.Frequency);
            Check(!osd.IsVisible && osd.NextFrame == 0, "OSD fade stops when hidden");
            if (LayeredWindow.ClientAreaAnimationsEnabled())
            {
                using var closing = new ClosingPanel(main.Theme);
                closing.Open(false);
                closing.Hide();
                closing.AdvanceFrame(Stopwatch.GetTimestamp() + Stopwatch.Frequency);
                Check(closing.IsPanelClosing && !closing.AcrylicActive, "owner waiting for companion releases blur");
                closing.Open(true);
                closing.AdvanceFrame(Stopwatch.GetTimestamp() + Stopwatch.Frequency);
                Check(closing.IsPanelOpen && closing.AcrylicActive == active && closing.NextFrame == 0,
                    "reopening a closing panel restores material and stops the clock");
            }
        }
        Check(!LayeredWindow.RefreshAcrylicAvailability(true), "unchanged power state skips theme refresh");
        var cache = typeof(LayeredWindow).GetField("_acrylicStatus", Hidden)!;
        foreach (var reason in new[] { AcrylicUnavailableReason.BatterySaver, AcrylicUnavailableReason.TransparencyOff,
            AcrylicUnavailableReason.RemoteSession, AcrylicUnavailableReason.UnsupportedOs })
        {
            cache.SetValue(null, reason);
            host.RefreshViewThemes();
            main.RenderNow();
            panel.RenderNow();
            popup.RenderNow();
            Check(!main.AcrylicActive && !panel.AcrylicActive && !popup.AcrylicActive
                && main.GetAcrylicInactiveReason(cfg, main.Theme) == (main.Theme.HighContrastScrollInk == null
                    ? reason : AcrylicUnavailableReason.HighContrast), $"simulated {reason} fallback and hint");
        }
        var contrast = new UiThemePalette { HighContrastScrollInk = UiColor.White };
        Check(contrast.ResolveSurfaces(true, true) == null, "high contrast bypasses the built-in materials");
        Check(main.GetAcrylicInactiveReason(cfg, contrast) == AcrylicUnavailableReason.HighContrast,
            "high contrast supersedes compositor support");
        typeof(ApplicationHost).GetMethod("OnSignal", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(host, [new ShellSignal(ShellSignalKind.Power, 0x8013)]);
        main.RenderNow();
        Check(main.AcrylicActive == (supported && main.Theme.HighContrastScrollInk == null),
            "power signal invalidates cached support and restores the material");
        Check(LayeredWindow.AlignAcrylicRadius(0f, true) == 0f && LayeredWindow.AlignAcrylicRadius(5f, true) == 4f
            && LayeredWindow.AlignAcrylicRadius(12f, true) == 8f && LayeredWindow.AlignAcrylicRadius(12f, false) == 12f,
            "square, small and large corners follow active material");
    }
}
