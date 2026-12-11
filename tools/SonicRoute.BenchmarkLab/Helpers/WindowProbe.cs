using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.BenchmarkLab.Helpers;

internal static class WindowProbe
{
    private delegate bool EnumCallback(IntPtr window, IntPtr unused);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr unused);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_NULL = 0x0000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    public static IntPtr FindMainWindow(int processId)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner == processId && IsWindowVisible(window) && GetWindowRect(window, out var rect)
                && rect.Right - rect.Left >= 500 && rect.Bottom - rect.Top >= 300)
            { found = window; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static bool IsOwned(IntPtr hwnd, int pid) => hwnd != IntPtr.Zero && pid > 0 &&
        GetWindowThreadProcessId(hwnd, out uint owner) != 0 && owner == pid;

    public static bool TryCloseWindow(IntPtr hwnd, int pid) => IsOwned(hwnd, pid) && PostMessageW(hwnd, WM_CLOSE, UIntPtr.Zero, IntPtr.Zero);

    public static double? MeasureDispatch(long window, int pid)
    {
        IntPtr hwnd = (IntPtr)window;
        if (!IsOwned(hwnd, pid)) return null;
        long start = Stopwatch.GetTimestamp();
        bool ok = IsWindowResponsive(hwnd, 500);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return ok && IsOwned(hwnd, pid) ? elapsed : null;
    }

    public static bool IsWindowResponsive(IntPtr hwnd, uint timeoutMs = 1500)
    {
        if (hwnd == IntPtr.Zero) return false;
        return SendMessageTimeoutW(hwnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, timeoutMs, out _) != IntPtr.Zero;
    }

    public static async Task<bool> WaitForMainWindowAsync(Process process, CancellationToken token, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) return false;
            if (FindMainWindow(process.Id) != IntPtr.Zero) return true;
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        return false;
    }

    public static async Task<bool> WaitForMainWindowHiddenAsync(Process process, CancellationToken token, int timeoutMs = 4000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited) return false;
            if (FindMainWindow(process.Id) == IntPtr.Zero) return true;
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        return false;
    }
}
