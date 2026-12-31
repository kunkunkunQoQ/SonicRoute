using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using SonicRoute.Native.Product;
using SonicRoute.Core;

namespace SonicRoute.Native.Ui;

internal readonly record struct UiColor(byte R, byte G, byte B, byte A = 255)
{
    public static UiColor Transparent => new(0, 0, 0, 0);
    public static UiColor Black => new(0, 0, 0, 255);
    public static UiColor White => new(255, 255, 255, 255);

    public static UiColor FromRgb(byte r, byte g, byte b) => new(r, g, b, 255);
    public UiColor WithAlpha(byte alpha) => new(R, G, B, alpha);

    public UiColor WithAlphaFraction(float factor)
    {
        byte a = (byte)Math.Clamp((int)MathF.Round(A * Math.Clamp(factor, 0f, 1f)), 0, 255);
        return new(R, G, B, a);
    }

    public static UiColor Blend(UiColor a, UiColor b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        byte C(byte x, byte y) => (byte)Math.Clamp((int)Math.Round(x * (1.0 - t) + y * t), 0, 255);
        return new(C(a.R, b.R), C(a.G, b.G), C(a.B, b.B), C(a.A, b.A));
    }

    public static bool TryParseHex(string? text, out UiColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            color = new((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF), 255);
            return true;
        }
        if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
        {
            color = new((byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF), (byte)(argb & 0xFF), (byte)((argb >> 24) & 0xFF));
            return true;
        }
        return false;
    }

    public string ToHexRgb() => $"#{R:X2}{G:X2}{B:X2}";
}

internal readonly record struct UiPoint(float X, float Y);
internal readonly record struct UiCubicSegment(float X0, float Y0, float Cx1, float Cy1, float Cx2, float Cy2, float X1, float Y1);

internal readonly record struct UiRect(float X, float Y, float Width, float Height)
{
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float CenterX => X + Width * 0.5f;
    public float CenterY => Y + Height * 0.5f;
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public bool Contains(float px, float py) =>
        px >= X && py >= Y && px < Right && py < Bottom;

    public UiRect Deflate(float all) => Deflate(all, all, all, all);

    public UiRect Deflate(float horizontal, float vertical) =>
        Deflate(horizontal, vertical, horizontal, vertical);

    public UiRect Deflate(float left, float top, float right, float bottom) =>
        new(X + left, Y + top, MathF.Max(0f, Width - left - right), MathF.Max(0f, Height - top - bottom));

    public UiRect Offset(float dx, float dy) => new(X + dx, Y + dy, Width, Height);
}

internal readonly struct D2dColorF
{
    public readonly float R, G, B, A;
    public D2dColorF(UiColor c)
    {
        R = c.R / 255f;
        G = c.G / 255f;
        B = c.B / 255f;
        A = c.A / 255f;
    }
}

/// <summary>
/// Theme tokens preserve the v1.36 desktop palette.
/// </summary>
internal sealed class UiThemePalette
{
    public bool IsDark { get; init; }
    public int OpacityPercent { get; init; }
    internal bool Acrylic { get; init; }
    internal float AcrylicOpacity { get; init; }
    internal float PopupAcrylicOpacity => Acrylic ? float.Lerp(IsDark ? 0.60f : 0.68f, 1f, AcrylicOpacity) : 1f;
    private bool UseBuiltInSurfaces { get; init; }
    private const float GlassVeil = .64f;
    internal UiColor AcrylicTint { get; private init; }
    private UiColor GlassPopup { get; init; }

    private static UiColor GlassBase(bool dark, UiColor accent)
    {
        // Keep the wash subtle on large surfaces. Even saturated accents shift
        // a channel by at most four levels, and greys introduce no hue.
        int min = Math.Min(accent.R, Math.Min(accent.G, accent.B));
        int max = Math.Max(accent.R, Math.Max(accent.G, accent.B));
        int mid = (min + max) / 2;
        int neutral = dark ? 15 : 243;
        byte Channel(byte value) => (byte)(neutral + (value - mid) / 30);
        return new(Channel(accent.R), Channel(accent.G), Channel(accent.B));
    }

    internal UiSurfaces? ResolveSurfaces(bool image, bool blur)
    {
        if (!UseBuiltInSurfaces) return null;
        if (image) return IsDark ? UiSurfaces.DarkImage : UiSurfaces.LightImage;
        if (blur) return IsDark ? UiSurfaces.DarkGlass : UiSurfaces.LightGlass;
        return IsDark ? UiSurfaces.Dark : UiSurfaces.Light;
    }

    // Windows can share a palette but have different images and compositor state.
    // Menus and floating tools must obscure the content underneath.
    internal UiColor FloatingFill(D2dTarget g) => g.Surfaces is { IsGlass: true }
        ? GlassPopup : g.Surfaces?.CardTop.WithAlpha(255) ?? SurfaceBg;
    internal UiColor OsdFill(bool blur) => UseBuiltInSurfaces
        ? (blur ? AcrylicTint : WindowBgAlpha)
        : (blur ? SurfaceBg.WithAlphaFraction(AcrylicOpacity) : SurfaceBgAlpha);
    internal UiColor Selection(D2dTarget g) => g.Surfaces is { } s ? NavSelected.WithAlpha(s.SelectionAlpha) : NavSelected;
    internal UiColor SelectionInk(D2dTarget g) => g.Surfaces is { } s ? OsdInk(s.IsGlass).Accent : Accent;
    internal UiColor Field(D2dTarget g) => g.Surfaces?.Field ?? SurfaceBg;
    internal UiColor Inset(D2dTarget g) => g.Surfaces?.Inset ?? SurfaceAlt;
    internal UiColor PanelInset(D2dTarget g) => g.Surfaces?.Inset ?? SurfaceBgAlpha;
    internal UiColor Edge(D2dTarget g) => g.Surfaces?.Edge ?? Border;
    internal UiColor Rule(D2dTarget g) => g.Surfaces?.Rule ?? Border;
    internal UiColor Track(D2dTarget g) => g.Surfaces?.Track ?? SliderBg;
    internal UiColor Caption(D2dTarget g) => g.Surfaces?.Caption ?? (g.HasCustomBackdrop ? BackdropSecondaryText : TextSecondary);
    public UiColor WindowBg { get; init; }
    public UiColor WindowBgAlpha { get; init; }
    public UiColor SurfaceBg { get; init; }
    public UiColor SurfaceBgAlpha { get; init; }
    public UiColor SurfaceAlt { get; init; }
    public UiColor SurfaceCard { get; init; }
    public UiColor TextPrimary { get; init; }
    public UiColor TextSecondary { get; init; }
    internal UiColor BackdropSecondaryText { get; init; }
    public UiColor Border { get; init; }
    public UiColor NavHover { get; init; }
    public UiColor NavSelected { get; init; }
    public UiColor SliderBg { get; init; }
    public UiColor? HighContrastScrollInk { get; init; }
    public UiColor HighContrastScrollHighlight { get; init; }
    public UiColor Overlay { get; init; }

    public UiColor Accent { get; init; }
    public UiColor AccentHover { get; init; }
    public UiColor AccentPressed { get; init; }
    public UiColor AccentDisabled { get; init; }
    public UiColor AccentPeak { get; init; }
    public UiColor AccentInverse { get; init; }
    public UiColor OnAccent { get; init; }
    public UiColor AccentIconInk { get; init; }

    public UiColor Success { get; init; }
    public UiColor Fail { get; init; }
    public UiColor DeviceNativeBg { get; init; }
    public UiColor DeviceNativeFg { get; init; }
    public UiColor DeviceMirrorBorder { get; init; }
    private (UiColor Title, UiColor Accent) PlainInk { get; init; }
    private (UiColor Title, UiColor Accent) GlassInk { get; init; }
    internal (UiColor Title, UiColor Accent) OsdInk(bool blur) => blur ? GlassInk : PlainInk;
    public UiColor OsdTitle { get; init; }

    public static UiThemePalette Resolve(AppConfig cfg)
    {
        bool dark = IsDarkTheme(cfg.ThemeMode);
        var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        bool useContrast = SystemParametersInfoW(0x0042 /* SPI_GETHIGHCONTRAST */, contrast.Size, ref contrast, 0)
            && (contrast.Flags & 1) != 0;
        UiColor accentColor = ResolveAccent(cfg.Accent);
#if SONICROUTE_HOLIDAYS
        if (!useContrast && cfg.HolidayEasterEggsEnabled && cfg.HolidayAutoAccent)
        {
            var holiday = Holidays.HolidayCalendar.Resolve(cfg);
            if (holiday != Holidays.HolidayId.None)
            {
                var spec = Holidays.HolidayCatalog.Get(holiday);
                accentColor = dark ? spec.DarkAccent : spec.LightAccent;
            }
        }
#endif
        var skin = useContrast ? null : PluginSkin.Current;
        if (skin != null) accentColor = skin.Color("accent", accentColor);
        int opacity = skin?.Opacity ?? Math.Clamp(cfg.BackgroundOpacity, 0, 100);
        byte alpha = (byte)(255 * opacity / 100);
        bool acrylic = cfg.AcrylicEnabled && opacity < 100 && !useContrast && LayeredWindow.AcrylicAvailable;
        float baseTint = dark ? 0.54f : 0.68f;
        float p = opacity * 0.01f;
        float p2 = p * p;
        float p4 = p2 * p2;
        bool builtIn = !useContrast && skin == null;
        float acrylicOpacity = p * baseTint + (1f - baseTint) * (p4 * p4);
        if (acrylic && builtIn)
        {
            float q = 1f - p, q2 = q * q, q4 = q2 * q2;
            float q8 = q4 * q4, q16 = q8 * q8;
            float veil = dark ? .44f : .54f;
            float original = veil * (1f - q8) + (.74f - veil) * p + .26f * p4 * p4;
            // Text can sit directly over a white or black window. Ramp up from
            // clear without a hard cutoff, then rejoin the existing upper curve.
            float readable = GlassVeil * (1f - q16 * q16) + .11f * p;
            acrylicOpacity = MathF.Max(original, readable);
        }

        UiColor hover = UiColor.Blend(accentColor, dark ? UiColor.White : UiColor.Black, dark ? 0.14 : 0.10);
        UiColor pressed = UiColor.Blend(accentColor, dark ? UiColor.Black : UiColor.White, 0.12);
        UiColor disabled = UiColor.Blend(accentColor, UiColor.FromRgb(128, 128, 128), 0.55);

        int accentBrightness = (accentColor.R * 299 + accentColor.G * 587 + accentColor.B * 114) / 1000;
        bool nearExtreme = dark ? accentBrightness >= 220 : accentBrightness <= 40;
        UiColor peakTarget = dark
            ? (nearExtreme ? UiColor.Black : UiColor.White)
            : (nearExtreme ? UiColor.White : UiColor.Black);
        UiColor peak = UiColor.Blend(accentColor, peakTarget, nearExtreme ? 0.60 : (dark ? 0.82 : 0.68));

        UiColor windowBg = dark ? UiColor.FromRgb(0x1E, 0x1E, 0x1E) : UiColor.FromRgb(0xF7, 0xF8, 0xFA);
        UiColor surfaceBg = dark ? UiColor.FromRgb(0x2B, 0x2B, 0x2B) : UiColor.FromRgb(0xFF, 0xFF, 0xFF);
        UiColor surfaceAlt = dark ? UiColor.FromRgb(0x25, 0x25, 0x25) : UiColor.FromRgb(0xF1, 0xF3, 0xF6);
        UiColor textPrimary = dark ? UiColor.FromRgb(0xF3, 0xF4, 0xF6) : UiColor.FromRgb(0x1F, 0x29, 0x37);
        UiColor textSecondary = dark ? UiColor.FromRgb(0x9C, 0xA3, 0xAF) : UiColor.FromRgb(0x6B, 0x72, 0x80);
        UiColor border = dark ? UiColor.FromRgb(0x3C, 0x3C, 0x3C) : UiColor.FromRgb(0xE5, 0xE7, 0xEB);
        UiColor navHover = dark ? UiColor.FromRgb(0x33, 0x33, 0x33) : UiColor.FromRgb(0xED, 0xF0, 0xF5);
        UiColor navSelected = dark
            ? UiColor.Blend(accentColor, UiColor.Black, 0.70)
            : UiColor.Blend(accentColor, UiColor.White, 0.86);
        UiColor sliderBg = dark ? UiColor.FromRgb(0x4B, 0x4B, 0x4B) : UiColor.FromRgb(0xD8, 0xDC, 0xE2);
        UiColor overlay = dark
            ? UiColor.Blend(accentColor, UiColor.Black, 0.78)
            : UiColor.Blend(accentColor, UiColor.White, 0.90);
        UiColor surfaceCard = dark ? UiColor.FromRgb(0x23, 0x23, 0x23) : UiColor.FromRgb(0xFA, 0xFB, 0xFC);

        if (skin != null)
        {
            windowBg = skin.Color("surface.window", windowBg);
            surfaceBg = skin.Color("surface.bg", surfaceBg);
            surfaceAlt = skin.Color("surface.alt", surfaceAlt);
            surfaceCard = skin.Color("surface.card", surfaceCard);
            textPrimary = skin.Color("text.primary", textPrimary);
            textSecondary = skin.Color("text.secondary", textSecondary);
            border = skin.Color("border", border);
            hover = skin.Color("accent.hover", hover);
            pressed = skin.Color("accent.pressed", pressed);
            disabled = skin.Color("accent.disabled", disabled);
            peak = skin.Color("accent.peak", peak);
            navHover = skin.Color("nav.hover", navHover);
            navSelected = skin.Color("nav.selected", navSelected);
            sliderBg = skin.Color("slider.bg", sliderBg);
            overlay = skin.Color("overlay", overlay);
        }
        UiColor osdBg = surfaceBg;
        bool osdDark = Luminance(osdBg) < .179;
        UiColor osdTitle = UiColor.Blend(textPrimary, osdBg, 0.18);
        if (ContrastRatio(osdTitle, osdBg) < 4.5) osdTitle = osdDark ? UiColor.White : UiColor.Black;
        var plainInk = ComputeOsdInk(accentColor, osdBg, osdDark);
        var glassInk = plainInk;
        UiColor glassBase = windowBg, glassPopup = surfaceBg;
        if (acrylic && builtIn)
        {
            glassBase = GlassBase(dark, accentColor);
            var glass = dark ? UiSurfaces.DarkGlass : UiSurfaces.LightGlass;
            glassPopup = UiColor.Blend(glass.CardTop.WithAlpha(255), glassBase, .60);
            // Bound the background contrast without reading the desktop. At the
            // clear end keep the same foreground polarity as the selected theme.
            var backdrop = UiColor.Blend(dark ? UiColor.White : UiColor.Black, glassBase,
                MathF.Max(GlassVeil, acrylicOpacity));
            glassInk = ComputeOsdInk(plainInk.Accent, backdrop, dark);
        }
        acrylicOpacity = acrylic ? MathF.Max(1f / 255f, acrylicOpacity) : 0f;

        UiColor deviceNativeBg = dark
            ? UiColor.Blend(accentColor, UiColor.Black, 0.54)
            : UiColor.Blend(accentColor, UiColor.White, 0.75);
        UiColor darkInk = UiColor.FromRgb(0x11, 0x18, 0x27);
        UiColor deviceNativeFg = ContrastRatio(deviceNativeBg, textPrimary) >= 4.5 ? textPrimary
            : ContrastRatio(deviceNativeBg, darkInk) >= 4.5 ? darkInk
            : Luminance(deviceNativeBg) > 0.179 ? UiColor.Black : UiColor.White;
        UiColor deviceMirrorBorder = dark
            ? UiColor.Blend(accentColor, UiColor.Black, 0.45)
            : UiColor.Blend(accentColor, UiColor.White, 0.65);

        return new UiThemePalette
        {
            IsDark = dark,
            OpacityPercent = opacity,
            Acrylic = acrylic,
            UseBuiltInSurfaces = builtIn,
            AcrylicOpacity = acrylicOpacity,
            AcrylicTint = glassBase.WithAlphaFraction(acrylicOpacity),
            GlassPopup = glassPopup,
            WindowBg = windowBg,
            WindowBgAlpha = windowBg.WithAlpha(alpha),
            SurfaceBg = surfaceBg,
            SurfaceBgAlpha = surfaceBg.WithAlpha(alpha),
            SurfaceAlt = surfaceAlt,
            SurfaceCard = surfaceCard,
            TextPrimary = textPrimary,
            TextSecondary = textSecondary,
            BackdropSecondaryText = UiColor.Blend(textSecondary, textPrimary, .60),
            Border = border,
            NavHover = navHover,
            NavSelected = navSelected,
            SliderBg = sliderBg,
            HighContrastScrollInk = useContrast ? SystemColor(18 /* COLOR_BTNTEXT */) : null,
            HighContrastScrollHighlight = useContrast ? SystemColor(13 /* COLOR_HIGHLIGHT */) : default,
            Overlay = overlay,
            Accent = accentColor,
            AccentHover = hover,
            AccentPressed = pressed,
            AccentDisabled = disabled,
            AccentPeak = peak,
            AccentInverse = UiColor.FromRgb((byte)(255 - accentColor.R), (byte)(255 - accentColor.G), (byte)(255 - accentColor.B)),
            OnAccent = skin?.Color("text.onAccent", Luminance(accentColor) > .179 ? UiColor.Black : UiColor.White) ?? UiColor.White,
            AccentIconInk = skin?.Color("accent.iconInk", skin.Color("text.onAccent", Luminance(accentColor) > 0.179 ? UiColor.Black : UiColor.White))
                ?? (Luminance(accentColor) > 0.179 ? UiColor.Black : UiColor.White),
            Success = skin?.Colors.TryGetValue("success", out var success) == true ? success : UiColor.FromRgb(0x16, 0xA3, 0x4A),
            Fail = skin?.Colors.TryGetValue("fail", out var fail) == true ? fail : UiColor.FromRgb(0xDC, 0x26, 0x26),
            DeviceNativeBg = deviceNativeBg,
            DeviceNativeFg = deviceNativeFg,
            DeviceMirrorBorder = deviceMirrorBorder,
            PlainInk = plainInk,
            GlassInk = glassInk,
            OsdTitle = osdTitle,
        };
    }

    public static bool IsDarkTheme(string? mode)
    {
        if (string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast { public uint Size, Flags; public nint Scheme; }
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrast value, uint flags);
    [DllImport("user32.dll")] private static extern uint GetSysColor(int index);
    private static UiColor SystemColor(int index)
    {
        uint rgb = GetSysColor(index);
        return UiColor.FromRgb((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
    }

    public static UiColor ResolveAccent(string? accent)
    {
        if (UiColor.TryParseHex(accent, out var custom)) return custom.WithAlpha(255);
        return (accent ?? "").ToLowerInvariant() switch
        {
            "green" => UiColor.FromRgb(0x22, 0xC5, 0x5E),
            "purple" => UiColor.FromRgb(0xEC, 0x48, 0x99),
            _ => UiColor.FromRgb(0x2F, 0x80, 0xED),
        };
    }

    internal static double Luminance(UiColor c)
    {
        static double Lin(byte ch)
        {
            double v = ch / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    internal static double ContrastRatio(UiColor a, UiColor b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static (UiColor Title, UiColor Accent) ComputeOsdInk(UiColor accent, UiColor bg, bool dark)
    {
        UiColor foreground = dark ? UiColor.White : UiColor.Black;
        double bgL = Luminance(bg);
        UiColor res = accent;
        for (int i = 0; i <= 10; i++)
        {
            double l = Luminance(res);
            if ((Math.Max(l, bgL) + 0.05) / (Math.Min(l, bgL) + 0.05) >= 3.0) break;
            res = UiColor.Blend(accent, foreground, Math.Min(1.0, (i + 1) / 10.0));
        }
        return (UiColor.Blend(res, foreground, .30), res);
    }
}

/// <summary>
/// Exact WPF 1.36 DIP layout constants extracted from MainWindow.xaml, QuickPanelModernWindow.xaml,
/// PhoneAudioWindow.xaml, and App.xaml.
/// </summary>
internal static class UiMetrics
{
    public const string FontFamily = "Segoe UI";
    public const string MonoFontFamily = "Consolas";

    public const float MainDefaultWidth = 920f;
    public const float MainDefaultHeight = 620f;
    public const float MainMinWidth = 780f;
    public const float MainMinHeight = 540f;
    public static float MainCornerRadius => PluginSkin.Current?.Radius ?? 10f;
    public const float TitleBarHeight = 42f;
    public const float NavExpandedWidth = 196f;
    public const float NavCollapsedWidth = 64f;
    public const float NavItemHeight = 40f;
    internal static float ControlRadius(float fallback) => PluginSkin.Current?.Radius ?? fallback;
    public static float NavItemRadius => ControlRadius(8f);
    public const float NavFontSize = 13.5f;
    public const float MainContentPaddingH = 22f;
    public const float MainContentPaddingTop = 10f;
    public const float MainContentPaddingBottom = 20f;

    public const float QuickPanelSurfaceWidth = 366f;
    public static float QuickPanelCornerRadius => ControlRadius(12f);
    public const float QuickPanelMinHeight = 350f;
    public const float QuickPanelMaxHeight = 850f;
    public const float QuickPanelCompactRowHeight = 38f;
    public const float QuickPanelFullRowHeight = 54f;
    public const float OutputPopupWidth = 366f;
    public const float OutputPopupHeaderHeight = 58f;
    public const float OutputPopupRowHeight = 64f;

    public const float PhoneCompanionWidth = 235f;
    public const float PhoneCompanionGap = 6f;

    public const float ScrollBarWidth = 14f;
    public const float ScrollThumbWidth = 6f;
    public const float ScrollThumbHoverWidth = 8f;
    public const float ScrollThumbRadius = 4f;

    public static float MenuCornerRadius => ControlRadius(6f);
    public const float MenuItemHeight = 32f;
    public static float ComboCornerRadius => ControlRadius(8f);
    public static float CardCornerRadius => ControlRadius(10f);
    public static float ButtonCornerRadius => ControlRadius(6f);
}
