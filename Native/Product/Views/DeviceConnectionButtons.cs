#if SONICROUTE_PHONE
using System.Diagnostics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal enum DeviceConnectionState { Connect, Connecting, Waiting, Disconnect, Disconnecting }

internal struct DeviceConnectionButtons
{
    internal const float Size = 32f, Gap = 7f;
    private const int FramesPerSecond = 20;
    private int _phase;
    private bool? _animate;
    internal bool Running { get; private set; }

    internal void BeginRender(bool? animate = null)
    {
        Running = false;
        _animate = animate;
    }

    internal bool Advance(long now)
    {
        if (!Running) return false;
        int phase = (int)(now / (Stopwatch.Frequency / FramesPerSecond) % FramesPerSecond);
        if (_phase == phase) return false;
        _phase = phase;
        return true;
    }

    internal static UiRect AlignRight(float right, float centerY) =>
        new(right - Size, centerY - Size / 2f, Size, Size);

    internal void Draw(D2dTarget g, UiThemePalette theme, UiHitMap hit, string id, UiRect bounds,
        DeviceConnectionState state, bool enabled, string? tooltip = null)
    {
        bool loading = state is DeviceConnectionState.Connecting or DeviceConnectionState.Disconnecting;
        bool connected = state == DeviceConnectionState.Disconnect;
        tooltip ??= L10n.T(state switch
        {
            DeviceConnectionState.Connecting => "Phone.ChannelConnecting",
            DeviceConnectionState.Waiting => "Bluetooth.Waiting",
            DeviceConnectionState.Disconnect => "Phone.Disconnect",
            DeviceConnectionState.Disconnecting => "Bluetooth.Disconnecting",
            _ => "Phone.ConnectShort",
        });
        if (enabled && state is DeviceConnectionState.Connecting or DeviceConnectionState.Waiting)
            tooltip += " · " + L10n.T("Auto.Cancel");
        hit.Add(enabled ? id : "disabled." + id, bounds, enabled ? UiCursorKind.Hand : UiCursorKind.Arrow,
            tooltip, animateColor: enabled);
        hit.DescribeControl(id, bounds, tooltip, UiAccessibleRole.Button, null, enabled);

        UiColor wash = theme.Accent;
        UiColor fill = enabled
            ? hit.InteractionColor(id, wash.WithAlphaFraction(connected ? .20f : .12f),
                wash.WithAlphaFraction(.25f), wash.WithAlphaFraction(.36f))
            : wash.WithAlphaFraction(loading ? .12f : .055f);
        g.FillRoundedRect(bounds, 10f, fill);

        float rotation = 0f;
        if (loading && !hit.VisiblePart(bounds).IsEmpty)
        {
            _animate ??= LayeredWindow.ClientAreaAnimationsEnabled();
            if (_animate == true)
            {
                Running = true;
                rotation = _phase * (360f / FramesPerSecond);
            }
        }
        UiIcon icon = loading ? UiIcon.Refresh : state == DeviceConnectionState.Connect ? UiIcon.Link : UiIcon.Unlink;
        UiColor ink = enabled || loading ? theme.TextPrimary : theme.TextSecondary.WithAlphaFraction(.55f);
        g.DrawIcon(icon, bounds.Deflate(7f), ink, 2f, rotation);
    }
}
#endif
