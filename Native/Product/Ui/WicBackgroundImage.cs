using SonicRoute.Native.Graphics;

namespace SonicRoute.Native.Ui;

internal sealed unsafe class WicBackgroundImage : IDisposable
{
    internal static readonly Guid BitmapLockInterface = new("00000123-a8f2-4877-ba0a-fd2b6645fb94");
    private static readonly Guid Pbgra = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    private readonly ComPtr _bitmap;
    private readonly ComPtr _lock;
    internal nint Lock => _lock.Handle;
    internal nint Pixels { get; }
    internal int Stride { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal float AspectRatio { get; }
    internal bool FullResolution { get; }
    internal event Action<WicBackgroundImage>? Disposing;

    private WicBackgroundImage(ComPtr bitmap, ComPtr bitmapLock, nint pixels, int stride, int width, int height,
        float aspectRatio, bool fullResolution)
    {
        _bitmap = bitmap;
        _lock = bitmapLock;
        Pixels = pixels;
        Stride = stride;
        Width = width;
        Height = height;
        AspectRatio = aspectRatio;
        FullResolution = fullResolution;
    }

    // The WIC lock remains on the render thread and can back several Direct2D targets.
    internal static WicBackgroundImage? Load(string path, int targetWidth, int targetHeight)
    {
        if (!WicIconLoader.TryCreateFactory(out nint factoryHandle)) return null;
        using var factory = new ComPtr(factoryHandle);
        nint decoderHandle = 0;
        fixed (char* name = path)
        {
            if (((delegate* unmanaged[Stdcall]<nint, char*, nint, uint, uint, nint*, int>)Slot(factoryHandle, 3))
                (factoryHandle, name, 0, 0x80000000, 0, &decoderHandle) < 0) return null;
        }
        return LoadFrame(factoryHandle, decoderHandle, targetWidth, targetHeight);
    }

    internal static bool IsValid(ReadOnlySpan<byte> bytes)
    {
        int initialized = Win32Native.CoInitializeEx(0, Win32Native.COINIT_APARTMENTTHREADED);
        if (initialized < 0 && initialized != Win32Native.RPC_E_CHANGED_MODE) return false;
        try
        {
            if (!WicIconLoader.TryCreateFactory(out nint factoryHandle)) return false;
            using var factory = new ComPtr(factoryHandle);
            nint streamHandle = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factoryHandle, 14))(factoryHandle, &streamHandle) < 0)
                return false;
            fixed (byte* input = bytes)
            {
                using var stream = new ComPtr(streamHandle);
                if (((delegate* unmanaged[Stdcall]<nint, byte*, uint, int>)Slot(streamHandle, 16))(streamHandle, input, (uint)bytes.Length) < 0)
                    return false;
                nint decoderHandle = 0;
                if (((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint*, int>)Slot(factoryHandle, 4))
                    (factoryHandle, streamHandle, 0, 0, &decoderHandle) < 0) return false;
                using var image = LoadFrame(factoryHandle, decoderHandle, 128, 128);
                return image != null;
            }
        }
        finally { if (initialized >= 0) Win32Native.CoUninitialize(); }
    }

    private static WicBackgroundImage? LoadFrame(nint factoryHandle, nint decoderHandle, int targetWidth, int targetHeight)
    {
        using var decoder = new ComPtr(decoderHandle);
        nint frameHandle = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(decoderHandle, 13))
            (decoderHandle, 0, &frameHandle) < 0) return null;
        using var frame = new ComPtr(frameHandle);

        uint width = 0, height = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Slot(frameHandle, 3))
            (frameHandle, &width, &height) < 0 || width == 0 || height == 0 ||
            width > 32768 || height > 32768 || (ulong)width * height > 100_000_000)
            return null;

        nint converterHandle = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factoryHandle, 10))
            (factoryHandle, &converterHandle) < 0) return null;
        using var converter = new ComPtr(converterHandle);
        Guid format = Pbgra;
        // Scale premultiplied pixels so RGB stored under zero alpha cannot bleed into edges.
        if (((delegate* unmanaged[Stdcall]<nint, nint, Guid*, int, nint, double, int, int>)Slot(converterHandle, 8))
            (converterHandle, frameHandle, &format, 0, 0, 0, 0) < 0) return null;

        var (dstW, dstH) = DecodeSize((int)width, (int)height, targetWidth, targetHeight);
        nint source = converterHandle;
        nint scalerHandle = 0;
        bool fullSize = dstW == width && dstH == height;
        if (!fullSize && ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factoryHandle, 11))
            (factoryHandle, &scalerHandle) < 0) return null;
        using var scaler = new ComPtr(scalerHandle);
        if (!fullSize)
        {
            if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, int, int>)Slot(scalerHandle, 8))
                (scalerHandle, source, (uint)dstW, (uint)dstH, 3 /* Fant */) < 0) return null;
            source = scalerHandle;
        }

        nint bitmapHandle = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Slot(factoryHandle, 18))
            (factoryHandle, source, 2 /* CacheOnLoad */, &bitmapHandle) < 0) return null;
        using var bitmap = new ComPtr(bitmapHandle);
        nint lockHandle = 0;
        if (((delegate* unmanaged[Stdcall]<nint, nint, uint, nint*, int>)Slot(bitmapHandle, 8))
            (bitmapHandle, 0, 1 /* read */, &lockHandle) < 0) return null;
        using var bitmapLock = new ComPtr(lockHandle);
        uint stride = 0, bytes = 0;
        nint pixels = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(lockHandle, 4))(lockHandle, &stride) < 0 ||
            ((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(lockHandle, 5))(lockHandle, &bytes, &pixels) < 0 ||
            pixels == 0 || stride < dstW * 4L || bytes < stride * (dstH - 1L) + dstW * 4L)
            return null;

        return new WicBackgroundImage(new ComPtr(bitmap.Detach()), new ComPtr(bitmapLock.Detach()),
            pixels, (int)stride, dstW, dstH, (float)width / height, fullSize);
    }

    internal static (int Width, int Height) DecodeSize(int width, int height, int targetWidth, int targetHeight)
    {
        double scale = Math.Min(1, Math.Max((double)targetWidth / width, (double)targetHeight / height));
        scale = Math.Min(scale, 3072d / Math.Max(width, height));
        scale = Math.Min(scale, Math.Sqrt(4_194_304d / ((long)width * height)));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static nint Slot(nint instance, int slot) => (nint)D2dSharedContext.Slot(instance, slot);

    public void Dispose()
    {
        Disposing?.Invoke(this);
        _lock.Dispose();
        _bitmap.Dispose();
    }
}
