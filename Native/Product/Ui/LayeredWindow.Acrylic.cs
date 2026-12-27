using System.Runtime.InteropServices;
using Microsoft.Win32;
using SonicRoute.Core;
using SonicRoute.Native.Product;

namespace SonicRoute.Native.Ui;

internal enum AcrylicUnavailableReason
{
    None,
    UnsupportedOs,
    TransparencyOff,
    BatterySaver,
    RemoteSession,
    HighContrast,
    OpaqueOpacity,
    ApplyFailed,
}

internal abstract unsafe partial class LayeredWindow
{
    // The system transient backdrop turns solid on the non-activating companion windows.
    // Probe the optional accent policy at runtime and keep ULW as the only presenter.
    private const int WcaAccentPolicy = 19, AccentBlurBehind = 3, AccentAcrylic = 4;
    private const uint DwmCornerPreference = 33, DwmBorderColor = 34;
    private const int DwmCornerDefault = 0, DwmCornerDoNotRound = 1, DwmCornerRound = 2, DwmCornerRoundSmall = 3;
    private const int SmRemoteSession = 0x1000;
    private static delegate* unmanaged[Stdcall]<nint, CompositionAttribute*, int> _setComposition;
    private static AcrylicUnavailableReason? _acrylicStatus;
    private int _acrylicAccentState;
    private int _acrylicCornerPref;
    private bool _acrylicInteractiveMotion;
    internal bool AcrylicActive => _acrylicAccentState != 0;
    private UiThemePalette? _failedAcrylicTheme;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { internal int State, Flags, Color, Animation; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionAttribute { internal int Attribute; internal AccentPolicy* Value; internal nuint Size; }

    internal static void ResetAcrylicAvailability() => _acrylicStatus = null;
    internal static AcrylicUnavailableReason AcrylicSupportStatus => _acrylicStatus ??= CheckAcrylicSupport();
    internal static bool AcrylicAvailable => AcrylicSupportStatus == AcrylicUnavailableReason.None;

    internal static bool RefreshAcrylicAvailability(bool enabled)
    {
        var previous = _acrylicStatus;
        ResetAcrylicAvailability();
        // Hidden and minimized windows resolve a fresh theme on show or restore.
        return enabled && HasDrawingWindows() && AcrylicSupportStatus != previous;
    }

    internal AcrylicUnavailableReason GetAcrylicInactiveReason(AppConfig cfg, UiThemePalette theme)
    {
        if (!cfg.AcrylicEnabled) return AcrylicUnavailableReason.None;
        if (theme.HighContrastScrollInk != null) return AcrylicUnavailableReason.HighContrast;
        var support = AcrylicSupportStatus;
        if (support != AcrylicUnavailableReason.None) return support;
        if (theme.OpacityPercent >= 100) return AcrylicUnavailableReason.OpaqueOpacity;
        return !AcrylicActive && ReferenceEquals(theme, _failedAcrylicTheme)
            ? AcrylicUnavailableReason.ApplyFailed : AcrylicUnavailableReason.None;
    }

    internal static float AlignAcrylicRadius(float desiredRadius, bool acrylic)
    {
        if (!acrylic) return desiredRadius;
        if (desiredRadius <= 1f) return 0f;
        return desiredRadius <= 5.5f ? 4f : 8f;
    }

    private static int CornerPreferenceFor(float desiredRadius)
    {
        // Maximizable windows already pass zero for their square maximized surface.
        if (desiredRadius <= 1f) return DwmCornerDoNotRound;
        return desiredRadius <= 5.5f ? DwmCornerRoundSmall : DwmCornerRound;
    }

    private static AcrylicUnavailableReason CheckAcrylicSupport()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return AcrylicUnavailableReason.UnsupportedOs;
        if (GetSystemMetrics(SmRemoteSession) != 0) return AcrylicUnavailableReason.RemoteSession;
        if (_setComposition == null)
        {
            nint module = GetModuleHandleW("user32.dll");
            if (module == 0 || !NativeLibrary.TryGetExport(module, "SetWindowCompositionAttribute", out nint proc))
                return AcrylicUnavailableReason.UnsupportedOs;
            _setComposition = (delegate* unmanaged[Stdcall]<nint, CompositionAttribute*, int>)proc;
        }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("EnableTransparency") is 0) return AcrylicUnavailableReason.TransparencyOff;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return AcrylicUnavailableReason.TransparencyOff;
        }
        if (GetSystemPowerStatus(out var status) && status.Saver != 0)
            return AcrylicUnavailableReason.BatterySaver;
        return AcrylicUnavailableReason.None;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { internal byte AC, Flags, Percent, Saver; internal uint Remaining, Full; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private bool IsAcrylicMotionDegraded => IsInSizeMove || _acrylicInteractiveMotion;

    protected void SetAcrylicInteractiveMotion(bool active)
    {
        if (_acrylicInteractiveMotion == active) return;
        _acrylicInteractiveMotion = active;
        SyncAcrylicMotion();
    }

    private void SyncAcrylicMotion()
    {
        if (_failedAcrylicTheme != null)
        {
            _failedAcrylicTheme = null;
            Invalidate();
        }
        if (!AcrylicActive || Handle == 0) return;
        int targetState = IsAcrylicMotionDegraded ? AccentBlurBehind : AccentAcrylic;
        if (_acrylicAccentState != targetState)
            ApplyAcrylicPolicy(targetState, _acrylicCornerPref);
    }

    protected bool ApplyAcrylic(UiThemePalette theme, float cornerRadius)
    {
        // Stop blurring behind fully opaque surfaces across all windows to save DWM bandwidth.
        bool enable = theme.Acrylic && _frameAlpha >= MinBlurAlpha;
        if (!enable)
        {
            if (AcrylicActive || _failedAcrylicTheme != null) ReleaseAcrylic();
            return false;
        }
        if (Handle != 0 && !ReferenceEquals(theme, _failedAcrylicTheme))
        {
            int targetState = IsAcrylicMotionDegraded ? AccentBlurBehind : AccentAcrylic;
            int targetCorners = CornerPreferenceFor(cornerRadius);
            if (_acrylicAccentState != targetState || _acrylicCornerPref != targetCorners)
            {
                if (!ApplyAcrylicPolicy(targetState, targetCorners))
                    _failedAcrylicTheme = theme;
            }
        }
        return AcrylicActive;
    }

    private bool ApplyAcrylicPolicy(int state, int corners)
    {
        if (_acrylicAccentState != state)
        {
            // A minimal nonzero tint selects backdrop blur while Direct2D supplies theme tint and opacity.
            // During interactive drag/resize, downgrade to lightweight BlurBehind to avoid SWCA lag.
            AccentPolicy policy = state == AccentAcrylic
                ? new() { State = AccentAcrylic, Color = 0x01000000 }
                : new() { State = state };
            var data = new CompositionAttribute { Attribute = WcaAccentPolicy, Value = &policy, Size = (nuint)sizeof(AccentPolicy) };
            if (_setComposition == null || _setComposition(Handle, &data) == 0) return false;
            bool wasActive = AcrylicActive;
            _acrylicAccentState = state;
            _failedAcrylicTheme = null;
            if (!wasActive)
            {
                int border = -2; // DWMWA_COLOR_NONE: keep our own 1 DIP outline.
                ViewNative.DwmSetWindowAttribute(Handle, DwmBorderColor, in border, sizeof(int));
            }
        }
        if (_acrylicCornerPref != corners)
        {
            ViewNative.DwmSetWindowAttribute(Handle, DwmCornerPreference, in corners, sizeof(int));
            _acrylicCornerPref = corners;
        }
        return true;
    }

    private void ReleaseAcrylic()
    {
        if (AcrylicActive && Handle != 0)
        {
            AccentPolicy policy = default;
            var data = new CompositionAttribute { Attribute = WcaAccentPolicy, Value = &policy, Size = (nuint)sizeof(AccentPolicy) };
            if (_setComposition != null) _setComposition(Handle, &data);
            int corners = DwmCornerDefault, border = -1;
            ViewNative.DwmSetWindowAttribute(Handle, DwmCornerPreference, in corners, sizeof(int));
            ViewNative.DwmSetWindowAttribute(Handle, DwmBorderColor, in border, sizeof(int));
        }
        _acrylicAccentState = 0;
        _acrylicCornerPref = 0;
        _failedAcrylicTheme = null;
    }

    private void ResetAcrylic()
    {
        _acrylicInteractiveMotion = false;
        ReleaseAcrylic();
    }

    internal static void DrawAcrylicInnerRim(D2dTarget g, UiThemePalette theme, UiRect bounds, float radius)
    {
        var inner = bounds.Deflate(1f);
        if (inner.IsEmpty) return;
        UiColor rim = UiColor.White.WithAlphaFraction(theme.IsDark ? 0.08f : 0.42f);
        g.DrawRoundedRect(inner, MathF.Max(0f, radius - 1f), rim, 1f);
    }

    protected float DrawPopupSurface(D2dTarget g, UiThemePalette theme, float widthDip, float heightDip,
        float baseRadius, UiColor? borderColor = null, float borderWidth = 1f)
    {
        bool acrylic = ApplyAcrylic(theme, baseRadius);
        g.SetCustomBackdrop(acrylic, theme);
        float radius = AlignAcrylicRadius(baseRadius, acrylic);
        var full = new UiRect(0f, 0f, widthDip, heightDip);
        if (acrylic)
        {
            g.FillRoundedRect(full, radius, theme.SurfaceBg.WithAlphaFraction(theme.PopupAcrylicOpacity));
            g.FillAcrylicNoise(full, radius, theme.IsDark);
            DrawAcrylicInnerRim(g, theme, full, radius);
            g.DrawRoundedRect(full, radius, borderColor ?? theme.Border, borderWidth);
        }
        else
        {
            var outer = new UiRect(0.5f, 0.5f, widthDip - 1f, heightDip - 1f);
            g.FillRoundedRect(outer, radius, theme.SurfaceBg);
            g.DrawRoundedRect(outer, radius, borderColor ?? theme.Border, borderWidth);
        }
        return radius;
    }
}
