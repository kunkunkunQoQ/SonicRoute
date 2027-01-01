using System;
using System.Collections.Generic;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal enum MainNavTab
{
    Apps,
#if SONICROUTE_PHONE
    Devices,
#endif
    Hotkeys,
    Theme,
    Settings,
    Automation,
    Plugins,
    Experimental,
}

internal interface IViewHostActions
{
    ApplicationHost Host { get; }
    SonicRoute.Core.AppConfig Config { get; }
    UiThemePalette Theme { get; }
    LayeredWindow OwnerWindow { get; }
    bool HasOpenModal { get; }
    string? ActiveInlineEditTag { get; }
    UiRect ActiveInlineEditRect { get; }

    void Invalidate();
    void RefreshAll();
    void NotifyThemeChanged();
    void NotifySettingsChanged();
    void ShowNotice(string message);
    void OpenHistory();
    void RefreshHistoryIfOpen();
    void ShowProjectLicense(string text);
    void ShowMenu(UiRect anchorDip, List<UiMenuItem> items);
    void ShowMenuAtCursor(List<UiMenuItem> items, bool alignBottomUp = false);
    void ClosePopups();
    void ShowCombo(UiRect anchorDip, IReadOnlyList<ComboChoice> choices, string selectedKey,
        Action<ComboChoice> onSelected) => ShowCombo(anchorDip, choices, selectedKey, onSelected, fitChoices: false);
    void ShowCombo(UiRect anchorDip, IReadOnlyList<ComboChoice> choices, string selectedKey,
        Action<ComboChoice> onSelected, bool fitChoices);
    void ShowNumericCombo(UiRect anchorDip, string label, UiNumericRange range, int value, Func<int, int> onCommit);
    void StartInlineEdit(
        string tag,
        UiRect rectDip,
        string initialText,
        Action<string>? onTextChanged,
        Action<string, bool> onCommitted,
        bool mono = false,
        bool password = false,
        bool selectAll = false,
        int maxLength = 0,
        bool acceptFileDrop = false,
        bool centered = false);
    void SetInlineEditText(string tag, string text);
    void CloseInlineEdit(bool commit);
    void NavigateTo(MainNavTab tab);
    void OpenNewHotkeyRule();
}

internal interface IViewPage : IDisposable
{
    void OnActivated();
    void OnDeactivated();
    void RefreshData();
    void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect);
    bool OnPointerMove(float x, float y, bool leftDown);
    bool OnPointerDown(UiPointerEventArgs e, string? targetId);
    bool OnPointerUp(UiPointerEventArgs e, string? clickId);
    bool ActivateFocused(UiPointerEventArgs e, string id) => OnPointerUp(e, id);
    bool OnFocusedKey(string id, int vk) => false;
    bool OnFocusedKeyUp(string? id, int vk) => false;
    bool OnMouseWheel(float x, float y, float delta, bool horizontal);
    bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt);
    void OnFilesDropped(string[] paths) { }
    void OnFilesDropped(string[] paths, string? targetId) => OnFilesDropped(paths);
    void OnCaptureLost() { }
    void OnFocusLost() { }
    bool HasOpenModal => false;
    void ClosePopups() { }
    void OnThemeChanged(UiThemePalette theme) { }
    bool NeedsAnimationTick => false;
    bool TickAnimation(long now, float elapsedSeconds) => false;
}

internal interface IViewDockPage
{
    UiDockRail Dock { get; }
    bool NeedsContentAnimationTick => false;
    void RenderDock(D2dTarget g, UiThemePalette theme, UiHitMap hit, float navEdge);
}

internal interface IViewAnimationPatch
{
    bool NeedsAnimationPatch { get; }
    void FinishAnimationPatches();
    // Return -1 when an animated control is partially clipped and needs a full paint.
    int AdvanceAnimationPatches(long now, Span<UiRect> patches);
    void RenderAnimationPatch(D2dTarget g, UiThemePalette theme, UiRect patch);
}

// ConfigService owns the existing atomic file and last committed snapshot.
internal static class ViewPersistence
{
    // Reversible preferences are visible immediately. The owner receives the
    // final write result and restores the committed values on failure.
    internal static void QueueSettings(this IViewHostActions actions)
    {
        SonicRoute.Core.ConfigService.QueueSettings(actions.Config);
        actions.NotifySettingsChanged();
    }

    internal static bool CommitSettings(this IViewHostActions actions, bool notify = false)
    {
        if (SonicRoute.Core.ConfigService.TryCommit(actions.Config, out bool sharedConflict))
        {
            if (notify) actions.NotifySettingsChanged();
            return true;
        }
        actions.ShowNotice(L10n.T(sharedConflict ? "Config.SharedConflict" : "Tray.SaveFailed"));
        actions.Invalidate();
        return false;
    }

    internal static bool WriteRule(this IViewHostActions actions, Action write)
    {
        try
        {
            write();
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException or System.Text.Json.JsonException)
        {
            SonicRoute.Core.ExceptionDiagnostics.Record("Native.RuleWrite", ex);
            actions.ShowNotice(L10n.T("Tray.SaveFailed"));
            return false;
        }
    }
}

// The frozen name editors save after 300 ms idle or immediately on focus loss.
// Keep uncommitted text in EDIT so another setting cannot serialize a canceled edit.
internal sealed class AliasEditor(IViewHostActions actions) : IDisposable
{
    private IDisposable? _timer;
    private int _version;

    public void Open(string tag, UiRect rect, string key, bool device, string? displayName = null, string? legacyKey = null)
    {
        Dispose();
        int version = _version;
        Dictionary<string, string> Names() => device ? actions.Config.DeviceNames : actions.Config.AppNames;
        void Apply(string text)
        {
            var names = Names();
            string value = text.Trim();
            string previous = names.GetValueOrDefault(key, "");
            if (value.Length == 0 && previous.Length == 0 && !string.IsNullOrWhiteSpace(legacyKey) &&
                !string.Equals(legacyKey, key, StringComparison.OrdinalIgnoreCase) && names.ContainsKey(legacyKey!))
            {
                names.Remove(legacyKey!);
                actions.QueueSettings();
                return;
            }
            if (value == previous) return;
            if (value.Length == 0) names.Remove(key);
            else names[key] = value;
            actions.QueueSettings();
        }

        string initial = displayName ?? Names().GetValueOrDefault(key, "");
        bool edited = false;
        actions.StartInlineEdit(tag, rect, initial, text =>
        {
            edited = true;
            _timer?.Dispose();
            _timer = actions.Host.ScheduleOnce(TimeSpan.FromMilliseconds(300), () =>
            {
                _timer = null;
                if (version == _version && actions.ActiveInlineEditTag == tag) Apply(text);
            });
        }, (text, _) =>
        {
            Dispose();
            if (edited || text != initial) Apply(text);
        }, selectAll: !device);
    }

    public void Dispose()
    {
        _version++;
        _timer?.Dispose();
        _timer = null;
    }
}

internal static class ViewSliderKeys
{
    public static bool TryChange(int key, double current, double minimum, double maximum, double small, double large, out double value)
    {
        value = key switch
        {
            0x25 or 0x28 => current - small, // Left, Down
            0x26 or 0x27 => current + small, // Up, Right
            0x21 => current + large,         // Page Up
            0x22 => current - large,         // Page Down
            0x24 => minimum,                 // Home
            0x23 => maximum,                 // End
            _ => current
        };
        value = Math.Clamp(value, minimum, maximum);
        return key is >= 0x21 and <= 0x28;
    }
}
