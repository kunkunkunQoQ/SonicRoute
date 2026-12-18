using System.Runtime.InteropServices;

// A plugin can replace this static control with its own top-level swap chain.
internal sealed class Dock : IDisposable
{
    private nint _window;
    internal long Open()
    {
        if (_window!=0) return _window;
        var ready=new TaskCompletionSource<nint>();
        new Thread(()=>
        {
            SetThreadDpiAwarenessContext(-4);
            var hwnd=CreateWindowExW(0x08000080,"STATIC","Signal Studio  /  Win32",0x80800201,
                0,0,200,64,0,0,0,0);
            ready.SetResult(hwnd);
            while (hwnd!=0 && GetMessageW(out var msg,0,0,0)>0)
            {
                if (msg.Message==0x10) break;
                DispatchMessageW(ref msg);
            }
            if (hwnd!=0) DestroyWindow(hwnd);
        }) { IsBackground=true }.Start();
        _window=ready.Task.GetAwaiter().GetResult();
        return _window;
    }
    internal void Sync(string value)
    {
        if (_window==0) return;
        var a=value.Split(',').Select(long.Parse).ToArray();
        if (a[6]==0 || a[7]!=0) { Hide(); return; }
        SetThreadDpiAwarenessContext(-4);
        SetWindowLongPtrW(_window,-8,(nint)a[0]); // GWLP_HWNDPARENT
        SetWindowPos(_window,0,(int)(a[1]+a[3]),(int)a[2],(int)(200*a[5]/96),(int)(64*a[5]/96),0x0054);
    }
    internal void Hide() { if (_window!=0) ShowWindowAsync(_window,0); }
    public void Dispose() { if (_window!=0) PostMessageW(_window,0x10,0,0); }

    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint H; public uint Message; public nuint W; public nint L; public int Time,X,Y,Private; }
    [DllImport("user32",CharSet=CharSet.Unicode)] private static extern nint CreateWindowExW(uint ex,string cls,string name,uint style,int x,int y,int width,int height,nint owner,nint menu,nint instance,nint param);
    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] private static extern nint SetWindowLongPtrW(nint hwnd,int index,nint value);
    [DllImport("user32")] private static extern int SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
    [DllImport("user32")] private static extern int ShowWindowAsync(nint hwnd,int command);
    [DllImport("user32")] private static extern int GetMessageW(out Msg msg,nint hwnd,uint min,uint max);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Msg msg);
    [DllImport("user32")] private static extern int PostMessageW(nint hwnd,uint msg,nuint w,nint l);
    [DllImport("user32")] private static extern int DestroyWindow(nint hwnd);
}
