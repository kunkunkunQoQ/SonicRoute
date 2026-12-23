using System.Runtime.InteropServices;

namespace SonicRoute.Native.Graphics;

[StructLayout(LayoutKind.Sequential)]
internal struct WinRect(int left,int top,int right,int bottom)
{
    internal int Left=left, Top=top, Right=right, Bottom=bottom;
    internal readonly int Width => Right-Left;
    internal readonly int Height => Bottom-Top;
}
