using System.Runtime.InteropServices;
using SonicRoute.Native.Product;
using SonicRoute.Native.Ui;

internal static class PluginRenderChecks
{
    internal static void CheckReopen(Action<bool, string> check)
    {
        var hit = new UiHitMap();
        hit.Add("row", new(0, 0, 40, 20), tooltip: "old");
        hit.FocusPointer(4, 4);
        hit.UpdateHover(4, 4);
        hit.ActiveId = "row";
        hit.ReleaseHiddenLayout();
        check(hit.ItemCount == 0 && hit.Hovered == null && hit.ActiveId == null && hit.FocusId == "row",
            "hidden layout drops stale hit targets but keeps keyboard focus");
        hit.Add("row", new(0, 0, 40, 20), tooltip: "new");
        check(hit.HitTest(4, 4)?.Tooltip == "new", "reopened layout uses fresh hit targets");
        check(ApplicationHost.DrawingGraceSeconds(500) == 2 && ApplicationHost.DrawingGraceSeconds(1999) == 2 &&
            ApplicationHost.DrawingGraceSeconds(2000) == 3 && ApplicationHost.DrawingGraceSeconds(6000) == 7 &&
            ApplicationHost.DrawingGraceSeconds(7500) == 8 && ApplicationHost.DrawingGraceSeconds(8000) == 2 &&
            ApplicationHost.DrawingGraceSeconds(long.MaxValue) == 2,
            "drawing grace protects repeated short sessions and resets for long idle gaps");
        var shared = D2dSharedContext.Instance;
        var size = shared.MeasureText("Reopen", UiMetrics.FontFamily, 12, 400, 64, 64, false);
        for (int i = 0; i < 2; i++)
        {
            WithDib((dc, bits, target) =>
            {
                target.BeginDraw(dc, 64, 64, 96);
                var outer = target.PushRoundedLayer(new(0, 0, 64, 64), 8);
                var inner = target.PushRoundedLayer(new(2, 2, 60, 60), 4, allocateLayer: true);
                target.PopRoundedLayer(inner);
                target.PopRoundedLayer(outer);
                var again = target.PushRoundedLayer(new(0, 0, 64, 64), 8);
                var nested = target.PushRoundedLayer(new(2, 2, 60, 60), 4, allocateLayer: true);
                check(outer != 0 && inner != 0 && outer != inner && outer == again && inner == nested,
                    "outer and nested rounded masks survive alternating clips");
                target.PopRoundedLayer(nested);
                target.PopRoundedLayer(again);
                target.DrawLine(0, 1, 8, 1, UiColor.White, roundCaps: false);
                var dashed = shared.DashedStrokeStyle;
                check(dashed != 0 && dashed == shared.DashedStrokeStyle,
                    "lazy dashed stroke can be reused after factory retirement");
                target.DrawIcon(UiIcon.Home, new(0, 0, 64, 64), UiColor.White, filled: true);
                check(target.EndDraw() && Marshal.ReadInt32(bits, (24 * 64 + 32) * 4) != 0,
                    "shared geometry draws before and after retiring the last target");
            });
            D2dSharedContext.ReleaseDrawing();
        }
        check(size.Width > 0 && size == shared.MeasureText("Reopen", UiMetrics.FontFamily, 12, 400, 64, 64, false)
            && shared.MeasureText("Reopened", UiMetrics.FontFamily, 12, 400, 64, 64, false).Width > 0,
            "text metrics remain usable without a drawing surface");
    }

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
            // Verify compiled draw list renders polyline, ellipse, gradient & bound text cleanly
            view.SetCommands(view.Tree.Root.Id, System.Text.Json.JsonElement.Parse("""
                [{"op":"gradient","colors":["#112233","#334455","#556677"],"horizontal":true,"w":64,"h":64},
                 {"op":"polyline","p":[0,32,32,16,64,48],"color":"#FFFF00","stroke":2},
                 {"op":"ellipse","x":24,"y":24,"w":16,"h":16,"color":"#00FFAA"}]
                """));
            check(view.CompiledLists.ContainsKey(view.Tree.Root.Id) && Draw() && Read(32, 32) == unchecked((int)0xff00ffaa),
                "compiled draw list renders multi-stop gradient, polyline and ellipse");
            view.Lists.Clear();
            check(!Draw(), "clearing view.Lists invalidates compiled canvas");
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
            // Test relative knob drag (down does not jump; upward drag increases ratio) + stereo meter & log spectrum rendering
            using (var knobDoc = System.Text.Json.JsonDocument.Parse("""
                {"state":{"k":"50","opts":"[\"X\",\"Y\"]"},
                 "root":{"type":"column","children":[
                    {"type":"knob","id":"k","height":32,"min":0,"max":100,"$bind":"k"},
                    {"type":"tabs","id":"t","height":24,"optionsBind":"opts","value":"X"}]}}
                """))
            {
                using var kv = new PluginView(view.Client, "knobtest", "main.sidebar", new PluginUiTree(knobDoc.RootElement, false));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                bool ok = PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), kv);
                input.End();
                check(target.EndDraw() && ok, "knob and dynamic tabs rendered");
                input.Down(new() { X = 32, Y = 28, Button = UiMouseButton.Left });
                check(kv.Tree.State["k"] == "50", "knob mouse-down preserves value without jumping");
                input.Move(32, 0); // drag up 28px -> +28/140 = +0.20 => ~70
                input.Up(new() { X = 32, Y = 0, Button = UiMouseButton.Left });
                check(float.TryParse(kv.Tree.State["k"], System.Globalization.CultureInfo.InvariantCulture, out float kval) && kval > 65f && kval < 75f,
                    "knob relative drag adjusts smoothly (" + kv.Tree.State["k"] + ")");
            }
            // Test logarithmic range_slider clicks near high thumb grab high thumb (visual ratio space)
            using (var rngDoc = System.Text.Json.JsonDocument.Parse("""
                {"state":{"band":"100,5000"},
                 "root":{"type":"range_slider","id":"rs","height":32,"min":20,"max":20000,"scale":"log","$bind":"band"}}
                """))
            {
                using var rv = new PluginView(view.Client, "rangetest", "main.sidebar", new PluginUiTree(rngDoc.RootElement, false));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                bool ok = PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), rv);
                input.End();
                check(target.EndDraw() && ok, "log range_slider rendered");
                // Track is x=10..54 (width=44); x=41 => trackU~=0.705 (near hi=5000 at ratio 0.799, far from lo=100 at 0.233)
                input.Down(new() { X = 41, Y = 16, Button = UiMouseButton.Left });
                input.Up(new() { X = 41, Y = 16, Button = UiMouseButton.Left });
                var (newLo, newHi) = PluginInput.ParseRange(rv.Tree.State["band"], 20, 20000);
                check(MathF.Abs(newLo - 100f) < 1f && newHi > 2000f && newHi < 3200f,
                    $"log range_slider selects visually nearest high handle ({rv.Tree.State["band"]})");
            }
            using (var avDoc = System.Text.Json.JsonDocument.Parse("""
                {"root":{"type":"column","children":[
                    {"type":"meter","height":20,"stereo":true},
                    {"type":"spectrum","height":32,"scale":"log","fftSize":1024,"bands":16}]}}
                """))
            {
                using var av = new PluginView(view.Client, "avtest", "main.sidebar", new PluginUiTree(avDoc.RootElement, true));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                bool ok = PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), av);
                input.End();
                check(target.EndDraw() && ok, "stereo meter and log spectrum render cleanly");
            }
            // Audit regression: nested PushRoundedLayer (PluginSkin.Backdrop + multi-stop rounded canvas gradient) inside outer window rounded layer
            var savedSkin = PluginSkin.Current;
            try
            {
                PluginSkin.Current = new PluginSkin { Background = new NativeAppIconService.IconBitmap(new byte[16], 2, 2) };
                using var gradDoc = System.Text.Json.JsonDocument.Parse("""{"root":{"type":"canvas","id":"c"}}""");
                using var gv = new PluginView(view.Client, "grad_layer", "main.sidebar", new PluginUiTree(gradDoc.RootElement, false));
                gv.SetCommands("c", System.Text.Json.JsonElement.Parse("""
                    [{"op":"gradient","colors":["#112233","#334455","#556677"],"radius":6,"horizontal":true,"w":64,"h":64}]
                    """));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                nint outerLayer = target.PushRoundedLayer(new(0, 0, 64, 64), 8);
                try
                {
                    PluginSkin.Backdrop(target, new(0, 0, 64, 64), 8);
                    bool painted = PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), gv);
                    check(painted, "nested backdrop and rounded gradient painted");
                }
                finally { if (outerLayer != 0) target.PopRoundedLayer(outerLayer); }
                input.End();
                check(target.EndDraw(), "nested PushRoundedLayer with backdrop and multi-stop gradient ends draw without D2DERR_LAYER_ALREADY_IN_USE");
            }
            finally { PluginSkin.Current = savedSkin; }
            // Audit regression: PluginInput.End refreshes Focus after structural rebuild; right-click doesn't focus/drag and Leave clears non-left Press
            using (var focusDoc = System.Text.Json.JsonDocument.Parse("""
                {"state":{"flag":"false","v":"50"},
                 "root":{"type":"column","children":[
                    {"type":"slider","id":"s","height":24,"min":0,"max":100,"$bind":"v"},
                    {"type":"text","id":"extra","when":"flag","height":16,"text":"Hi"}]}}
                """))
            {
                using var fv = new PluginView(view.Client, "focustest", "main.sidebar", new PluginUiTree(focusDoc.RootElement, false));
                void PaintFocus()
                {
                    input.Begin();
                    target.BeginDraw(dc, 64, 64, 96);
                    PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), fv);
                    input.End();
                    check(target.EndDraw(), "focus test paint");
                }
                PaintFocus();
                input.Down(new() { X = 32, Y = 12, Button = UiMouseButton.Left });
                input.Up(new() { X = 32, Y = 12, Button = UiMouseButton.Left });
                check(input.Focus?.Element.Id == "s", "left click focuses slider");
                var oldElem = input.Focus!.Element;
                fv.SetStateValue("flag", "true"); // structural rebuild replaces UiElement instances
                PaintFocus();
                check(input.Focus != null && !ReferenceEquals(input.Focus.Element, oldElem) &&
                    ReferenceEquals(input.Focus.Element, fv.Tree.Root.Find("s")),
                    "PluginInput.End refreshes Focus to live UiElement after structural rebuild");
                string beforeRight = fv.Tree.State["v"];
                input.Down(new() { X = 32, Y = 12, Button = UiMouseButton.Right });
                check(input.Focus == null && input.Press != null, "right-click does not focus control");
                input.Move(60, 12);
                check(fv.Tree.State["v"] == beforeRight, "right-click drag does not mutate slider");
                input.Leave();
                check(input.Press == null, "Leave clears non-left Press without stuck drag");
            }
            // Audit regression: horizontal wheel does not scroll vertical scroll container
            using (var scrollDoc = System.Text.Json.JsonDocument.Parse("""
                {"root":{"type":"scroll","id":"sc","children":[
                    {"type":"box","height":200}]}}
                """))
            {
                using var sv = new PluginView(view.Client, "scrolltest", "main.sidebar", new PluginUiTree(scrollDoc.RootElement, false));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), sv);
                input.End();
                check(target.EndDraw(), "scroll test paint");
                input.Wheel(32, 32, -1, horizontal: true);
                check(sv.Tree.Root.Scroll == 0, "horizontal wheel does not scroll vertical scroll container");
                input.Wheel(32, 32, -1, horizontal: false);
                check(sv.Tree.Root.Scroll > 0, "vertical wheel scrolls vertical scroll container");
            }
            // Audit regression: reorder_list scrollbar drag scrolls list instead of reordering
            using (var listDoc = System.Text.Json.JsonDocument.Parse("""
                {"state":{"ord":"0,1,2,3,4,5"},
                 "root":{"type":"reorder_list","id":"rl","itemHeight":30,"options":["A","B","C","D","E","F"],"$bind":"ord"}}
                """))
            {
                using var lv = new PluginView(view.Client, "listtest", "main.sidebar", new PluginUiTree(listDoc.RootElement, false));
                input.Begin();
                target.BeginDraw(dc, 64, 64, 96);
                PluginPainter.Paint(window, target, theme, new(0, 0, 64, 64), lv);
                input.End();
                check(target.EndDraw(), "reorder_list scrollbar paint");
                input.Down(new() { X = 60, Y = 10, Button = UiMouseButton.Left });
                check(input.Press?.Region == "@list_scroll", "clicking reorder_list track hits @list_scroll");
                input.Move(60, 50);
                input.Up(new() { X = 60, Y = 50, Button = UiMouseButton.Left });
                check(lv.Tree.Root.MotionFor("").List!.Scroll.Offset > 0 && lv.Tree.State["ord"] == "0,1,2,3,4,5",
                    "dragging reorder_list scrollbar scrolls without reordering");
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
