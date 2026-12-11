using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SonicRoute.BenchmarkLab.Core;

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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_NULL = 0x0000;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    internal sealed record VisibleWindowInfo(IntPtr Hwnd, string ClassName, string Title, int Width, int Height);

    public static List<VisibleWindowInfo> FindVisibleWindows(int processId)
    {
        var list = new List<VisibleWindowInfo>();
        var cls = new StringBuilder(128);
        var title = new StringBuilder(256);
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint owner);
            if (owner == processId && IsWindowVisible(window) && GetWindowRect(window, out var rect))
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (w > 20 && h > 20)
                {
                    cls.Clear();
                    title.Clear();
                    GetClassNameW(window, cls, cls.Capacity);
                    GetWindowTextW(window, title, title.Capacity);
                    list.Add(new VisibleWindowInfo(window, cls.ToString(), title.ToString(), w, h));
                }
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static IntPtr FindMainWindow(int processId)
    {
        IntPtr found = IntPtr.Zero;
        foreach (var w in FindVisibleWindows(processId))
        {
            // Main window is >=500x300 and has a SonicRoute version/product title (or is the primary large app window).
            if (w.Width >= 500 && w.Height >= 300)
            {
                found = w.Hwnd;
                break;
            }
        }
        return found;
    }

    public static List<VisibleWindowInfo> FindQuickPanelWindows(int processId)
    {
        // QuickPanel (and Full's companion DevicePanel) are visible SonicRoute.NativeUi.LayeredWindow windows
        // narrower than the main settings window (>=200x120 and <500 wide, or non-main layered panel).
        return FindVisibleWindows(processId)
            .Where(w => w.ClassName.Contains("LayeredWindow", StringComparison.OrdinalIgnoreCase)
                && w.Width >= 180 && w.Height >= 100
                && !(w.Width >= 500 && w.Height >= 300 && w.Title.StartsWith("SonicRoute", StringComparison.OrdinalIgnoreCase)))
            .ToList();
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

    private static async Task<bool> PollConditionAsync(Process process, Func<bool> predicate, CancellationToken token, int timeoutMs)
    {
        bool hiRes = NativeMethods.timeBeginPeriod(1) == 0;
        try
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited) return false;
                if (predicate()) return true;
                await Task.Delay(2, token).ConfigureAwait(false);
            }
            return false;
        }
        finally
        {
            if (hiRes) NativeMethods.timeEndPeriod(1);
        }
    }

    public static Task<bool> WaitForMainWindowAsync(Process process, CancellationToken token, int timeoutMs = 5000) =>
        PollConditionAsync(process, () => FindMainWindow(process.Id) != IntPtr.Zero, token, timeoutMs);

    public static Task<bool> WaitForMainWindowHiddenAsync(Process process, CancellationToken token, int timeoutMs = 4000) =>
        PollConditionAsync(process, () => FindMainWindow(process.Id) == IntPtr.Zero, token, timeoutMs);

    public static Task<bool> WaitForQuickPanelAsync(Process process, CancellationToken token, int timeoutMs = 4000) =>
        PollConditionAsync(process, () => FindQuickPanelWindows(process.Id).Count > 0, token, timeoutMs);

    public static Task<bool> WaitForQuickPanelHiddenAsync(Process process, CancellationToken token, int timeoutMs = 4000) =>
        PollConditionAsync(process, () => FindQuickPanelWindows(process.Id).Count == 0, token, timeoutMs);
}
