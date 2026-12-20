using System.IO.MemoryMappedFiles;
using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

// The producer may reuse a plane only after the corresponding surface.ack.
// No shared pointers are retained by D2D. A recreated target gets the full CPU copy.
internal sealed class PluginSurface : IDisposable
{
    private readonly MemoryMappedFile _map;
    private readonly MemoryMappedViewAccessor _reader;
    private readonly byte[] _pixels;
    private int _version;
    private UiRect _dirty;
    private readonly object _key = new();
    private readonly List<WeakReference<D2dTarget>> _targets = [];
    internal readonly int Width, Height;
    internal readonly string Name = "Local\\SonicRoute.UI." + Guid.NewGuid().ToString("N");

    internal PluginSurface(int width, int height)
    {
        PluginManifest.Check(width is > 0 and <= 16384 && height is > 0 and <= 16384 && width * height <= 33_554_432);
        Width = width;
        Height = height;
        _pixels = new byte[width * height * 4];
        _map = MemoryMappedFile.CreateNew(Name, 2L * _pixels.Length, MemoryMappedFileAccess.ReadWrite);
        try { _reader = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
        catch { _map.Dispose(); throw; }
    }

    internal bool Present(int plane, int x, int y, int w, int h)
    {
        PluginManifest.Check(plane is 0 or 1 && w > 0 && h > 0 && x >= 0 && y >= 0 && w <= Width - x && h <= Height - y);
        bool changed = !Ready;
        Span<byte> before = stackalloc byte[w * 4];
        for (int row = y; row < y + h; row++)
        {
            int offset = (row * Width + x) * 4;
            var line = _pixels.AsSpan(offset, w * 4);
            if (!changed) line.CopyTo(before);
            _reader.ReadArray(plane * _pixels.Length + offset, _pixels, offset, w * 4);
            for (int i = offset; i < offset + w * 4; i += 4)
            {
                byte alpha = _pixels[i + 3];
                _pixels[i] = Math.Min(_pixels[i], alpha);
                _pixels[i + 1] = Math.Min(_pixels[i + 1], alpha);
                _pixels[i + 2] = Math.Min(_pixels[i + 2], alpha);
            }
            if (!changed) changed = !before.SequenceEqual(line);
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
    public void Dispose() { ReleaseBitmaps(); _reader.Dispose(); _map.Dispose(); }
}
