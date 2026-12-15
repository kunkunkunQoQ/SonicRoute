using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal static class HotkeyBinding
{
    internal static void Draw(D2dTarget g, UiThemePalette theme, UiHitMap hit, string id,
        UiRect rect, string text, string? tooltip = null)
    {
        var textRect = rect.Deflate(8f, 0f);
        float fontSize = 12.5f;
        float measured = UiPrimitives.MeasureTextWidth(text, fontSize, 600);
        if (measured > textRect.Width)
        {
            fontSize = 11.5f;
            measured = UiPrimitives.MeasureTextWidth(text, fontSize, 600);
        }
        string? effectiveTip = tooltip ?? (measured > textRect.Width ? text : null);
        hit.Add(id, rect, UiCursorKind.Hand, effectiveTip);
        float opacity = hit.IsActive(id) ? .7f : 1f;
        g.FillRoundedRect(rect, 8f, (hit.IsHover(id) ? theme.NavHover : theme.SurfaceBg).WithAlphaFraction(opacity));
        g.DrawRoundedRect(rect, 8f, theme.Border.WithAlphaFraction(opacity), 1f);
        g.DrawText(text, textRect, theme.Accent.WithAlphaFraction(opacity), fontSize, 600,
            UiTextAlign.Center, UiVertAlign.Center);
    }

    internal static void ResolveStatus(string statusKey, string combo,
        IReadOnlyDictionary<string, string> registered, out string display, out string? tooltip,
        bool checkRegistration = true)
    {
        display = combo;
        tooltip = null;
        if (!checkRegistration || string.IsNullOrWhiteSpace(combo)) return;
        if (!registered.TryGetValue(statusKey, out string? actual) || string.IsNullOrEmpty(actual))
        {
            display = combo + " ⚠";
            tooltip = L10n.T("Hk.Unregistered");
        }
        else if (!string.Equals(combo, actual, StringComparison.OrdinalIgnoreCase))
        {
            display = actual + " ⚠";
            tooltip = string.Format(L10n.T("Hk.ConflictTip"), combo, actual);
        }
    }

    internal static string PillLabel(string display, bool recording) =>
        recording ? L10n.T("Hk.RecordingShort")
        : string.IsNullOrWhiteSpace(display) ? L10n.T("Auto.HotkeyUnbound")
        : display;

    internal static float MeasurePillWidth(string display, bool recording, float maxWidth)
    {
        string shown = PillLabel(display, recording);
        float measured = UiPrimitives.MeasureTextWidth(shown, 12.5f, 600);
        if (recording) return Math.Clamp(measured + 20f, MathF.Min(136f, maxWidth), maxWidth);
        return Math.Clamp(measured + 20f, 76f, maxWidth);
    }

    internal static void DrawPill(D2dTarget g, UiThemePalette theme, UiHitMap hit, string id,
        UiRect rect, string display, bool recording, string? tooltip = null)
    {
        string shown = PillLabel(display, recording);
        string? effectiveTip = recording ? L10n.T("Hk.RecordingPrompt") : tooltip;
        Draw(g, theme, hit, id, rect, shown, effectiveTip);
        if (recording) g.DrawRoundedRect(rect, 8f, theme.Accent, 1.3f);
    }

    internal static bool CommitRuleHotkey(IViewHostActions actions, string ruleId, string combo)
    {
        var existing = AutoRuleStore.Find(ruleId);
        if (existing == null) return false;
        var updated = existing.Clone();
        updated.Hotkey = combo.Trim();
        if (!actions.WriteRule(() => AutoRuleStore.SaveEditedRule(updated, L10n.T("Auto.DefaultNamePrefix"))))
            return false;
        actions.Host.ViewSettingsChanged();
        ResolveStatus(AutoRuleService.HotkeyPrefix + updated.Id, updated.Hotkey, actions.Host.HotkeyStatuses,
            out _, out string? warning, checkRegistration: updated.Enabled);
        actions.ShowNotice(warning ?? L10n.T("Hk.Updated"));
        return true;
    }

    internal static string? MouseButton(UiMouseButton button) => button switch
    {
        UiMouseButton.Middle => "MButton",
        UiMouseButton.XButton1 => "XButton1",
        UiMouseButton.XButton2 => "XButton2",
        _ => null
    };

    internal static string Wheel(float delta) => Format(delta > 0 ? "WheelUp" : "WheelDown",
        GetKeyState(0x11) < 0, GetKeyState(0x12) < 0, GetKeyState(0x10) < 0);

    internal static string? Keyboard(int vk, bool ctrl, bool alt, bool shift) =>
        VirtualKeyToName(vk) is string key ? Format(key, ctrl, alt, shift) : null;

    internal static string Format(string key, bool ctrl, bool alt, bool shift) =>
        (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") +
        (GetKeyState(0x5B) < 0 || GetKeyState(0x5C) < 0 ? "Win+" : "") + key;

    private static string? VirtualKeyToName(int vk)
    {
        if (vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C or 0x1B)
            return null;
        if (vk is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F);
        if (vk is >= 0x60 and <= 0x69) return "NumPad" + (vk - 0x60);
        return vk switch
        {
            0x20 => "Space",
            0x09 => "Tab",
            0x0D => "Enter",
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x08 => "Back",
            0x90 => "NumLock",
            0x91 => "Scroll",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x2C => "PrintScreen",
            0xDF => "Oem8",
            0xBB => "OemPlus",
            0xBD => "OemMinus",
            0xBC => "OemComma",
            0xBE => "OemPeriod",
            0xBF => "OemQuestion",
            0xDB => "OemOpenBrackets",
            0xDD => "OemCloseBrackets",
            0xDC => "OemPipes",
            0xBA => "OemSemicolon",
            0xDE => "OemQuotes",
            0xC0 => "OemTilde",
            _ => null,
        };
    }

    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
}
