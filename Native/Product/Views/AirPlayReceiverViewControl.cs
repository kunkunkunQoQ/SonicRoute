#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal enum AirPlayReceiverSection { All, Preferences, Activity }

/// <summary>
/// Reusable Direct2D AirPlay receiver sub-view embedded in PhoneDevicePageView and PhoneAudioWindowView.
/// </summary>
internal sealed class AirPlayReceiverViewControl
{
    private readonly ApplicationHost _host;
    private readonly AppConfig _config;
    private readonly Action _invalidate;
    private readonly Action<UiRect, IReadOnlyList<ComboChoice>, string, Action<ComboChoice>> _showCombo;
    private readonly Action<string, UiRect, string, Action<string>?, Action<string, bool>> _startInlineEdit;
    private readonly Func<string?> _getActiveInlineTag;
    private readonly Action<bool> _closeInlineEdit;

    private bool _attached;
    private bool _hevcChecked;
    private bool _hevcAvailable;
    private bool _prefsExpanded;
    private byte[]? _lastArtworkPng;
    private byte[]? _artworkBgra;
    private int _artW, _artH, _artVer, _artGen;
    private readonly string _idPrefix;

    internal AirPlayReceiverViewControl(IViewHostActions actions, string idPrefix = "airplay")
        : this(
            actions.Host,
            actions.Config,
            actions.Invalidate,
            actions.ShowCombo,
            (tag, rect, text, onChanged, onCommit) => actions.StartInlineEdit(tag, rect, text, onChanged, onCommit, mono: false, password: false, selectAll: false, maxLength: 50),
            () => actions.ActiveInlineEditTag,
            actions.CloseInlineEdit,
            idPrefix)
    {
    }

    internal AirPlayReceiverViewControl(
        ApplicationHost host,
        AppConfig config,
        Action invalidate,
        Action<UiRect, IReadOnlyList<ComboChoice>, string, Action<ComboChoice>> showCombo,
        Action<string, UiRect, string, Action<string>?, Action<string, bool>> startInlineEdit,
        Func<string?> getActiveInlineTag,
        Action<bool> closeInlineEdit,
        string idPrefix = "airplay")
    {
        _host = host;
        _config = config;
        _invalidate = invalidate;
        _showCombo = showCombo;
        _startInlineEdit = startInlineEdit;
        _getActiveInlineTag = getActiveInlineTag;
        _closeInlineEdit = closeInlineEdit;
        _idPrefix = idPrefix;
    }

    internal void Attach()
    {
        if (_attached) return;
        _attached = true;
        _host.AirPlay.Changed += OnAirPlayChanged;
        if (!_hevcChecked)
        {
            _hevcChecked = true;
            _ = Task.Run(() =>
            {
                bool hevc = MediaFoundationH264Decoder.SupportsHevc;
                _host.TryPost(() =>
                {
                    _hevcAvailable = hevc;
                    if (_attached) _invalidate();
                });
            });
        }
    }

    internal void Detach()
    {
        if (!_attached) return;
        _attached = false;
        _host.AirPlay.Changed -= OnAirPlayChanged;
        Interlocked.Increment(ref _artGen);
        _lastArtworkPng = null;
        _artworkBgra = null;
        _artW = 0;
        _artH = 0;
        _prefsExpanded = false;
    }

    private void OnAirPlayChanged()
    {
        _host.TryPost(() =>
        {
            if (_attached) _invalidate();
        });
    }

    private static float MeasureCompactPinHeight(float width)
    {
        string label = L10n.T("Phone.AirPlayRequireCode");
        float textW = MathF.Max(40f, width - 75f);
        float textH = D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, 11f, 400, textW, 60f, wrap: true).Height;
        return MathF.Max(30f, MathF.Ceiling(textH) + 10f);
    }

    internal float MeasureHeight(float width, AirPlayReceiverSection section = AirPlayReceiverSection.All)
    {
        var status = _host.AirPlay.Status;
        bool running = status.Stage is AirPlayStage.Waiting or AirPlayStage.Connected;
        bool changing = status.Stage is AirPlayStage.Starting or AirPlayStage.Stopping;

        if (section == AirPlayReceiverSection.Preferences)
            return !running && !changing ? MeasureCompactPinHeight(width) : 0f;

        if (section == AirPlayReceiverSection.All)
            return MeasureUnifiedAllHeight(width, status, running, changing);

        // AirPlayReceiverSection.Activity (used by PhoneAudioWindowView — unchanged)
        float h = 0f;
        string? statusMsg = status.Stage != AirPlayStage.Connected ? GetStatusMessage(status) : null;
        if (!string.IsNullOrWhiteSpace(statusMsg))
        {
            var size = D2dSharedContext.Instance.MeasureText(statusMsg, UiMetrics.FontFamily, 12f, 400, width, 120f, wrap: true);
            h += MathF.Max(20f, size.Height + 2f) + 4f;
        }
        if (status.Code is { Length: > 0 }) h += MeasureCodeBoxHeight(width, 11f) + 6f;
        if (status.Stage == AirPlayStage.Waiting)
        {
            string steps = L10n.T("Phone.AirPlaySteps");
            var size = D2dSharedContext.Instance.MeasureText(steps, UiMetrics.FontFamily, 10.5f, 400, width, 100f, wrap: true);
            h += MathF.Max(32f, size.Height + 2f) + 4f;
        }

        var track = status.Stage == AirPlayStage.Connected ? status.Metadata : null;
        if (track != null && (track.Title.Length > 0 || track.Artist.Length > 0 || track.Artwork != null))
            h += 48f;

        if (status.Mirroring) h += 70f;

        return h + 4f;
    }

    private float MeasureUnifiedAllHeight(float width, AirPlayStatus status, bool running, bool changing)
    {
        float h = 38f;
        float activityH = 0f;

        if (status.ErrorKey != null)
        {
            string? errMsg = GetStatusMessage(status);
            if (!string.IsNullOrWhiteSpace(errMsg))
            {
                var size = D2dSharedContext.Instance.MeasureText(errMsg, UiMetrics.FontFamily, 12f, 400, width, 120f, wrap: true);
                activityH += MathF.Max(20f, size.Height + 2f) + 6f;
            }
        }
        if (status.Code is { Length: > 0 }) activityH += MeasureCodeBoxHeight(width, 11.5f) + 6f;
        if (status.Stage == AirPlayStage.Waiting)
        {
            string steps = L10n.T("Phone.AirPlaySteps");
            float textW = MathF.Max(40f, width - 20f);
            var size = D2dSharedContext.Instance.MeasureText(steps, UiMetrics.FontFamily, 11.5f, 400, textW, 120f, wrap: true);
            activityH += MathF.Max(22f, MathF.Ceiling(size.Height)) + 14f + 6f;
        }
        var track = status.Stage == AirPlayStage.Connected ? status.Metadata : null;
        if (track != null && (track.Title.Length > 0 || track.Artist.Length > 0 || track.Artwork != null))
            activityH += 48f;
        if (status.Mirroring)
            activityH += MeasureMirrorRowHeight(width, status);

        if (activityH > 0f) h += 8f + activityH;

        // Bottom collapsible preferences summary + optional body
        h += 12f + 30f;
        if (_prefsExpanded)
        {
            h += 8f;
            if (running || changing)
            {
                string lockHint = L10n.T("Phone.AirPlayStopToEdit");
                var sz = D2dSharedContext.Instance.MeasureText(lockHint, UiMetrics.FontFamily, 11.5f, 400, width, 80f, wrap: true);
                h += MathF.Max(18f, MathF.Ceiling(sz.Height)) + 8f;
            }
            bool twoCols = width >= 330f;
            h += twoCols ? 52f : 105f;
            h += 30f;
            string trustHint = L10n.T("Phone.AirPlayTrustLanHint");
            var hintSz = D2dSharedContext.Instance.MeasureText(trustHint, UiMetrics.FontFamily, 11f, 400, width, 60f, wrap: true);
            h += MathF.Max(16f, MathF.Ceiling(hintSz.Height)) + 4f;
        }
        return h + 2f;
    }

    internal void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect bounds, AirPlayReceiverSection section = AirPlayReceiverSection.All)
    {
        var status = _host.AirPlay.Status;
        bool running = status.Stage is AirPlayStage.Waiting or AirPlayStage.Connected;
        bool changing = status.Stage is AirPlayStage.Starting or AirPlayStage.Stopping;

        if (section == AirPlayReceiverSection.All)
        {
            RenderUnifiedAll(g, t, hit, bounds, status, running, changing);
            return;
        }

        float y = bounds.Y;
        float x = bounds.X;
        float w = bounds.Width;

        // Preferences (used by PhoneAudioWindowView — unchanged)
        if (section == AirPlayReceiverSection.Preferences)
        {
            if (running || changing) return;
            float subH = MathF.Max(30f, bounds.Height);
            var subRect = new UiRect(x + 24f, y, MathF.Max(60f, w - 24f), subH);
            float branchX = x + 12f;
            float branchY = subRect.CenterY;
            UiColor branchCol = t.TextSecondary.WithAlphaFraction(0.45f);
            g.DrawLine(branchX, y - 8f, branchX, branchY, branchCol, 1.4f);
            g.DrawLine(branchX, branchY, subRect.X - 3f, branchY, branchCol, 1.4f);

            g.FillRoundedRect(subRect, 7f, g.Surfaces?.Inset ?? BackgroundPainter.CardSurface(g, t.SurfaceAlt.WithAlpha(t.SurfaceBgAlpha.A)));
            g.DrawRoundedRect(subRect, 7f, t.Edge(g).WithAlphaFraction(0.7f), 1f);

            string label = L10n.T("Phone.AirPlayRequireCode");
            string pinId = $"{_idPrefix}.pin";
            hit.Add(pinId, subRect, UiCursorKind.Hand, label);
            g.DrawText(label, new UiRect(subRect.X + 7f, subRect.Y + 4f, MathF.Max(20f, w - 75f), subRect.Height - 8f),
                t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            var swRect = new UiRect(x + w - 38f, subRect.CenterY - 12f, 38f, 24f);
            UiPrimitives.DrawSwitch(g, t, hit, pinId, swRect, _config.AirPlayRequireCode);
            hit.DescribeControl(pinId, subRect, label, UiAccessibleRole.CheckBox, _config.AirPlayRequireCode, true);
            return;
        }

        // Activity (used by PhoneAudioWindowView — unchanged)
        string? statusMsg = status.Stage != AirPlayStage.Connected ? GetStatusMessage(status) : null;
        if (!string.IsNullOrWhiteSpace(statusMsg))
        {
            var sz = D2dSharedContext.Instance.MeasureText(statusMsg, UiMetrics.FontFamily, 12f, 400, w, 120f, wrap: true);
            float msgH = MathF.Max(20f, sz.Height + 2f);
            var statusRect = new UiRect(x, y, w, msgH);
            if (status.NetworkError is int netErr)
                hit.Add($"{_idPrefix}.status", statusRect, UiCursorKind.Arrow, $"Winsock {netErr}");
            g.DrawText(statusMsg, statusRect, status.ErrorKey != null ? t.Fail : t.TextSecondary,
                12f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            y += msgH + 4f;
        }

        if (status.Code is { Length: > 0 } code)
        {
            y = DrawPairingCodeBox(g, t, x, y, w, code, 11f, t.TextPrimary, bordered: false) + 6f;
        }

        if (status.Stage == AirPlayStage.Waiting)
        {
            string steps = L10n.T("Phone.AirPlaySteps");
            var sz = D2dSharedContext.Instance.MeasureText(steps, UiMetrics.FontFamily, 10.5f, 400, w, 100f, wrap: true);
            float stepsH = MathF.Max(32f, sz.Height + 2f);
            g.DrawText(steps, new UiRect(x, y, w, stepsH),
                t.TextSecondary, 10.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
            y += stepsH + 4f;
        }

        var track = status.Stage == AirPlayStage.Connected ? status.Metadata : null;
        if (track != null && (track.Title.Length > 0 || track.Artist.Length > 0 || track.Artwork != null))
        {
            DrawTrackRow(g, t, x, y, w, status, track);
            y += 48f;
        }

        if (status.Mirroring)
        {
            string showText = L10n.T("Phone.AirPlayShowScreen");
            string pinText = L10n.T(status.Topmost ? "Phone.AirPlayUnpinWindow" : "Phone.AirPlayPinWindow");
            string fullText = L10n.T(status.Fullscreen ? "Phone.AirPlayExitFullscreen" : "Phone.AirPlayFullscreen");
            UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.showmirror", new UiRect(x, y, w, 30f),
                showText, fontSize: 11f, tooltip: showText);
            y += 34f;
            float halfW = (w - 4f) * 0.5f;
            UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.topmost", new UiRect(x, y, halfW, 30f),
                pinText, fontSize: 11f, active: status.Topmost, tooltip: pinText);
            UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.fullscreen", new UiRect(x + halfW + 4f, y, halfW, 30f),
                fullText, fontSize: 11f, active: status.Fullscreen, tooltip: fullText);
        }
    }

    private void RenderUnifiedAll(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect bounds,
        AirPlayStatus status, bool running, bool changing)
    {
        float x = bounds.X;
        float y = bounds.Y;
        float w = bounds.Width;
        bool isOn = _host.AirPlay.Enabled || status.Stage == AirPlayStage.Starting;
        string currentName = string.IsNullOrWhiteSpace(_config.AirPlayReceiverName) ? AirPlayPreview.DefaultName : _config.AirPlayReceiverName;

        // 1. Unified Header Row
        var iconBox = new UiRect(x, y + 2f, 34f, 34f);
        PhoneDevicePageView.DrawConnectionIconBadge(g, t, iconBox, UiIcon.AirPlay, active: isOn);

        var swRect = new UiRect(x + w - 38f, y + 5f, 38f, 28f);
        UiPrimitives.DrawSwitch(g, t, hit, $"{_idPrefix}.toggle", swRect, isOn, enabled: !changing);
        hit.DescribeControl($"{_idPrefix}.toggle", swRect, L10n.T("Phone.AirPlayReceive"), UiAccessibleRole.CheckBox, isOn, !changing);

        float textX = iconBox.Right + 11f;
        float textW = MathF.Max(40f, swRect.X - 10f - textX);
        g.DrawText(L10n.T("Phone.AirPlayReceive"), new UiRect(textX, y, textW, 20f),
            t.TextPrimary, 14f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        UiColor dotCol = status.ErrorKey != null ? t.Fail : status.Stage switch
        {
            AirPlayStage.Connected => t.Success,
            AirPlayStage.Waiting or AirPlayStage.Starting => t.Accent,
            _ => t.TextSecondary,
        };
        g.FillEllipse(textX + 3.5f, y + 28f, 3f, 3f, dotCol);
        string subtitle = status.Stage switch
        {
            AirPlayStage.Waiting => GetStageLabel(status) + " · " + (string.IsNullOrWhiteSpace(status.Name) ? currentName : status.Name),
            AirPlayStage.Connected => GetStatusMessage(status) ?? GetStageLabel(status),
            _ => GetStageLabel(status),
        };
        var subRect = new UiRect(textX + 11f, y + 20f, MathF.Max(10f, textW - 11f), 16f);
        g.DrawText(subtitle, subRect, t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        if (UiPrimitives.MeasureTextWidth(subtitle, 11.5f) > subRect.Width)
            hit.Add($"{_idPrefix}.subtitle.tip", subRect, UiCursorKind.Arrow, subtitle);
        y += 38f;

        // 2. Live Activity Section (only when active/error)
        bool hasActivity = status.ErrorKey != null || status.Code is { Length: > 0 } || status.Stage == AirPlayStage.Waiting
            || status.Mirroring
            || (status.Stage == AirPlayStage.Connected && status.Metadata is { } m && (m.Title.Length > 0 || m.Artist.Length > 0 || m.Artwork != null));
        if (hasActivity)
        {
            y += 8f;
            if (status.ErrorKey != null)
            {
                string? errMsg = GetStatusMessage(status);
                if (!string.IsNullOrWhiteSpace(errMsg))
                {
                    var sz = D2dSharedContext.Instance.MeasureText(errMsg, UiMetrics.FontFamily, 12f, 400, w, 120f, wrap: true);
                    float msgH = MathF.Max(20f, sz.Height + 2f);
                    var statusRect = new UiRect(x, y, w, msgH);
                    if (status.NetworkError is int netErr)
                        hit.Add($"{_idPrefix}.status", statusRect, UiCursorKind.Arrow, $"Winsock {netErr}");
                    g.DrawText(errMsg, statusRect, t.Fail, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
                    y += msgH + 6f;
                }
            }

            if (status.Code is { Length: > 0 } code)
            {
                y = DrawPairingCodeBox(g, t, x, y, w, code, 11.5f, t.Accent, bordered: true) + 6f;
            }

            if (status.Stage == AirPlayStage.Waiting)
            {
                string steps = L10n.T("Phone.AirPlaySteps");
                float textAreaW = MathF.Max(40f, w - 20f);
                var sz = D2dSharedContext.Instance.MeasureText(steps, UiMetrics.FontFamily, 11.5f, 400, textAreaW, 120f, wrap: true);
                float boxH = MathF.Max(22f, MathF.Ceiling(sz.Height)) + 14f;
                var hintBox = new UiRect(x, y, w, boxH);
                g.FillRoundedRect(hintBox, 8f, t.Inset(g));
                g.DrawText(steps, hintBox.Deflate(10f, 7f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
                y += boxH + 6f;
            }

            var track = status.Stage == AirPlayStage.Connected ? status.Metadata : null;
            if (track != null && (track.Title.Length > 0 || track.Artist.Length > 0 || track.Artwork != null))
            {
                DrawTrackRow(g, t, x, y, w, status, track);
                y += 48f;
            }

            if (status.Mirroring)
            {
                string showLabel = L10n.T("Phone.AirPlayShowScreen");
                string pinLabel = L10n.T(status.Topmost ? "Phone.AirPlayUnpinWindow" : "Phone.AirPlayPinWindow");
                string fullLabel = L10n.T(status.Fullscreen ? "Phone.AirPlayExitFullscreen" : "Phone.AirPlayFullscreen");
                const float gap = 6f;
                float w1 = UiPrimitives.MeasureSecondaryButtonWidth(showLabel, 11.5f, hasIcon: false, bold: false, minWidth: 80f);
                float w2 = UiPrimitives.MeasureSecondaryButtonWidth(pinLabel, 11.5f, hasIcon: false, bold: status.Topmost, minWidth: 80f);
                float w3 = UiPrimitives.MeasureSecondaryButtonWidth(fullLabel, 11.5f, hasIcon: false, bold: status.Fullscreen, minWidth: 80f);
                if (w1 + w2 + w3 + gap * 2f <= w)
                {
                    float extra = (w - gap * 2f - (w1 + w2 + w3)) / 3f;
                    float b1 = w1 + extra, b2 = w2 + extra, b3 = w - gap * 2f - b1 - b2;
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.showmirror", new UiRect(x, y, b1, 30f), showLabel, fontSize: 11.5f, tooltip: showLabel);
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.topmost", new UiRect(x + b1 + gap, y, b2, 30f), pinLabel, fontSize: 11.5f, active: status.Topmost, tooltip: pinLabel);
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.fullscreen", new UiRect(x + b1 + b2 + gap * 2f, y, b3, 30f), fullLabel, fontSize: 11.5f, active: status.Fullscreen, tooltip: fullLabel);
                    y += 36f;
                }
                else
                {
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.showmirror", new UiRect(x, y, w, 30f), showLabel, fontSize: 11.5f, tooltip: showLabel);
                    y += 34f;
                    float halfW = (w - 4f) * 0.5f;
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.topmost", new UiRect(x, y, halfW, 30f), pinLabel, fontSize: 11.5f, active: status.Topmost, tooltip: pinLabel);
                    UiPrimitives.DrawSecondaryButton(g, t, hit, $"{_idPrefix}.fullscreen", new UiRect(x + halfW + 4f, y, halfW, 30f), fullLabel, fontSize: 11.5f, active: status.Fullscreen, tooltip: fullLabel);
                    y += 36f;
                }
            }
        }

        // 3. Collapsible Receiver Settings Summary Drawer (always accessible for inspection; editable when off)
        y += 6f;
        g.DrawLine(x, y, x + w, y, t.Rule(g).WithAlphaFraction(0.65f), 1f, roundCaps: false);
        y += 6f;

        string prefsId = $"{_idPrefix}.prefs";
        var prefsRow = new UiRect(x, y, w, 30f);
        hit.Add(prefsId, prefsRow, UiCursorKind.Hand);
        if (hit.IsHover(prefsId) || hit.IsActive(prefsId))
            g.FillRoundedRect(prefsRow, 7f, t.NavHover);

        string prefsTitle = L10n.T("Phone.AirPlayPrefsTitle");
        string decoderLabel = GetDecoderLabel(_config.AirPlayVideoDecoder);
        string pinTag = L10n.T(_config.AirPlayRequireCode ? "Phone.AirPlayPinOn" : "Phone.AirPlayPinOff");
        string summary = $"{currentName} · {decoderLabel} · {pinTag}";
        hit.DescribeControl(prefsId, prefsRow, prefsTitle + " · " + summary, UiAccessibleRole.Button, _prefsExpanded, true);

        g.DrawIcon(UiIcon.Options, new UiRect(prefsRow.X + 4f, prefsRow.CenterY - 7f, 14f, 14f), t.TextSecondary, 1.7f);
        float titleW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(prefsTitle, UiMetrics.FontFamily, 12f, 600, 300f, 30f, false).Width) + 6f;
        float titleX = prefsRow.X + 24f;
        g.DrawText(prefsTitle, new UiRect(titleX, prefsRow.Y, MathF.Min(titleW, MathF.Max(1f, w - 50f)), prefsRow.Height),
            t.TextPrimary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float summaryX = titleX + titleW + 4f;
        float summaryW = prefsRow.Right - 24f - summaryX;
        if (summaryW > 40f)
        {
            g.DrawText(summary, new UiRect(summaryX, prefsRow.Y, summaryW, prefsRow.Height),
                t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }
        g.DrawIcon(_prefsExpanded ? UiIcon.ChevronUp : UiIcon.ChevronDown,
            new UiRect(prefsRow.Right - 18f, prefsRow.CenterY - 7f, 14f, 14f), t.TextSecondary, 1.8f);
        y += 30f;

        if (!_prefsExpanded) return;

        y += 8f;
        bool canEdit = !running && !changing;
        if (!canEdit)
        {
            string lockHint = L10n.T("Phone.AirPlayStopToEdit");
            var sz = D2dSharedContext.Instance.MeasureText(lockHint, UiMetrics.FontFamily, 11.5f, 400, w, 80f, wrap: true);
            float lockH = MathF.Max(18f, MathF.Ceiling(sz.Height));
            g.DrawText(lockHint, new UiRect(x, y, w, lockH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            y += lockH + 8f;
        }

        string nameEditTag = $"{_idPrefix}.name";
        bool nameFocused = canEdit && _getActiveInlineTag() == nameEditTag;
        if (w >= 330f)
        {
            float colW = (w - 10f) * 0.5f;
            g.DrawText(L10n.T("Phone.AirPlayName"), new UiRect(x, y, colW, 16f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(L10n.T("Phone.StreamDecoder"), new UiRect(x + colW + 10f, y, colW, 16f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            y += 18f;

            UiPrimitives.DrawTextBox(g, t, hit, nameEditTag, new UiRect(x, y, colW, 30f), currentName, AirPlayPreview.DefaultName,
                focused: nameFocused, fontSize: 12f, enabled: canEdit);
            UiPrimitives.DrawComboBox(g, t, hit, $"{_idPrefix}.decoder", new UiRect(x + colW + 10f, y, colW, 30f), decoderLabel,
                fontSize: 12f, enabled: canEdit);
            y += 34f;
        }
        else
        {
            g.DrawText(L10n.T("Phone.AirPlayName"), new UiRect(x, y, w, 16f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            y += 18f;
            UiPrimitives.DrawTextBox(g, t, hit, nameEditTag, new UiRect(x, y, w, 30f), currentName, AirPlayPreview.DefaultName,
                focused: nameFocused, fontSize: 12f, enabled: canEdit);
            y += 35f;

            g.DrawText(L10n.T("Phone.StreamDecoder"), new UiRect(x, y, w, 16f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            y += 18f;
            UiPrimitives.DrawComboBox(g, t, hit, $"{_idPrefix}.decoder", new UiRect(x, y, w, 30f), decoderLabel,
                fontSize: 12f, enabled: canEdit);
            y += 34f;
        }

        string pinLabelText = L10n.T("Phone.AirPlayRequireCode");
        g.DrawText(pinLabelText, new UiRect(x, y, MathF.Max(20f, w - 42f), 28f),
            canEdit ? t.TextSecondary : t.TextSecondary.WithAlphaFraction(0.55f),
            11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
        var pinSwRect = new UiRect(x + w - 36f, y + 2f, 36f, 24f);
        UiPrimitives.DrawSwitch(g, t, hit, $"{_idPrefix}.pin", pinSwRect, _config.AirPlayRequireCode, enabled: canEdit);
        hit.DescribeControl($"{_idPrefix}.pin", pinSwRect, pinLabelText, UiAccessibleRole.CheckBox, _config.AirPlayRequireCode, canEdit);
        y += 30f;
        string trustHint = L10n.T("Phone.AirPlayTrustLanHint");
        var hintSz = D2dSharedContext.Instance.MeasureText(trustHint, UiMetrics.FontFamily, 11f, 400, w, 60f, wrap: true);
        g.DrawText(trustHint, new UiRect(x, y, w, MathF.Max(16f, MathF.Ceiling(hintSz.Height))),
            t.TextSecondary.WithAlphaFraction(0.85f), 11f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
    }

    private void DrawTrackRow(D2dTarget g, UiThemePalette t, float x, float y, float w, AirPlayStatus status, AirPlayMetadata track)
    {
        var artBox = new UiRect(x, y + 4f, 36f, 36f);
        g.FillRoundedRect(artBox, 6f, t.SurfaceBg);
        g.DrawRoundedRect(artBox, 6f, t.Edge(g), 1f);
        if (TryGetArtwork(track.Artwork, out var bgra, out int aw, out int ah, out int ver))
        {
            g.DrawBgraBitmap($"{_idPrefix}.art", bgra, aw, ah, artBox.Deflate(1f), version: ver);
        }
        else
        {
            g.DrawText("♫", artBox, t.TextSecondary, 16f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
        string title = track.Title.Length > 0 ? track.Title : (status.Sender ?? "");
        g.DrawText(title, new UiRect(artBox.Right + 8f, y + 4f, MathF.Max(20f, w - 44f), 18f),
            t.TextPrimary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawText(track.Artist, new UiRect(artBox.Right + 8f, y + 22f, MathF.Max(20f, w - 44f), 16f),
            t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
    }

    internal bool HandleClick(string hitId, UiRect hitBounds)
    {
        if (hitId == $"{_idPrefix}.toggle")
        {
            var stage = _host.AirPlay.Status.Stage;
            if (stage is AirPlayStage.Starting or AirPlayStage.Stopping) return true;
            _closeInlineEdit(true);
            _ = _host.AirPlay.SetReceivingAsync(_config, !_host.AirPlay.Enabled);
            return true;
        }

        if (hitId == $"{_idPrefix}.prefs")
        {
            if (_prefsExpanded) _closeInlineEdit(true);
            _prefsExpanded = !_prefsExpanded;
            _invalidate();
            return true;
        }

        if (hitId == $"{_idPrefix}.name")
        {
            var stage = _host.AirPlay.Status.Stage;
            if (stage is AirPlayStage.Waiting or AirPlayStage.Connected or AirPlayStage.Starting or AirPlayStage.Stopping) return true;
            string current = string.IsNullOrWhiteSpace(_config.AirPlayReceiverName) ? AirPlayPreview.DefaultName : _config.AirPlayReceiverName;
            _startInlineEdit($"{_idPrefix}.name", hitBounds, current, null, (text, _) =>
            {
                string norm = AirPlayIdentity.NormalizeName(text);
                if (norm == AirPlayPreview.DefaultName) norm = "";
                _config.AirPlayReceiverName = norm;
                CommitSettings();
            });
            return true;
        }

        if (hitId == $"{_idPrefix}.decoder")
        {
            var stage = _host.AirPlay.Status.Stage;
            if (stage is AirPlayStage.Waiting or AirPlayStage.Connected or AirPlayStage.Starting or AirPlayStage.Stopping) return true;
            var choices = new List<ComboChoice>
            {
                new("0", L10n.T("Phone.StreamDecoderAutomatic")),
                new("1", "H.264 (AVC)"),
            };
            if (_hevcAvailable)
            {
                choices.Add(new("2", L10n.T("Phone.AirPlayHevcOption")));
            }
            _showCombo(hitBounds, choices, _config.AirPlayVideoDecoder.ToString(), picked =>
            {
                if (int.TryParse(picked.Key, out int val))
                {
                    _config.AirPlayVideoDecoder = val;
                    CommitSettings();
                }
            });
            return true;
        }

        if (hitId == $"{_idPrefix}.pin" || hitId == $"{_idPrefix}.pin:sw")
        {
            var stage = _host.AirPlay.Status.Stage;
            if (stage is AirPlayStage.Waiting or AirPlayStage.Connected or AirPlayStage.Starting or AirPlayStage.Stopping) return true;
            _config.AirPlayRequireCode = !_config.AirPlayRequireCode;
            CommitSettings();
            return true;
        }

        if (hitId == $"{_idPrefix}.showmirror")
        {
            _host.AirPlay.ShowMirror();
            return true;
        }

        if (hitId == $"{_idPrefix}.topmost")
        {
            _host.AirPlay.SetMirrorTopmost(!_host.AirPlay.Status.Topmost);
            return true;
        }

        if (hitId == $"{_idPrefix}.fullscreen")
        {
            _host.AirPlay.SetMirrorFullscreen(!_host.AirPlay.Status.Fullscreen);
            return true;
        }

        return false;
    }

    private void CommitSettings()
    {
        if (!ConfigService.TryCommit(_config))
            _host.PublishOsd(L10n.T("Nav.Settings"), L10n.T("Tray.SaveFailed"), success: false);
        _invalidate();
    }

    private bool TryGetArtwork(byte[]? png, out byte[] bgra, out int w, out int h, out int ver)
    {
        if (png is null || png.Length == 0)
        {
            _lastArtworkPng = null;
            _artworkBgra = null;
            bgra = Array.Empty<byte>();
            w = h = ver = 0;
            return false;
        }

        if (ReferenceEquals(png, _lastArtworkPng))
        {
            if (_artworkBgra != null)
            {
                bgra = _artworkBgra;
                w = _artW;
                h = _artH;
                ver = _artVer;
                return true;
            }
            bgra = Array.Empty<byte>();
            w = h = ver = 0;
            return false;
        }

        _lastArtworkPng = png;
        _artworkBgra = null;
        int gen = Interlocked.Increment(ref _artGen);
        _ = Task.Run(() =>
        {
            if (!UiBitmap.TryDecodePng(png, 72, out byte[] pixels, out int pw, out int ph))
                return;
            _host.TryPost(() =>
            {
                if (_attached && Volatile.Read(ref _artGen) == gen && ReferenceEquals(_lastArtworkPng, png))
                {
                    _artworkBgra = pixels;
                    _artW = pw;
                    _artH = ph;
                    _artVer++;
                    _invalidate();
                }
            });
        });

        bgra = Array.Empty<byte>();
        w = h = ver = 0;
        return false;
    }


    internal static string GetStageLabel(AirPlayStatus status) => L10n.T(status.Stage switch
    {
        AirPlayStage.Starting => "Phone.AirPlayStarting",
        AirPlayStage.Stopping => "Phone.AirPlayStopping",
        AirPlayStage.Failed => "Phone.AirPlayFailed",
        AirPlayStage.Waiting => "Phone.AirPlayWaitingShort",
        AirPlayStage.Connected => "Phone.ConnectedStatus",
        _ => "Phone.AirPlayOff",
    });

    internal static string? GetStatusMessage(AirPlayStatus status)
    {
        if (status.ErrorKey != null)
        {
            string msg = L10n.T(status.ErrorKey);
            return status.NetworkError is int code ? $"{msg} (Winsock {code})" : msg;
        }
        return status.Stage switch
        {
            AirPlayStage.Waiting => status.Name,
            AirPlayStage.Connected => status.Mirroring
                ? string.Format(L10n.T(status.MirrorAudioUnavailable ? "Phone.AirPlayMirrorPictureOnly" : "Phone.AirPlayMirrorActive"), status.Sender)
                : status.Sender,
            _ => null,
        };
    }

    private static float MeasureCodeBoxHeight(float width, float fontSize)
    {
        string prompt = L10n.T("Phone.AirPlayEnterCode");
        if (width < 250f)
        {
            float lblH = UiPrimitives.MeasureWrappedTextHeight(prompt, fontSize, MathF.Max(40f, width - 20f));
            return 8f + lblH + 4f + 26f + 8f;
        }
        float textW = MathF.Max(20f, width - 110f);
        float h = UiPrimitives.MeasureWrappedTextHeight(prompt, fontSize, textW);
        return MathF.Max(40f, h + 14f);
    }

    private static float DrawPairingCodeBox(D2dTarget g, UiThemePalette t, float x, float y, float w, string code, float fontSize, UiColor codeInk, bool bordered)
    {
        string prompt = L10n.T("Phone.AirPlayEnterCode");
        float boxH = MeasureCodeBoxHeight(w, fontSize);
        var codeBox = new UiRect(x, y, w, boxH);
        g.FillRoundedRect(codeBox, 8f, t.Selection(g));
        if (bordered) g.DrawRoundedRect(codeBox, 8f, t.Accent.WithAlphaFraction(0.35f), 1f);
        if (w < 250f)
        {
            float lblW = MathF.Max(40f, w - 20f);
            float lblH = UiPrimitives.MeasureWrappedTextHeight(prompt, fontSize, lblW);
            g.DrawText(prompt, new UiRect(codeBox.X + 10f, codeBox.Y + 8f, lblW, lblH),
                t.TextSecondary, fontSize, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
            g.DrawText(code, new UiRect(codeBox.X + 10f, codeBox.Y + 8f + lblH + 4f, lblW, 26f),
                codeInk, 19f, 600, UiTextAlign.Center, UiVertAlign.Center, fontFamily: UiMetrics.MonoFontFamily);
        }
        else
        {
            g.DrawText(prompt, new UiRect(codeBox.X + 10f, codeBox.Y + 4f, MathF.Max(20f, codeBox.Width - 110f), codeBox.Height - 8f),
                t.TextSecondary, fontSize, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            g.DrawText(code, new UiRect(codeBox.Right - 96f, codeBox.Y, 86f, codeBox.Height),
                codeInk, 19f, 600, UiTextAlign.Trailing, UiVertAlign.Center, fontFamily: UiMetrics.MonoFontFamily);
        }
        return codeBox.Bottom;
    }

    private static float MeasureMirrorRowHeight(float width, AirPlayStatus status)
    {
        string showLabel = L10n.T("Phone.AirPlayShowScreen");
        string pinLabel = L10n.T(status.Topmost ? "Phone.AirPlayUnpinWindow" : "Phone.AirPlayPinWindow");
        string fullLabel = L10n.T(status.Fullscreen ? "Phone.AirPlayExitFullscreen" : "Phone.AirPlayFullscreen");
        float w1 = UiPrimitives.MeasureSecondaryButtonWidth(showLabel, 11.5f, hasIcon: false, bold: false, minWidth: 80f);
        float w2 = UiPrimitives.MeasureSecondaryButtonWidth(pinLabel, 11.5f, hasIcon: false, bold: status.Topmost, minWidth: 80f);
        float w3 = UiPrimitives.MeasureSecondaryButtonWidth(fullLabel, 11.5f, hasIcon: false, bold: status.Fullscreen, minWidth: 80f);
        return w1 + w2 + w3 + 12f <= width ? 36f : 70f;
    }

    private static string GetDecoderLabel(int decoder) => decoder switch
    {
        1 => "H.264 (AVC)",
        2 => L10n.T("Phone.AirPlayHevcOption"),
        _ => L10n.T("Phone.StreamDecoderAutomatic"),
    };
}
#endif
