using System.Buffers.Binary;
using System.Text;

namespace SonicRoute.AndroidAudio;

/// <summary>
/// Compact binary protocol ("input_v1" / "input_v2") carried inside SRAP DATA frames on an odd streamId.
/// Coordinates are normalized 0..65535 over the active display content rectangle.
/// </summary>
internal static class SrapInputProtocol
{
    internal const byte ProtocolVersion = 1;
    internal const byte ProtocolVersionV2 = 2;
    internal const string ProtocolId = "input_v1";
    internal const string ProtocolIdV2 = "input_v2";
    internal const int MaxPointers = 10;
    internal const int MaxTextUtf8Bytes = 2048;
    internal const int MaxBatchItems = 32;

    internal const byte OpTouch = 0x01;
    internal const byte OpScroll = 0x02;
    internal const byte OpNavAction = 0x03;
    internal const byte OpKeyEvent = 0x04;
    internal const byte OpTextCommit = 0x05;
    internal const byte OpPinchGesture = 0x06;
    internal const byte OpPointerReset = 0x07;
    internal const byte OpBatch = 0x08;

    internal const byte TouchDown = 0;
    internal const byte TouchUp = 1;
    internal const byte TouchMove = 2;
    internal const byte TouchCancel = 3;
    internal const byte TouchHoverMove = 4;

    internal const byte TouchFlagMouse = 1;

    internal const byte KeyDown = 0;
    internal const byte KeyUp = 1;

    internal const byte NavBack = 1;
    internal const byte NavHome = 2;
    internal const byte NavRecents = 3;
    internal const byte NavNotifications = 4;
    internal const byte NavQuickSettings = 5;
    internal const byte NavLockScreen = 6;
    internal const byte NavWakeScreen = 7;
    internal const byte NavPowerDialog = 8;
    internal const byte NavVolumeUp = 9;
    internal const byte NavVolumeDown = 10;

    internal const byte TextFlagReplaceSelection = 1;
    internal const byte TextFlagSubmitIme = 2;

    internal static ushort NormalizeCoordinate(int value, int extent)
    {
        if (extent <= 1) return 0;
        double clamped = Math.Clamp((double)value / (extent - 1), 0.0, 1.0);
        return (ushort)Math.Round(clamped * 65535.0);
    }

    internal static byte[] EncodeTouch(byte action, byte pointerId, ushort normX, ushort normY, float pressure, ushort buttons)
    {
        byte[] buf = new byte[12];
        buf[0] = ProtocolVersion;
        buf[1] = OpTouch;
        buf[2] = action;
        buf[3] = (byte)Math.Clamp((int)pointerId, 0, MaxPointers - 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), normY);
        ushort p = (ushort)Math.Round(Math.Clamp(pressure, 0f, 1f) * 65535f);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), p);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), buttons);
        return buf;
    }

    internal static byte[] EncodeTouchV2(
        byte action,
        byte pointerId,
        ushort normX,
        ushort normY,
        float pressure,
        ushort actionButton,
        ushort buttons,
        bool isMouse)
    {
        byte[] buf = new byte[15];
        buf[0] = ProtocolVersionV2;
        buf[1] = OpTouch;
        buf[2] = action;
        buf[3] = (byte)Math.Clamp((int)pointerId, 0, MaxPointers - 1);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), normY);
        ushort p = (ushort)Math.Round(Math.Clamp(pressure, 0f, 1f) * 65535f);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), p);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), actionButton);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), buttons);
        buf[14] = isMouse ? TouchFlagMouse : (byte)0;
        return buf;
    }

    internal static byte[] EncodeScroll(ushort normX, ushort normY, float hSteps, float vSteps)
    {
        short h = (short)Math.Clamp((int)Math.Round(hSteps * 1000f), -32000, 32000);
        short v = (short)Math.Clamp((int)Math.Round(vSteps * 1000f), -32000, 32000);
        byte[] buf = new byte[10];
        buf[0] = ProtocolVersion;
        buf[1] = OpScroll;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), normY);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), h);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(8, 2), v);
        return buf;
    }

    internal static byte[] EncodeScrollV2(ushort normX, ushort normY, float hSteps, float vSteps, ushort buttons)
    {
        short h = (short)Math.Clamp((int)Math.Round(hSteps * 1000f), -32000, 32000);
        short v = (short)Math.Clamp((int)Math.Round(vSteps * 1000f), -32000, 32000);
        byte[] buf = new byte[12];
        buf[0] = ProtocolVersionV2;
        buf[1] = OpScroll;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), normX);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), normY);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(6, 2), h);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(8, 2), v);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), buttons);
        return buf;
    }

    internal static byte[] EncodeNav(byte navCode) => [ProtocolVersion, OpNavAction, navCode];

    internal static byte[] EncodeKey(byte action, int keyCode, int repeat, int metaState)
    {
        byte[] buf = new byte[10];
        buf[0] = ProtocolVersion;
        buf[1] = OpKeyEvent;
        buf[2] = action;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)Math.Clamp(keyCode, 1, 1023));
        buf[5] = (byte)Math.Clamp(repeat, 0, 255);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(6, 4), metaState);
        return buf;
    }

    internal static byte[]? EncodeText(string text, byte flags = 0)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\0') >= 0) return null;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (utf8.Length is < 1 or > MaxTextUtf8Bytes) return null;
        byte[] buf = new byte[5 + utf8.Length];
        buf[0] = ProtocolVersion;
        buf[1] = OpTextCommit;
        buf[2] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)utf8.Length);
        utf8.CopyTo(buf.AsSpan(5));
        return buf;
    }

    internal static byte[] EncodePinch(ushort centerX, ushort centerY, ushort startSpan, ushort endSpan, ushort durationMs = 160)
    {
        byte[] buf = new byte[12];
        buf[0] = ProtocolVersion;
        buf[1] = OpPinchGesture;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), centerX);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), centerY);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), Math.Max((ushort)1, startSpan));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), Math.Max((ushort)1, endSpan));
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), Math.Clamp(durationMs, (ushort)50, (ushort)1000));
        return buf;
    }

    internal static byte[] EncodePointerReset() => [ProtocolVersion, OpPointerReset];

    internal static byte[] EncodeBatch(IReadOnlyList<byte[]> items)
    {
        int count = Math.Min(items.Count, MaxBatchItems);
        int total = 3;
        for (int i = 0; i < count; i++) total += 2 + items[i].Length;
        byte[] buf = new byte[total];
        buf[0] = ProtocolVersionV2;
        buf[1] = OpBatch;
        buf[2] = (byte)count;
        int offset = 3;
        for (int i = 0; i < count; i++)
        {
            byte[] item = items[i];
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), (ushort)item.Length);
            offset += 2;
            item.CopyTo(buf.AsSpan(offset));
            offset += item.Length;
        }
        return buf;
    }
}
