using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal readonly record struct PanelRowLayout(float TotalH, IReadOnlyList<(string Id, string Label, UiRect Rect, bool IsExit)> OutPills,
    IReadOnlyList<(string Id, string Label, UiRect Rect)> InPills);

// Stack-only layout inputs. Native text measurement and the current labels
// are evaluated only when a row is expanded or its dimensions change.
internal readonly struct PanelLayout(ProductAudio audio, AppConfig config, Endpoint[] inputs)
{
    internal const float ExpandedDeviceInset = 10f;

    internal PanelRowLayout MeasureExpandedRow(PanelAppRow row, float collapsedHeight, bool showInputs, float deviceWidth)
    {
        float headerH = collapsedHeight - 2f;
        var outPills = new List<(string, string, UiRect, bool)>();
        var inPills = new List<(string, string, UiRect)>();
        float devX = ExpandedDeviceInset;
        float y = headerH + 4f;

        // Output group label + wrapped pills
        y += 20f;
        var outChoices = BuildOutputChoicesForRow(row);
        float outH = LayoutWrappedPills(outChoices, hasTrailingExit: row.IsExternal && !PluginHost.IsSource(row.App), devX, y, deviceWidth, outPills);
        y += outH;

        // Input group when ExperimentalMic && MicInPanel && !IsExternal
        if (showInputs && !row.IsExternal)
        {
            y += 8f;
            y += 20f;
            var inChoices = BuildInputChoices();
            if (row.MemberOf is { Input: not null } shared)
                inChoices.Add((shared.Target, audio.Groups.Label(shared)));
            float inH = LayoutWrappedPills(inChoices, devX, y, deviceWidth, inPills);
            y += inH;
        }

        y += 6f;
        return new PanelRowLayout(y, outPills, inPills);
    }

    private float LayoutWrappedPills(
        List<(string Id, string Name)> choices,
        bool hasTrailingExit,
        float startX,
        float startY,
        float maxW,
        List<(string Id, string Label, UiRect Rect, bool IsExit)> result)
    {
        const float btnH = 26f;
        const float gapX = 5f;
        const float gapY = 5f;
        var ctx = D2dSharedContext.Instance;
        float curX = startX;
        float curY = startY;

        foreach (var (id, name) in choices)
        {
            string shortLbl = UiPrimitives.ShortDeviceName(name);
            float textW = ctx.MeasureText(shortLbl, UiMetrics.FontFamily, 11.5f, 600, maxW - 18f, btnH, false).Width;
            if (audio.Groups.CustomIcon(id) != null) textW += 18f;
            float bw = Math.Clamp(MathF.Ceiling(textW + 18f), 48f, maxW);
            if (curX > startX && curX + bw > startX + maxW)
            {
                curX = startX;
                curY += btnH + gapY;
            }
            result.Add((id, shortLbl, new UiRect(curX, curY, bw, btnH), false));
            curX += bw + gapX;
        }

        if (hasTrailingExit)
        {
            string exitLbl = L10n.T("Tray.Exit");
            float textW = ctx.MeasureText(exitLbl, UiMetrics.FontFamily, 11.5f, 400, maxW - 18f, btnH, false).Width;
            float bw = Math.Clamp(MathF.Ceiling(textW + 18f), 48f, maxW);
            if (curX > startX && curX + bw > startX + maxW)
            {
                curX = startX;
                curY += btnH + gapY;
            }
            result.Add(("__EXIT__", exitLbl, new UiRect(curX, curY, bw, btnH), true));
        }

        return result.Count == 0 ? 0f : (curY + btnH - startY);
    }

    private float LayoutWrappedPills(
        List<(string Id, string Name)> choices,
        float startX,
        float startY,
        float maxW,
        List<(string Id, string Label, UiRect Rect)> result)
    {
        var tmp = new List<(string Id, string Label, UiRect Rect, bool IsExit)>(choices.Count);
        float h = LayoutWrappedPills(choices, hasTrailingExit: false, startX, startY, maxW, tmp);
        foreach (var item in tmp) result.Add((item.Id, item.Label, item.Rect));
        return h;
    }

    internal List<(string Id, string Name)> BuildOutputChoicesForRow(PanelAppRow row)
    {
        var aliases = config.DeviceNames;
        var choices = new List<(string Id, string Name)>(row.OutputDevices.Length + 1);
        const string defaultId = AudioService.SystemDefaultDeviceId;
        if (config.IsDeviceShown(EDataFlow.eRender, defaultId))
            choices.Add((defaultId, Label(defaultId, L10n.T("Dev.SystemDefaultOut"))));

        foreach (var d in row.OutputDevices)
        {
            if (!config.IsDeviceShown(EDataFlow.eRender, d.PreferenceId)) continue;
            choices.Add((d.Id, Label(d.Id, d.Name)));
        }
        if (row.MemberOf is { } group)
            choices.Add((group.Target, audio.Groups.Label(group)));
        return choices;

        string Label(string id, string fallback) =>
            aliases.TryGetValue(id, out var alias) && !string.IsNullOrWhiteSpace(alias) ? alias : fallback;
    }

    private List<(string Id, string Name)> BuildInputChoices()
    {
        var choices = new List<(string Id, string Name)>(inputs.Length + 1);
        const string defaultId = AudioService.SystemDefaultInputDeviceId;
        if (config.IsDeviceShown(EDataFlow.eCapture, defaultId))
            choices.Add((defaultId, ProductAudio.SystemDefaultName(config, Flow.Capture)));
        foreach (var d in inputs)
        {
            if (!config.IsDeviceShown(EDataFlow.eCapture, d.PreferenceId)) continue;
            choices.Add((d.Id, ProductAudio.DeviceName(config, d.Id, d.Name)));
        }
        return choices;
    }
}
