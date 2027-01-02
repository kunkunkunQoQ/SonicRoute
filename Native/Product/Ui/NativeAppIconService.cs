using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Ui;

/// <summary>
/// Non-blocking Win32 + WIC app icon bitmap cache producing premultiplied BGRA32 bitmaps for Direct2D.
/// Supports custom imported icons, 5-second negative caching, elevated WM_GETICON fallback, and stock-icon filtering.
/// Bounded to MaxEntries with zero GDI+/System.Drawing usage.
/// </summary>
internal static class NativeAppIconService
{
    public readonly record struct IconBitmap(byte[] BgraPixels, int Width, int Height);

    private const int MaxEntries = 96;
    private const long NegativeCacheMs = 5000;

    private static readonly object Gate = new();
    private static readonly System.Threading.Lock ShellInit = new();
    private static volatile bool _shellReady;
    private static readonly Dictionary<string, IconBitmap> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> NegativeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> Order = new();
    private static readonly Dictionary<string, IconLoad> InFlight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<byte[], IconLoad> PngIcons = new();
    private static readonly Lazy<int> StockAppIconHash = new(ReadStockDefaultIconHash);

    internal static void ReleaseIdleResources()
    {
        // Only drop cached pixels. Windows Link may still be waiting for an
        // in-flight extraction even when all local windows are hidden.
        lock (Gate)
        {
            Cache.Clear();
            Order.Clear();
            NegativeCache.Clear();
            PngIcons.Clear();
        }
    }

    private sealed class IconLoad
    {
        internal HashSet<Action>? Listeners;
        internal bool Completed;
        internal IconBitmap? Bitmap;

        internal void AddListener(Action? listener)
        {
            if (listener != null) (Listeners ??= []).Add(listener);
        }
    }

    // The source snapshot owns the PNG. A refresh that reuses it also reuses its decoded icon.
    public static IconBitmap? GetPngIcon(byte[] png, Action? onLoaded)
    {
        IconLoad load;
        lock (Gate)
        {
            if (PngIcons.TryGetValue(png, out var existing))
            {
                if (!existing.Completed) existing.AddListener(onLoaded);
                return existing.Bitmap;
            }
            load = new IconLoad();
            load.AddListener(onLoaded);
            PngIcons.Add(png, load);
        }

        _ = Task.Run(() =>
        {
            IconBitmap? bitmap = null;
            try
            {
                if (UiBitmap.TryDecodePng(png, 48, out byte[] pixels, out int w, out int h))
                    bitmap = new IconBitmap(pixels, w, h);
            }
            catch { }

            HashSet<Action>? listeners;
            lock (Gate)
            {
                load.Bitmap = bitmap;
                load.Completed = true;
                listeners = load.Listeners;
                load.Listeners = null;
            }
            if (bitmap.HasValue) NotifyLoaded(listeners);
        });
        return null;
    }

    // Call under Gate. A second visible surface can wait on the same icon extraction.
    private static bool BeginLoad(string key, Action? onLoaded)
    {
        bool start = !InFlight.TryGetValue(key, out var load);
        if (load == null) InFlight.Add(key, load = new IconLoad());
        load.AddListener(onLoaded);
        return start;
    }

    private static void EndLoad(string key, bool loaded)
    {
        IconLoad? load;
        lock (Gate) InFlight.Remove(key, out load);
        if (loaded) NotifyLoaded(load?.Listeners);
    }

    private static void NotifyLoaded(HashSet<Action>? listeners)
    {
        if (listeners == null) return;
        foreach (var listener in listeners)
            try { listener(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message); }
    }

    public static void InvalidateCustomIcon(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return;
        lock (Gate)
        {
            string key = "custom:" + fileName.Trim();
            if (Cache.Remove(key))
                for (var node = Order.First; node != null; node = node.Next)
                    if (StringComparer.OrdinalIgnoreCase.Equals(node.Value, key)) { Order.Remove(node); break; }
            NegativeCache.Remove(key);
        }
    }

    // Coalesce notifications from concurrent workers before posting to the window thread.
    internal static Action RepaintOnLoad(Product.IMainThread owner, Action invalidate)
    {
        int pending = 0;
        Action paint = () =>
        {
            Volatile.Write(ref pending, 0);
            invalidate();
        };
        return () =>
        {
            if (Interlocked.Exchange(ref pending, 1) == 0 && !owner.TryPost(paint))
                Volatile.Write(ref pending, 0);
        };
    }

    // No listener until the row is actually drawn. Never wait for icons in a snapshot reader.
    internal static void Prefetch(AppConfig config, List<AudioAppInfo> apps, bool panel)
    {
        int remaining = 8;
        foreach (var app in apps)
        {
            if (app.IsExternal || app.AudioGroupId != null || app.ProcessId == 0 ||
                (panel && !Product.ProductAudio.IsLocalQuickPanelApp(app, config))) continue;
            if (AppIconFiles.GetFileName(config, app) is { } file)
                GetCustomIcon(file, null);
            else
                GetAppIcon((int)app.ProcessId, app.IconPath, app.ProcessName, null, app.AppIdentityKey);
            if (--remaining == 0) break;
        }
    }

    internal static IconBitmap? GetAppIcon(AppConfig config, AudioAppInfo app, Action? onLoaded = null)
    {
        if (app.IsExternal)
            return AppIconFiles.GetFileName(config, app) is { } file ? GetCustomIcon(file, onLoaded) : null;
        return GetAppIcon(config, (int)app.ProcessId, app.IconPath, app.ProcessName, onLoaded, app.IconKey);
    }

    public static IconBitmap? GetAppIcon(AppConfig? config, int pid, string? iconPath, string? processName, Action? onLoaded = null, string? iconKey = null)
    {
        if (config != null && AppIconFiles.GetFileName(config, iconKey, processName) is { } customFile
            && GetCustomIcon(customFile, onLoaded) is { } custom) return custom;
        return GetAppIcon(pid, iconPath, processName, onLoaded, iconKey);
    }

    public static IconBitmap? GetCustomIcon(string customFile, Action? onLoaded) =>
        Lookup("custom:" + customFile, onLoaded, customFile: customFile);

    internal static bool IsExecutableKey([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? key) =>
        key != null && key.StartsWith("exe:", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(key.AsSpan(4));

    public static IconBitmap? GetAppIcon(int pid, string? processPath, string? processName, Action? onLoaded = null, string? identity = null)
    {
        // Prefer explicit session icons. Otherwise reuse the catalog's executable path, never an AUMID.
        string? fileKey = !string.IsNullOrWhiteSpace(processPath) ? "exe:" + processPath.Trim()
            : pid > 0 && IsExecutableKey(identity) ? identity : null;
        return fileKey == null && pid <= 0 ? null : Lookup(fileKey, onLoaded, pid, processName);
    }

    private static IconBitmap? Lookup(string? fileKey, Action? onLoaded, int pid = 0, string? name = null, string? customFile = null)
    {
        string key;
        bool windowOnly = false;
        lock (Gate)
        {
            if (fileKey != null)
            {
                if (Cache.TryGetValue(fileKey, out var file)) return file;
                windowOnly = FailedRecently(fileKey);
                if (windowOnly && pid <= 0) return null;
            }
            if (fileKey == null || windowOnly)
            {
                key = $"pid:{pid}:{name}";
                if (Cache.TryGetValue(key, out var cached)) return cached;
                if (FailedRecently(key)) return null;
            }
            else key = fileKey;
            if (!BeginLoad(key, onLoaded)) return null;
        }
        QueueLoad(key, pid, name, customFile, windowOnly);
        return null;
    }

    private static bool FailedRecently(string key) =>
        NegativeCache.TryGetValue(key, out long at) && Environment.TickCount64 - at < NegativeCacheMs;

    // Keep the worker closure out of the per-frame cache-hit path.
    private static void QueueLoad(string key, int pid, string? name, string? customFile, bool windowOnly)
    {
        _ = Task.Run(() =>
        {
            bool loaded = false;
            string resultKey = key;
            try
            {
                if (customFile != null)
                {
                    if (UiBitmap.TryDecodePng(AppIconFiles.ReadPng(customFile), 64, out byte[] pixels, out int w, out int h))
                    {
                        PutCache(key, new IconBitmap(pixels, w, h));
                        loaded = true;
                    }
                    return;
                }

                bool byFile = key.StartsWith("exe:", StringComparison.OrdinalIgnoreCase);
                string? exe = byFile ? key[4..] : windowOnly ? null : TryResolveProcessPath(pid);
                if (exe != null && TryExtractFileIcon(exe, out var file) && !IsStockDefaultIcon(file))
                {
                    PutCache(key, file);
                    loaded = true;
                }
                else if (pid > 0)
                {
                    // A window icon can vary between processes sharing one executable.
                    if (byFile) resultKey = $"pid:{pid}:{name}";
                    if (TryExtractWindowIcon(pid, out var window))
                    {
                        PutCache(resultKey, window);
                        loaded = true;
                    }
                }
            }
            catch { }
            finally
            {
                if (!loaded) PutNegative(resultKey);
                if (key != resultKey) PutNegative(key);
                // Another PID waiting on the same file must now check its own window.
                EndLoad(key, loaded || key != resultKey);
            }
        });
    }

    private static void PutCache(string key, IconBitmap bmp)
    {
        lock (Gate)
        {
            NegativeCache.Remove(key);
            if (Cache.ContainsKey(key)) { Cache[key] = bmp; return; }
            if (Cache.Count == MaxEntries && Order.First is { } oldest)
            {
                Cache.Remove(oldest.Value);
                Order.RemoveFirst();
            }
            Cache[key] = bmp;
            Order.AddLast(key);
        }
    }

    private static void PutNegative(string key)
    {
        lock (Gate)
        {
            if (NegativeCache.Count == MaxEntries && !NegativeCache.ContainsKey(key))
            {
                string? oldest = null;
                long oldestTime = long.MaxValue;
                foreach (var failure in NegativeCache)
                    if (failure.Value < oldestTime) { oldest = failure.Key; oldestTime = failure.Value; }
                if (oldest != null) NegativeCache.Remove(oldest);
            }
            NegativeCache[key] = Environment.TickCount64;
        }
    }

    internal static string? TryResolveProcessPath(int pid)
    {
        nint hProc = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, (uint)pid);
        if (hProc == 0)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 5 /*ERROR_ACCESS_DENIED*/)
                SonicRoute.Native.Product.AudioDiagnostics.ReportProcessFlag(pid, SonicRoute.Native.Product.AudioDiagnosticFlags.ProtectedProcessFallback, err);
            return null;
        }
        SonicRoute.Native.Product.AudioDiagnostics.ClearProcessFlag(pid, SonicRoute.Native.Product.AudioDiagnosticFlags.ProtectedProcessFallback);
        try
        {
            int cap = 512;
            while (cap <= 4096)
            {
                char[] buf = new char[cap];
                uint len = (uint)buf.Length;
                if (QueryFullProcessImageNameW(hProc, 0, buf, ref len) && len > 0)
                    return new string(buf, 0, (int)len);
                if (Marshal.GetLastWin32Error() != 122 /*ERROR_INSUFFICIENT_BUFFER*/) break;
                cap *= 2;
            }
        }
        finally
        {
            CloseHandle(hProc);
        }
        return null;
    }

    internal static bool TryExtractFileIcon(string path, out IconBitmap result, bool premultiply = true)
    {
        result = default;
        if (!File.Exists(path)) return false;

        // Ordinary desktop apps already carry their large icon. Reading that one
        // resource avoids initializing the Shell's process-wide system image lists.
        // Keep Shell resolution for packaged apps, explicit imports and failures.
        if (premultiply && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
            && TryReadResourceIcon(path, 0, out result))
            return true;

        // Concurrent first calls to SHGetFileInfo can return no icon until the shell has
        // initialized its image list. Only the first successful lookup needs isolation.
        // Never hold the bitmap cache lock during shell I/O.
        if (!_shellReady)
        {
            lock (ShellInit)
            {
                if (!_shellReady)
                {
                    _shellReady = ReadFileIcon(path, out result, premultiply);
                    return _shellReady;
                }
            }
        }
        return ReadFileIcon(path, out result, premultiply);
    }

    private static bool ReadFileIcon(string path, out IconBitmap result, bool premultiply)
    {
        result = default;
        var shfi = new ShFileInfo();
        const uint flags = 0x000000100 /*SHGFI_ICON*/ | 0x000000000 /*SHGFI_LARGEICON*/;
        if (SHGetFileInfoW(path, 0, ref shfi, (uint)Marshal.SizeOf<ShFileInfo>(), flags) == 0 || shfi.HIcon == 0)
            return false;

        try { return TryReadIconPixels(shfi.HIcon, out result, premultiply); }
        finally { DestroyIcon(shfi.HIcon); }
    }

    private static bool TryExtractWindowIcon(int pid, out IconBitmap result)
    {
        result = default;
        nint foundHwnd = 0;
        EnumWindows((h, _) =>
        {
            SonicRoute.Native.Product.ShellNative.GetWindowThreadProcessId(h, out uint wPid);
            if ((int)wPid == pid && IsWindowVisible(h))
            {
                foundHwnd = h;
                return false;
            }
            return true;
        }, 0);
        if (foundHwnd == 0) return false;

        nint hIcon = 0;
        if (SendMessageTimeoutW(foundHwnd, 0x007F /*WM_GETICON*/, 1 /*ICON_BIG*/, 0, 2 /*SMTO_ABORTIFHUNG*/, 120, out nint big) != 0 && big != 0)
            hIcon = big;
        else if (SendMessageTimeoutW(foundHwnd, 0x007F, 0 /*ICON_SMALL*/, 0, 2, 120, out nint small) != 0 && small != 0)
            hIcon = small;
        else
            hIcon = GetClassLongPtrW(foundHwnd, -14 /*GCLP_HICON*/);

        if (hIcon == 0) return false;
        return TryReadIconPixels(hIcon, out result);
    }

    private static bool IsStockDefaultIcon(IconBitmap bmp)
    {
        int stockHash = StockAppIconHash.Value;
        if (stockHash == 0) return false;
        return ComputePixelsHash(bmp) == stockHash;
    }

    private static int ReadStockDefaultIconHash()
    {
        try
        {
            string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (TryReadResourceIcon(Path.Combine(sys, "imageres.dll"), 11, out var stock))
                return ComputePixelsHash(stock);
        }
        catch { }
        return 0;
    }

    private static bool TryReadResourceIcon(string path, int index, out IconBitmap bitmap)
    {
        bitmap = default;
        if (ExtractIconExW(path, index, out nint icon, 0, 1) != 1 || icon == 0) return false;
        try { return TryReadIconPixels(icon, out bitmap); }
        finally { DestroyIcon(icon); }
    }

    private static int ComputePixelsHash(IconBitmap bmp)
    {
        var hc = new HashCode();
        hc.Add(bmp.Width);
        hc.Add(bmp.Height);
        int step = Math.Max(4, bmp.BgraPixels.Length / 128);
        for (int i = 0; i < bmp.BgraPixels.Length; i += step)
            hc.Add(bmp.BgraPixels[i]);
        return hc.ToHashCode();
    }

    private static unsafe bool TryReadIconPixels(nint hIcon, out IconBitmap result, bool premultiply = true)
    {
        result = default;
        if (!GetIconInfo(hIcon, out var ii)) return false;
        try
        {
            nint colorBmp = ii.HbmColor;
            if (colorBmp == 0) return false;
            var bmpInfo = new BitmapStruct();
            if (GetObjectW(colorBmp, Marshal.SizeOf<BitmapStruct>(), ref bmpInfo) == 0) return false;
            int w = bmpInfo.BmWidth;
            int h = Math.Abs(bmpInfo.BmHeight);
            if (w <= 0 || h <= 0 || w > 256 || h > 256) return false;

            byte[] pixels = new byte[w * h * 4];
            var bmi = new BitmapInfoHeader
            {
                BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                BiWidth = w,
                BiHeight = -h,
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0,
            };

            nint hdc = GetDC(0);
            try
            {
                fixed (byte* p = pixels)
                {
                    if (GetDIBits(hdc, colorBmp, 0, (uint)h, (nint)p, ref bmi, 0) == 0)
                        return false;
                }

                bool anyAlpha = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0) { anyAlpha = true; break; }
                }

                if (!anyAlpha && ii.HbmMask != 0)
                {
                    byte[] mask = new byte[w * h * 4];
                    fixed (byte* pm = mask)
                    {
                        GetDIBits(hdc, ii.HbmMask, 0, (uint)h, (nint)pm, ref bmi, 0);
                    }
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        bool transparent = mask[i] > 128 && mask[i + 1] > 128 && mask[i + 2] > 128;
                        pixels[i + 3] = transparent ? (byte)0 : (byte)255;
                    }
                }
            }
            finally
            {
                ReleaseDC(0, hdc);
            }

            if (premultiply) UiBitmap.Premultiply(pixels);
            result = new IconBitmap(pixels, w, h);
            return true;
        }
        finally
        {
            if (ii.HbmColor != 0) DeleteObject(ii.HbmColor);
            if (ii.HbmMask != 0) DeleteObject(ii.HbmMask);
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint HIcon; public int IIcon; public uint DwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string SzDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string SzTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public bool FIcon; public uint XHotspot, YHotspot; public nint HbmMask, HbmColor; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapStruct { public int BmType, BmWidth, BmHeight, BmWidthBytes; public ushort BmPlanes, BmBitsPixel; public nint BmBits; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize; public int BiWidth, BiHeight; public ushort BiPlanes, BiBitCount;
        public uint BiCompression, BiSizeImage; public int BiXPelsPerMeter, BiYPelsPerMeter; public uint BiClrUsed, BiClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint SHGetFileInfoW(string path, uint attrs, ref ShFileInfo psfi, uint cbSize, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int idx, out nint large, nint small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint hIcon, out IconInfo info);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nuint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern nint GetClassLongPtrW(nint hwnd, int idx);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(nint obj, int size, ref BitmapStruct bmp);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint lines, nint bits, ref BitmapInfoHeader bmi, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] exeName, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
