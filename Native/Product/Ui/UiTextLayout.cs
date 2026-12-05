using System.Runtime.InteropServices;

namespace SonicRoute.Native.Ui;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct UiTextRange(uint Start, uint Length);

internal sealed unsafe class UiTextLayout : IDisposable
{
    private nint _layout;
    internal nint Handle => _layout;

    internal UiTextLayout(string text, float width, float fontSize, int weight, string family)
    {
        var shared = D2dSharedContext.Instance;
        nint format = shared.GetTextFormat(family, fontSize, weight, UiTextAlign.Leading, UiVertAlign.Top, true, false);
        _layout = shared.CreateTextLayout(text, format, width, float.MaxValue);
        if (_layout == 0) throw new InvalidOperationException("Could not create a DirectWrite text layout.");
        // Preserve normal line breaks and break long words only when they cannot fit on a line.
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)D2dSharedContext.Slot(_layout, 5))(_layout, 2);
    }

    internal float Height
    {
        get
        {
            DWriteTextMetrics metrics = default;
            D2dSharedContext.Check(((delegate* unmanaged[Stdcall]<nint, DWriteTextMetrics*, int>)D2dSharedContext.Slot(_layout, 60))
                (_layout, &metrics), "Get text metrics");
            return metrics.Height;
        }
    }

    internal void SetWeight(UiTextRange range, int weight) =>
        ((delegate* unmanaged[Stdcall]<nint, int, UiTextRange, int>)D2dSharedContext.Slot(_layout, 32))(_layout, weight, range);

    internal void SetFontFamily(UiTextRange range, string family)
    {
        fixed (char* name = family)
            ((delegate* unmanaged[Stdcall]<nint, char*, UiTextRange, int>)D2dSharedContext.Slot(_layout, 31))(_layout, name, range);
    }

    internal void Underline(UiTextRange range) =>
        ((delegate* unmanaged[Stdcall]<nint, int, UiTextRange, int>)D2dSharedContext.Slot(_layout, 36))(_layout, 1, range);

    internal void SetDrawingEffect(UiTextRange range, nint effect) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, UiTextRange, int>)D2dSharedContext.Slot(_layout, 38))(_layout, effect, range);

    internal int HitPosition(float x, float y)
    {
        HitMetrics metrics = default;
        int trailing = 0, inside = 0;
        ((delegate* unmanaged[Stdcall]<nint, float, float, int*, int*, HitMetrics*, int>)D2dSharedContext.Slot(_layout, 64))
            (_layout, x, y, &trailing, &inside, &metrics);
        return (int)(metrics.Position + (trailing != 0 ? metrics.Length : 0));
    }

    internal UiRect[] RangeBounds(UiTextRange range)
    {
        var hitTest = (delegate* unmanaged[Stdcall]<nint, uint, uint, float, float, HitMetrics*, uint, uint*, int>)
            D2dSharedContext.Slot(_layout, 66);
        HitMetrics first = default;
        uint count = 0;
        int hr = hitTest(_layout, range.Start, range.Length, 0, 0, &first, 1, &count);
        if (hr >= 0) return count == 0 ? [] : [first.Bounds];

        const int insufficientBuffer = unchecked((int)0x8007007A);
        if (hr != insufficientBuffer || count == 0) return [];
        var metrics = new HitMetrics[count];
        fixed (HitMetrics* buffer = metrics)
            if (hitTest(_layout, range.Start, range.Length, 0, 0, buffer, count, &count) < 0) return [];
        var bounds = new UiRect[count];
        for (int i = 0; i < bounds.Length; i++) bounds[i] = metrics[i].Bounds;
        return bounds;
    }

    public void Dispose() => D2dSharedContext.Release(ref _layout);

    [StructLayout(LayoutKind.Sequential)]
    private struct HitMetrics
    {
        public uint Position, Length;
        public float Left, Top, Width, Height;
        public uint BidiLevel;
        public int IsText, IsTrimmed;
        public readonly UiRect Bounds => new(Left, Top, Width, Height);
    }
}
