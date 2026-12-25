using System.IO.MemoryMappedFiles;
using System.Runtime.Intrinsics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

// The producer may reuse a plane only after the corresponding surface.ack.
// No shared pointers are retained by D2D. A recreated target gets the full CPU copy.
internal sealed unsafe class PluginSurface : IDisposable
{
    private static readonly Vector128<byte> AlphaShuffle =
        Vector128.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _reader;
    private byte* _mappedBase;
    private bool _disposed;
    private readonly byte[] _pixels;
    private int _version;
    private UiRect _dirty;
    private readonly object _key = new();
    private readonly List<WeakReference<D2dTarget>> _targets = [];
    internal readonly int Width, Height;
    internal readonly string Name = "Local\\SonicRoute.UI." + Guid.NewGuid().ToString("N");

    internal PluginSurface(int width, int height)
    {
        PluginManifest.Check(width is > 0 and <= 16384 && height is > 0 and <= 16384 && (long)width * height <= 33_554_432);
        Width = width;
        Height = height;
        _pixels = new byte[width * height * 4];
        _map = MemoryMappedFile.CreateNew(Name, 2L * _pixels.Length, MemoryMappedFileAccess.ReadWrite);
        try
        {
            _reader = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            byte* raw = null;
            _reader.SafeMemoryMappedViewHandle.AcquirePointer(ref raw);
            _mappedBase = raw + _reader.PointerOffset;
        }
        catch
        {
            _reader?.Dispose();
            _map.Dispose();
            throw;
        }
    }

    internal bool Present(int plane, int x, int y, int w, int h)
    {
        PluginManifest.Check(!_disposed && plane is 0 or 1 && w > 0 && h > 0 && x >= 0 && y >= 0 && w <= Width - x && h <= Height - y);
        bool changed = !Ready;
        byte* planeBase = _mappedBase + (nuint)plane * (nuint)_pixels.Length;
        int rowBytes = w * 4;
        fixed (byte* dstBase = _pixels)
        {
            for (int row = y; row < y + h; row++)
            {
                nuint offset = (nuint)(row * Width + x) * 4;
                byte* src = planeBase + offset;
                byte* dst = dstBase + offset;
                int i = 0;
                if (Vector128.IsHardwareAccelerated && rowBytes >= 16)
                {
                    int limit = rowBytes - 16;
                    for (; i <= limit; i += 16)
                    {
                        var v = Vector128.Load(src + i);
                        var alpha = Vector128.Shuffle(v, AlphaShuffle);
                        var clamped = Vector128.Min(v, alpha);
                        if (!changed && Vector128.Load(dst + i) != clamped) changed = true;
                        clamped.Store(dst + i);
                    }
                }
                for (; i < rowBytes; i += 4)
                {
                    byte a = src[i + 3];
                    byte b = Math.Min(src[i], a);
                    byte g = Math.Min(src[i + 1], a);
                    byte r = Math.Min(src[i + 2], a);
                    if (!changed && (dst[i] != b || dst[i + 1] != g || dst[i + 2] != r || dst[i + 3] != a))
                        changed = true;
                    dst[i] = b;
                    dst[i + 1] = g;
                    dst[i + 2] = r;
                    dst[i + 3] = a;
                }
            }
        }
        if (!changed) return false;
        _dirty = new(x, y, w, h);
        _version++;
        return true;
    }

    internal ReadOnlySpan<byte> Pixels => _pixels;
    internal bool Ready => _version != 0;
    internal void Draw(D2dTarget g, UiRect rect)
    {
        bool found = false;
        for (int i = _targets.Count - 1; i >= 0; i--)
            if (!_targets[i].TryGetTarget(out var target)) _targets.RemoveAt(i);
            else found |= target == g;
        if (!found) _targets.Add(new(g));
        g.DrawBgraBitmap(_key, _pixels, Width, Height, rect, version: _version, dirty: _dirty);
    }
    internal void ReleaseBitmaps()
    {
        foreach (var weak in _targets)
            if (weak.TryGetTarget(out var target)) target.DropPluginBitmap(_key);
        _targets.Clear();
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBitmaps();
        if (_mappedBase != null)
        {
            _mappedBase = null;
            _reader.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        _reader.Dispose();
        _map.Dispose();
    }
}
