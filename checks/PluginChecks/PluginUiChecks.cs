using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;
using SonicRoute.Native.Ui;

internal static class PluginUiChecks
{
    private sealed class Window() : LayeredWindow(400,300)
    {
        internal bool Aligned()
        {
            Resizable = true;
            GetMonitorWorkAreaForPoint(70, 90, out _, out _, out _, out _, out uint dpi);
            SetInitialBoundsPx(70, 90, 400, 300, dpi);
            EnsureCreated("PluginChecks");
            return DipToScreenPx(0, 0) == (LeftPx, TopPx);
        }
    }
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
    internal static void Hover(PluginSlot slot)
    {
        using var window = new Window();
        var client = new PluginUi(slot, slot.Session);
        using var view = new PluginView(client, "hover", "main.sidebar", new PluginUiTree(Json("""
            {"root":{"type":"row","gap":0,"children":[
                {"type":"canvas","width":32,"id":"a","onEnter":"enterA","onLeave":"leaveA"},
                {"type":"canvas","width":24,"id":"b","onEnter":"enterB","onLeave":"leaveB"},
                {"type":"scroll","width":8,"id":"rail","onEnter":"peek","onLeave":"done"}]}}
            """), false));
        var input = window.PluginInput = new PluginInput(window);
        view.SetCommands("a", Json("""[{"op":"hit","id":"zone","x":4,"y":4,"w":20,"h":20}]"""));
        view.SetCommands("b", Json("""[{"op":"hit","id":"zone","x":4,"y":4,"w":20,"h":20,"onEnter":"zoneIn","onLeave":"zoneOut"}]"""));
        void Draw() => PluginRenderChecks.WithDib((dc, _, target) =>
        {
            target.BeginDraw(dc,64,64,96);
            input.Begin();
            PluginPainter.Paint(window, target, new UiThemePalette(), new(0,0,64,64), view);
            input.End();
            if (!target.EndDraw()) throw new Exception("Hover render failed");
        });
        Draw();
        input.Move(8, 9);
        input.Move(9, 10);
        input.Move(40, 9); // Same region ID, different canvas.
        input.Leave();
        input.Leave();
        input.Move(8, 9);
        input.Move(26, 9);
        input.Move(10, 11);
        view.Lists.Clear();
        Draw(); // Removing a hovered region must release it exactly once before suspend.
        input.Leave();
        input.Move(59, 9);
        if (input.Down(new() { X = 59, Y = 9 })) throw new Exception("Hover-only scroll consumed a click");
        input.Leave();
        input.Clear();
    }

    private static void CheckControlCursors(Action<bool, string> check)
    {
        var empty = Json("{}");
        UiElement Element(string type) => new(empty, default, type, "test", "", "");
        string[] handControls = [
            "button", "accent_button", "secondary_button", "icon_button", "menu_button", "toggle", "checkbox",
            "radio", "settings_switch", "segmented", "tabs", "select", "slider", "range_slider", "volume_slider",
            "value_slider", "knob", "numeric", "color_picker", "device_picker", "app_picker", "file_picker",
            "folder_picker", "group_picker", "hotkey_recorder"
        ];
        foreach (string type in handControls)
        {
            var node = Element(type);
            check(node.IsInteractive && PluginInput.ParseCursor(null, node) == UiCursorKind.Hand, type + " default hand");
        }
        foreach (string type in new[] { "text_input", "search" })
        {
            var node = Element(type);
            check(node.IsInteractive && PluginInput.ParseCursor(null, node, "@more") == UiCursorKind.IBeam &&
                PluginInput.ParseCursor(null, node, "@grip") == UiCursorKind.SizeNS &&
                PluginInput.ParseCursor("arrow", node, "@grip") == UiCursorKind.Arrow, type + " cursor precedence");
        }
        var rail = Element("dock_rail");
        var text = Element("text");
        check(!rail.IsInteractive && PluginInput.ParseCursor(null, rail) == UiCursorKind.Hand &&
            !text.IsInteractive && PluginInput.ParseCursor(null, text) == UiCursorKind.Arrow &&
            PluginInput.ParseCursor(null, text, "@collapse") == UiCursorKind.Hand, "region and rail cursor exceptions");
    }

    internal static void Run(PluginSlot slot,PluginSession session,Action<bool,string> check,Action<Action,string> reject)
    {
        CheckControlCursors(check);
        var tree=new PluginUiTree(Json("""
        {"state":{"count":2,"show":true,"level":0.5},"components":{"cell":{"type":"slider","weight":1,"$bind":"knob$index"}},
        "root":{"type":"row","padding":10,"gap":10,"children":[{"for":"count","template":{"use":"cell"}},
        {"type":"text","when":"show","$bind":"level","width":40}]}}
        """),false);
        List<UiRect> boxes=[];
        PluginUiLayout.Arrange(tree.Root,new(0,0,200,60),(_,r)=>boxes.Add(r));
        check(boxes.Count==3 && boxes[0]==new UiRect(10,10,60,40) && boxes[2].Right==190,"padding gap and weighted row");
        check(tree.Root.Children[1].Bind=="knob1","component expansion binds distinct indices");
        var before=tree.Root;
        tree.Patch(Json("""{"level":0.75}"""));
        check(tree.Root==before && tree.State["level"]=="0.75","incremental scalar patch retains tree");
        check(!tree.Patch(Json("""{"level":0.75}""")), "identical state stays clean");
        var sources = new PluginUiTree(Json("""
        {"state":{"target":"windows:42"},"root":{"type":"row","children":[{"type":"meter","source":"$target"},{"type":"spectrum","source":"group:demo"},{"type":"meter","source":"device:speakers"}]}}
        """),true);
        check(sources.AudioTargets[new("group:demo")] && !sources.AudioTargets[new("app:42")] && sources.AudioTargets.ContainsKey(new("device:speakers")),"scoped analysis requests");
        reject(()=>sources.Patch(Json("""{"target":"other:42"}""")), "unknown analysis target");
        check(sources.AudioTargets.ContainsKey(new("app:42")), "rejected target leaves former subscription intact");
        tree.Set("knob0","44");
        tree.Patch(Json("""{"count":3,"show":false,"level":null}"""));
        check(tree.Root.Children.Count==3 && !tree.State.ContainsKey("level") && tree.State["knob0"]=="44","structural patch, deletion and two-way state");
        reject(()=>tree.Patch(Json("""{"count":[]}""")),"non-scalar state rejected");
        check(tree.State["count"]=="3","failed patch leaves state intact");
        var reused = new PluginUiTree(Json("""
        {"styles":{"link":{"height":36,"hover":{"color":"@accent"}}},
         "components":{"dial":{"type":"knob","id":"control","$bind":"$arg.key","style":"$arg.skin"}},
         "root":{"type":"row","children":[{"use":"dial","id":"left","args":{"key":"l","skin":"link"}},
         {"use":"dial","id":"right","args":{"key":"r","skin":"link"}}]}}
        """), false);
        check(reused.Root.Children is [{ Id: "left.control", Bind: "l", Height: 36 }, { Bind: "r" }],
            "scoped component parameters with reusable style");
        reject(() => new PluginUiTree(Json("""{"root":{"type":"text","style":"missing"}}"""), false), "unresolved style");
        reject(() => new PluginUiTree(Json("""{"root":{"type":"text","$bind":"$arg.missing"}}"""), false), "missing template argument");
        reject(()=>new PluginUiTree(Json("""{"root":{"use":"a"},"components":{"a":{"use":"a"}}}"""),false),"recursive template depth");
        reject(()=>new PluginUiTree(Json("""{"root":{"type":"meter"}}"""),false),"audio requires explicit permission");
        reject(()=>new PluginUiTree(Json("""{"state":{"n":1024},"root":{"type":"column","children":[{"for":"n","template":{"type":"box","children":[{"type":"box"},{"type":"box"},{"type":"box"}]}}]}}"""),false),"expanded node limit");
        foreach (var type in new[]{"grid","stack","split","scroll","column"})
        {
            var layout=new PluginUiTree(Json("""{"root":{"type":"TYPE","gap":0,"minWidth":100,"children":[{"type":"box"},{"type":"box"}]}}""".Replace("TYPE",type)),false);
            boxes.Clear();
            PluginUiLayout.Arrange(layout.Root,new(0,0,200,48),(_,r)=>boxes.Add(r));
            check(boxes.Count==2 && type switch { "grid" or "split"=>boxes[1].X==100,"stack"=>boxes[0]==boxes[1],
                "scroll"=>layout.Root.Overflow==16,_=>boxes[1].Y==32 },"layout "+type);
        }
        check(PluginDrawList.Validate(Json("""[{"op":"clip"},{"op":"transform","m":[2,0,0,2,5,5]},{"op":"hit","id":"a"},{"op":"pop"},{"op":"pop"}]""")).Length==5,"balanced D2D clip and matrix");
        foreach (var bad in new[]{"""[{"op":"pop"}]""","""[{"op":"clip"}]""","""[{"op":"transform","m":[0,0,0,0,1,1]},{"op":"pop"}]""","""[{"op":"polyline","p":[0,0,1]}]""","""[{"op":"dll"}]"""})
            reject(()=>PluginDrawList.Validate(Json(bad)),"unsafe drawing sequence");
        reject(()=>PluginDrawList.Validate(Json("["+string.Join(',',Enumerable.Repeat("""{"op":"rect"}""",16385))+"]")),"draw command ceiling");
        reject(()=>new PluginSurface(16384,16384),"surface allocation limit");
        using (var surface=new PluginSurface(4,3))
        using (var map=MemoryMappedFile.OpenExisting(surface.Name))
        using (var writer=map.CreateViewAccessor())
        {
            writer.Write(48+20,0x801234ffu);
            surface.Present(1,1,1,1,1);
            check(surface.Pixels[20]==128 && surface.Pixels[21]==0x34 && surface.Pixels[0]==0,"BGRA plane, dirty rectangle and alpha clamp");
            reject(()=>surface.Present(2,0,0,1,1),"invalid plane");
            reject(()=>surface.Present(0,int.MaxValue,1,2,1),"overflowing dirty rectangle");
            reject(()=>surface.Present(0,3,2,2,1),"dirty rectangle beyond stride");
        }
        Complex[] tone=Enumerable.Range(0,512).Select(i=>new Complex(Math.Sin(i*16*Math.PI/512),0)).ToArray();
        float[] bins=new float[32];
        PluginAnalysis.Analyze(tone,bins);
        check(bins[1]>.99f && bins[2]<.001f,"FFT bin for synthesized tone");
        var track = new PluginAnalysis.Track(new("group:demo")) { Fft = true };
        var samples = Enumerable.Range(0,512).Select(i=>(float)Math.Sin(i*16*Math.PI/512)).ToArray();
        track.Read(samples,tone);
        check(track.Level == 1 && track.Bins[1] > .98f && track.Changed, "independent target peak and spectrum");
        track.Read(samples,tone);
        check(!track.Changed, "identical analysis skips redraw");
        var high = new PluginUiTree(Json("""
            {"root":{"type":"spectrum","fftSize":4096,"bands":256}}
            """), true).AudioTargets.Single().Key;
        var fine = new PluginAnalysis.Track(high) { Fft = true };
        var signal = Enumerable.Range(0,4096).Select(i=>(float)Math.Sin(i*256*Math.PI/4096)).ToArray();
        fine.Read(signal, new Complex[4096]);
        check(fine.Bins.Length == 256 && fine.Bins[16] > .98f, "4096-point configurable FFT");
        reject(()=>AnalysisTarget.Parse("system", Json("""{"fftSize":1000}""")), "invalid FFT window");
        reject(()=>AnalysisTarget.Parse("system", Json("""{"bands":257}""")), "more bands than frequency bins");
        var caps = PluginCapabilities.For(slot.Manifest);
        check(caps.Widgets.Contains("slider") && !caps.Widgets.Contains("meter") && caps.Features.Contains("canvas.bind") &&
            caps.Features.Contains("canvas.surface") && !caps.Features.Contains("hotkeys.register"), "permission-aware widget discovery");
        check(caps.MultiPage && caps.Slots.Contains("main.sidebar") && !caps.Slots.Contains("tray.menu") &&
            caps.Events.Contains("volume") && caps.Events.Contains("preferences") && !caps.Events.Contains("audio.fft"), "discovery respects UI and audio permissions");
        // Settings alignment: custom names, hidden devices, system defaults, picker labels, custom icons, theme.
        var prefCfg = new AppConfig
        {
            ThemeMode = "dark",
            DeviceNames = new() { ["{dev-out}"] = "Desk Speakers", [AudioService.SystemDefaultDeviceId] = "Main Out", [AudioService.SystemDefaultInputDeviceId] = "Main Mic" },
            HiddenOutputDevices = ["{dev-hidden}"],
            HiddenInputDevices = [AudioService.SystemDefaultInputDeviceId],
            AppNames = new() { ["player"] = "Music Box" },
        };
        Endpoint[] renderEps = [new("{dev-out}", "Realtek Speakers"), new("{dev-hidden}", "Monitor HDMI")];
        Endpoint[] captureEps = [new("{dev-in}", "USB Mic")];
        var devJson = JsonSerializer.Serialize(ProductAudio.DescribeDevices(renderEps, Flow.Render, prefCfg), AudioJson.Default.DeviceEntryArray);
        var devArr = JsonElement.Parse(devJson);
        check(devArr[0].GetProperty("Name").GetString() == "Desk Speakers" && devArr[0].GetProperty("rawName").GetString() == "Realtek Speakers" &&
            !devArr[0].GetProperty("hidden").GetBoolean() && devArr[1].GetProperty("hidden").GetBoolean() &&
            JsonSerializer.Deserialize(devJson, AudioJson.Default.EndpointArray)![0].Name == "Desk Speakers", "devices JSON custom name, rawName, hidden and CLI compat");
        var defOpts = PluginDisplay.DeviceOptions(prefCfg, renderEps, captureEps);
        var allOpts = PluginDisplay.DeviceOptions(prefCfg, renderEps, captureEps, includeHidden: true, includeDefault: true);
        var renderDefOpts = PluginDisplay.DeviceOptions(prefCfg, renderEps, captureEps, flow: "render", includeDefault: true);
        var captureDefOpts = PluginDisplay.DeviceOptions(prefCfg, renderEps, captureEps, flow: "capture", includeDefault: true);
        check(defOpts.Select(o => o.Key).SequenceEqual(["{dev-out}", "{dev-in}"]) && defOpts[0].Label == "Desk Speakers" &&
            renderDefOpts.Select(o => (o.Key, o.Label)).SequenceEqual([(AudioService.SystemDefaultDeviceId, "Main Out"), ("{dev-out}", "Desk Speakers")]) &&
            captureDefOpts.Select(o => o.Key).SequenceEqual(["{dev-in}"]) &&
            allOpts.Any(o => o.Key == "{dev-hidden}") && allOpts.Any(o => o.Key == AudioService.SystemDefaultInputDeviceId && o.Label == "Main Mic"),
            "device_picker filtering, includeHidden, includeDefault, flow and aliases");
        PluginDisplay.RememberDevices(renderEps, captureEps);
        var demoApp = new AudioAppInfo { ProcessId = 4242, ProcessName = "player", DisplayName = "Raw Player", HasActiveSession = true };
        var demoGroup = new AudioGroup { Name = "Voice Group" };
        using (var groups = new AudioGroups(new ProductAudio(), new AppConfig { AudioGroups = [demoGroup] }, new TestOwner()))
        {
            check(PluginDisplay.ResolveDevice("{dev-out}", prefCfg, refresh: false) == "Desk Speakers" &&
                PluginDisplay.ResolveDevice("{dev-in}", prefCfg, refresh: false) == "USB Mic" &&
                PluginDisplay.ResolveDevice(AudioService.SystemDefaultDeviceId, prefCfg, refresh: false) == "Main Out" &&
                PluginDisplay.TryResolveApp("windows:4242", prefCfg, [demoApp], groups, out var appName) && appName == "Music Box" &&
                PluginDisplay.TryResolveApp("app:4242", prefCfg, [demoApp], groups, out var targetName) && targetName == "Music Box" &&
                PluginDisplay.ResolveGroup(demoGroup.Id, groups) == "Voice Group" &&
                slot.Host.DescribeApp(demoApp, prefCfg).Label == "Music Box",
                "picker surface reverse lookup and app alias alignment");
        }
        var customPixels = new byte[64 * 64 * 4];
        for (int i = 0; i < customPixels.Length; i += 4) { customPixels[i + 2] = 0xEE; customPixels[i + 3] = 0xFF; }
        var customIcon = AppIconFiles.SavePngIfChanged(SonicRoute.Native.Product.Views.AppsPageView.EncodePng64(customPixels, 64, 64), out _);
        prefCfg.AppIcons[Path.GetFileNameWithoutExtension(Environment.ProcessPath!)!] = customIcon;
        NativeAppIconService.IconBitmap? loadedIcon = null;
        using (var iconReady = new ManualResetEventSlim(false))
        {
            for (int attempt = 0; attempt < 3 && !(loadedIcon is { Width: 64, Height: 64 } bmp && bmp.BgraPixels[2] == 0xEE); attempt++)
            {
                iconReady.Reset();
                loadedIcon = PluginDisplay.GetAppIcon(Environment.ProcessId, prefCfg, null, iconReady.Set);
                if (!(loadedIcon is { Width: 64, Height: 64 } ready && ready.BgraPixels[2] == 0xEE)) iconReady.Wait(2000);
            }
        }
        check(loadedIcon is { Width: 64, Height: 64 } iconBmp && iconBmp.BgraPixels[2] == 0xEE, "PluginDisplay.GetAppIcon prefers AppConfig.AppIcons");
        slot.Host.Config.ThemeMode = "dark";
        slot.Host.Config.Accent = "#108C86";
        var cfgDark = slot.Configuration();
        var readCaps = slot.Manifest with { Permissions = [.. slot.Manifest.Permissions, "control.read"] };
        var statusDark = JsonElement.Parse(slot.Host.ControlAsync(readCaps, new("control", Verb: "status", Args: [])).GetAwaiter().GetResult());
        slot.Host.Config.ThemeMode = "light";
        slot.Host.Config.Accent = "green";
        var cfgLight = slot.Configuration();
        var themeEv = new PluginEvent(Change: "dark", Accent: "#108C86").Frame("theme").Payload!.Value;
        check(cfgDark.Theme == "dark" && cfgDark.Accent == "#108C86" &&
            statusDark.GetProperty("theme").GetString() == "dark" && statusDark.GetProperty("accent").GetString() == "#108C86" &&
            cfgLight.Theme == "light" && cfgLight.Accent == "#22C55E" &&
            themeEv.GetProperty("change").GetString() == "dark" && themeEv.GetProperty("accent").GetString() == "#108C86" &&
            new PluginEvent(Change: "preferences", Devices: [new("{dev-out}", "Desk Speakers", "render", "Realtek Speakers", true)])
                .Frame("device").Payload!.Value.GetProperty("devices")[0] is var evDev &&
            evDev.GetProperty("rawName").GetString() == "Realtek Speakers" && evDev.GetProperty("hidden").GetBoolean(),
            "configure/status/event theme+accent and device event rawName/hidden");
        var client=new PluginUi(slot,session);
        client.Apply(new("ui.set_view",Id:"first",Ui:Json("""{"slot":"main.sidebar","root":{"type":"text"}}""")));
        client.Apply(new("ui.set_view",Id:"second",Ui:Json("""{"slot":"main.sidebar","title":"Meters","titles":{"en-US":"Levels"},"root":{"type":"box"}}""")));
        var pages = PluginUi.Pages().ToArray();
        check(pages[0].PageAddress == "plugin:example.probe/@page/first" && caps.MaxFps == 0 && caps.MaxCommands == 16384,
            "page address and refresh capability");
        var draw = Json("["+string.Join(',',Enumerable.Repeat("""{"op":"rect"}""",16384))+"]");
        check(pages[0].SetCommands("art",draw) && !pages[0].SetCommands("art",draw),"16384 commands accepted and duplicate frame stays clean");
        reject(()=>pages[0].SetCommands("second",Json("""[{"op":"rect"}]""")),"combined drawing limit");
        for (int i=0;i<144;i++) pages[1].SetCommands("art",Json("[{\"op\":\"rect\",\"x\":"+i+"}]"));
        check(pages[1].Lists["art"][0].GetProperty("x").GetInt32()==143, "high refresh burst retains latest frame");
        check(pages.Length == 2 && pages[0].PageLabel == slot.Manifest.Title && pages[1].PageLabel.StartsWith("Levels"),
            "multiple pages, legacy title and localized fallback");
        reject(()=>client.Apply(new("ui.set_view",Id:"second",Ui:Json("""{"slot":"main.sidebar","title":"bad\nname","root":{"type":"text"}}"""))),
            "invalid page label rejected before replacement");
        client.Apply(new("ui.patch_state",Id:"second",Ui:Json("""{"gain":1}""")));
        check(pages[0].Tree.State.Count == 0 && pages[1].Tree.State["gain"] == "1", "page patches are independent");
        check(caps.Features.Contains("ui.patch_nav") && caps.Features.Contains("ui.sidebar"), "sidebar capability discovery");
        void Nav(string id, string patch) => client.Apply(new("ui.patch_nav", Id:id, Ui:Json(patch)));
        Nav("first", """{"group":"Studio","order":20,"icon":"Speaker"}""");
        Nav("second", """{"group":"Studio","order":10,"path":"M 2 10 L 12 20 L 22 4"}""");
        client.Apply(new("ui.set_view", Id:"middle", Ui:Json("""
            {"slot":"main.sidebar","nav":{"order":15,"group":"Other"},"root":{"type":"text"}}
            """)));
        check(PluginUi.Sidebar().Select(p=>p.Id).SequenceEqual(["second","first","middle"]) &&
            pages[0].Nav.Icon == UiIcon.Speaker && pages[1].Nav.Path != null, "stable grouped order and both icon forms");
        var stableId = pages[1].NavigationId;
        Nav("second", """{"badge":"LIVE","badgeColor":"@success"}""");
        check(pages[1].NavigationId == stableId && pages[1].Nav.Badge == "LIVE" && pages[1].Tree.State["gain"] == "1",
            "badge patch retains page, state and hit identity");
        reject(()=>Nav("second", """{"order":-1,"path":"M 0 0 L 99 2"}"""), "reject overflowing icon before changing order");
        reject(()=>Nav("second", """{"badge":"1234567"}"""), "badge length bound");
        check(pages[1].Order == 10 && pages[1].Nav.Badge == "LIVE", "invalid navigation patch is atomic");
        Nav("second", """{"hidden":true}""");
        check(PluginUi.Sidebar().Length == 2 && PluginUi.Pages().Count() == 3, "hidden page remains manageable");
        slot.SetNavigation("second", new(-5, "Local", false));
        Nav("second", """{"order":300,"group":"Other","hidden":true,"badge":""}""");
        check(PluginUi.Sidebar()[0] == pages[1] && pages[1].Group == "Local" && pages[1].Nav.Badge == "" &&
            slot.Files.Load(slot.Manifest.Id).Navigation?["second"] == new PluginNavPreference(-5, "Local", false),
            "local preferences persist and override later plugin changes");
        slot.SetNavigation("second", null);
        check(pages[1].Hidden && pages[1].Order == 300, "reset restores plugin defaults");
        foreach (var page in PluginUi.Pages())
            client.Apply(new("canvas.surface", Id:page.Id, Node:"art", Ui:Json("""{"width":2,"height":2}""")));
        check(PluginUi.Pages().Count(p=>p.Surface != null)==3, "three small surfaces share pixel budget");
        client.Apply(new("ui.remove_view", Id:"middle"));
        client.Apply(new("ui.remove_view",Id:"second"));
        check(pages[1].Disposed && PluginUi.Pages().Single() == pages[0] && pages[0].PageLabel == slot.Manifest.Title, "removing one page preserves sibling");
        client.Apply(new("ui.remove_view",Id:"first"));
        reject(()=>client.Apply(new("ui.set_view",Id:"test",Ui:Json("""{"slot":"tray.menu","root":{"type":"box"}}"""))),"slot permission denied");
        reject(()=>client.Apply(new("events.subscribe",Nodes:["audio.fft"])),"subscription alone cannot access audio");
        client.Apply(new("theme.override",Ui:Json("""{"radius":16,"accent":"#112233","accent.iconInk":"#FF00AA"}""")));
        var skinTheme = UiThemePalette.Resolve(new AppConfig());
        check(PluginSkin.Current?.Radius==16 && UiMetrics.CardCornerRadius==16 && UiMetrics.ButtonCornerRadius==16 &&
            skinTheme.AccentIconInk == UiColor.FromRgb(0xFF, 0x00, 0xAA), "theme radius constants and AccentIconInk override");
        var sibling = new PluginUi(slot,session);
        sibling.Apply(new("theme.override",Ui:Json("""{"priority":-1,"radius":5,"monoFont":"Consolas"}""")));
        check(PluginSkin.Current is { Radius:16, MonoFont:"Consolas" },"theme priority composes individual tokens");
        sibling.Apply(new("theme.override",Ui:Json("""{"enabled":false,"radius":1}""")));
        check(PluginSkin.Current is { Radius:16, MonoFont:null },"disabling an override restores lower layers");
        reject(()=>client.Apply(new("events.subscribe",Nodes:["volume"],Ui:Json("""{"background":true}"""))),"background requires additional grant");
        var decoration = Json("""{"slot":"main.overlay","root":{"type":"text","text":"Decoration"}}""");
        client.Apply(new("ui.set_view",Id:"bottom",Ui:decoration));
        sibling.Apply(new("ui.set_view",Id:"top",Ui:decoration));
        check(PluginUi.Shared("main.overlay").Select(v=>v.Id).SequenceEqual(["bottom","top"]), "shared slot keeps activation order");
        sibling.Apply(new("ui.remove_view",Id:"top"));
        check(PluginUi.Shared("main.overlay").Single().Id=="bottom", "removing one shared provider preserves peers");
        client.Apply(new("ui.remove_view",Id:"bottom"));
        check(PluginUi.ValidNavigationTarget("host:apps") && PluginUi.ValidNavigationTarget("plugin:foo.bar/main") &&
            !PluginUi.ValidNavigationTarget("host:unknown") && !PluginUi.ValidNavigationTarget("plugin:bad"),
            "navigation target validation");
#if SONICROUTE_PHONE
        check(PluginUi.ValidNavigationTarget("host:devices"), "Full allows host:devices navigation");
#else
        check(!PluginUi.ValidNavigationTarget("host:devices"), "Lite blocks host:devices navigation");
#endif
        var modSlot = new PluginSlot(slot.Host, slot.Manifest.Id);
        var modManifest = slot.Manifest with { Permissions = [.. slot.Manifest.Permissions, "ui.modify_existing"] };
        var menuOnlyTree = new PluginUiTree(Json("""{"menu":[{"label":"One","icon":"Speaker","checked":true},{"separator":true},{"label":"Sub","items":[{"label":"Child"}]}]}"""),
            false, false, allowMenuOnly: true);
        check(menuOnlyTree.Root.Type == "box", "menu-only view synthesizes root");
        var menuView = new PluginView(client, "tray_one", "tray.menu", menuOnlyTree) { MenuSpec = Json("""[{"label":"One","icon":"Speaker","checked":true},{"separator":true},{"label":"Sub","items":[{"label":"Child"}]}]""") };
        var gridElem = new PluginUiTree(Json("""{"root":{"type":"grid","gap":10,"minWidth":80,"columns":4,"children":[{"type":"text"},{"type":"text"}]}}"""), false).Root;
        var (gCols, gW) = PluginUiLayout.GridMetrics(gridElem, 200, 10);
        check(gCols == 2 && MathF.Abs(gW - 95f) < 0.01f, "GridMetrics matches wrapped column width");
        var (rLo, rHi) = PluginInput.ParseRange("70,20", 0, 100);
        check(rLo == 20 && rHi == 70, "range_slider orders and clamps range");
        menuView.Dispose();
        client.Apply(new("ui.set_view",Id:"test",Ui:Json("""{"slot":"osd.replace","root":{"type":"canvas"}}""")));
        reject(()=>Nav("test", """{"badge":"X"}"""), "only sidebar views accept navigation patches");
        reject(()=>client.Apply(new("ui.set_view",Id:"other",Ui:Json("""{"slot":"osd.replace","root":{"type":"box"}}"""))),
            "non-sidebar slots still have one owner per plugin");
        var view=PluginUi.Find("osd.replace")!;
        using var window=new Window();
        PluginRenderChecks.Run(view,window,check);
        check(window.Aligned(), "frameless client and native edit origins match at creation");
        var input=new PluginInput(window);
        input.Include(view);
        input.End();
        check(view.Visible,"visible slot resumes");
        input.Begin();
        input.End();
        check(!view.Visible,"absent frame suspends slot");
        client.Apply(new("ui.remove_view",Id:"test"));
        check(view.Disposed && PluginUi.Find("osd.replace")==null,"removed slot yields native fallback");
        client.Apply(new("ui.set_view",Id:"test",Ui:Json("""{"slot":"osd.replace","root":{"type":"text","text":"$context"}}""")));
    }
}
