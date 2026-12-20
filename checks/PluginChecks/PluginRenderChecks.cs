using System.Runtime.InteropServices;
using SonicRoute.Native.Product;
using SonicRoute.Native.Ui;

internal static class PluginRenderChecks
{
    // A private DIB exercises the actual D2D DC target and ID2D1Bitmap dirty upload
    // without a visible HWND or a GPU-specific screenshot baseline.
    internal static void WithDib(Action<nint, nint, D2dTarget> draw)
    {
        nint dc=CreateCompatibleDC(0);
        nint dib=CreateDIBSection(dc,[40,64,-64,1 | (32<<16),0,0,0,0,0,0],0,out var bits,0,0);
        nint old=SelectObject(dc,dib);
        try
        {
            using var target=new D2dTarget(D2dSharedContext.Instance);
            draw(dc, bits, target);
        }
        finally
        {
            SelectObject(dc,old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    internal static void Run(PluginView view, LayeredWindow window,Action<bool,string> check) =>
        WithDib((dc,bits,target) =>
        {
            var theme=new UiThemePalette();
            var input=window.PluginInput=new PluginInput(window);
            bool Draw()
            {
                target.BeginDraw(dc,64,64,96);
                input.Begin();
                bool painted=PluginPainter.Paint(window,target,theme,new(0,0,64,64),view);
                input.End();
                check(target.EndDraw(),"D2D end draw");
                GdiFlush();
                return painted;
            }
            check(!Draw(),"empty OSD canvas falls through to native drawing");
            using var doc=System.Text.Json.JsonDocument.Parse("""
                [{"op":"clip","w":32,"h":32},{"op":"transform","m":[2,0,0,2,4,4]},
                {"op":"rect","color":"#FF0000","w":20,"h":20},{"op":"hit","id":"zone","w":20,"h":20},{"op":"pop"},{"op":"pop"}]
                """);
            view.SetCommands(view.Tree.Root.Id,doc.RootElement);
            int Read(int x,int y)=>Marshal.ReadInt32(bits,4*(y*64+x));
            check(Draw() && Read(15,15)==unchecked((int)0xffff0000) && Read(34,34)==0,"transformed rectangle clipped in same frame");
            input.Move(20,20);
            check(input.Hover?.Id=="zone" && input.Hover.Local(20,20).X==8,"hit coordinates use inverse transform");
            input.Move(34,34);
            check(input.Hover==null,"clip limits hit testing");
            using var bar = System.Text.Json.JsonDocument.Parse("""
                [{"op":"rect","color":"#0088FF","w":{"$bind":"peak","scale":60,"offset":2}}]
                """);
            view.SetCommands(view.Tree.Root.Id, bar.RootElement);
            view.Tree.Set("peak","0.25");
            check(Draw() && Read(16,10) == unchecked((int)0xff0088ff) && Read(18,10)==0, "bound D2D extent");
            view.Tree.Set("peak","0.8");
            check(Draw() && Read(42,10) == unchecked((int)0xff0088ff), "state patch redraws retained commands");
            view.SetCommands(view.Tree.Root.Id,System.Text.Json.JsonElement.Parse("""
                [{"op":"path","fill":true,"color":"#22DD88","path":"M 1 1 H 20 Q 23 1 23 4 V 20 A 3 3 0 0 1 20 23 H 1 Z"},
                 {"op":"path","stroke":1,"dashed":true,"path":"M 1 1 C 2 1 2 3 3 4","color":"#FF0000"}]
                """));
            check(Draw() && Read(32,32)==unchecked((int)0xff22dd88), "D2D filled arc and quadratic plus dashed cubic path");
            view.Lists.Clear();
            view.SurfaceId=view.Tree.Root.Id;
            view.Surface=new(64,64);
            using var map=System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(view.Surface.Name);
            using var producer=map.CreateViewAccessor();
            producer.Write(0,0xff00ff00u);
            view.Surface.Present(0,0,0,64,64);
            check(Draw() && Read(0,0)==unchecked((int)0xff00ff00),"D2D first BGRA plane");
            producer.Write(64*64*4+4*(10*64+10),0xff0000ffu);
            view.Surface.Present(1,10,10,1,1);
            check(Draw() && Read(0,0)==unchecked((int)0xff00ff00) && Read(10,10)==unchecked((int)0xff0000ff),"D2D dirty pixel with full source pitch");
            check(!view.Surface.Present(1,10,10,1,1), "unchanged shared rectangle does not redraw");
            input.Clear();
            var motion = new PluginMotion();
            motion.Position(0, 150, input);
            check(motion.Position(1, 150, input) < 1 && input.Animating, "control transition requests frame");
            input.Begin();
            check(motion.Position(1, 0, input) == 1 && !input.Animating, "instant or reduced motion finishes without idle ticks");
            foreach (var type in new[]{"settings_switch","checkbox","radio","accent_button","secondary_button","icon_button",
                "value_slider","volume_slider","range_slider","progress","tabs","numeric","badge","section_header","card","search","dock_rail","reorder_list",
                "collapsible","device_picker","app_picker","group_picker"})
            {
                using var data = System.Text.Json.JsonDocument.Parse("""
                    {"root":{"type":"TYPE","options":["A","B"],"text":"A","icon":"Speaker","value":"20,80","expanded":true,"children":[{"type":"text","text":"Item","italic":true,"fontFamily":"Consolas"}]}}
                    """.Replace("TYPE", type));
                using var native = new PluginView(view.Client, "control", "main.sidebar", new PluginUiTree(data.RootElement,false));
                input.Begin();
                target.BeginDraw(dc,64,64,96);
                bool active = PluginPainter.Paint(window,target,theme,new(0,0,64,64),native);
                input.End();
                check(target.EndDraw() && active && native.Visible, "native control " + type);
            }
            input.Clear();
            window.PluginInput=null;
        });
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc,int[] header,uint usage,out nint bits,nint section,uint offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32")] private static extern int DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern int DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern int GdiFlush();
}
