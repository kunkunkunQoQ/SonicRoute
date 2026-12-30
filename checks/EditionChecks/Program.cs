using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using SonicRoute;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static int _checks;
    private static void Check(bool value, string message)
    { if (!value) throw new Exception("FAIL " + message); ++_checks; Console.WriteLine("PASS " + message); }
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            string output = Path.GetFullPath(args[0]); Directory.CreateDirectory(output);
            Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(output, "data"));
            Environment.SetEnvironmentVariable("SONICROUTE_INSTANCE_ID", "EditionChecks");
            if (args.Length == 2 && args[1] == "--backdrops") return CheckBackdrops();
            if (args.Length == 3 && args[1] == "--payload") { CheckPayload(output,args[2]); return 0; }
#if SONICROUTE_PHONE
            bool phone = true; const string edition = "Full", name = "SonicRoute";
            foreach (var state in Enum.GetValues<BluetoothReceiveState>())
            {
                var row = new BluetoothDeviceRow("fixture", "Phone", state, true, true);
                bool pending = state is BluetoothReceiveState.Waiting or BluetoothReceiveState.Connecting or BluetoothReceiveState.Disconnecting;
                Check(row.Connected == (row.CanDisconnect && !pending)
                    && row.CanDisconnect == (state is not (BluetoothReceiveState.Disconnected or BluetoothReceiveState.Failed)),
                    $"Bluetooth {state} distinguishes a live link from a cancellable attempt");
            }
#else
            bool phone = false; const string edition = "Lite", name = "SonicRoute Lite";
#endif
            var assembly = typeof(L10n).Assembly;
            Check(assembly.GetCustomAttribute<AssemblyTitleAttribute>()?.Title == name, "assembly title identifies " + name);
            var identityType = assembly.GetType("SonicRoute.BuildIdentity")!;
            Check((string)identityType.GetField("Edition", Hidden)!.GetRawConstantValue()! == edition,
                "compiled edition identity is " + edition);
            string[] phoneTypes = { "PhonePreview", "BluetoothReceiver", "WindowsLink" };
            Check(phoneTypes.All(t => (assembly.GetType("SonicRoute.Native.Product." + t) != null) == phone),
                "native phone, Bluetooth and Windows Link types follow the edition");
            Check(assembly.GetType("SonicRoute.Native.Product.Views.QuickPanelWindow") != null,
                "desktop panel is available in both editions");
            Check(!assembly.GetReferencedAssemblies().Any(a => a.Name is "PresentationFramework" or "PresentationCore" or "System.Windows.Forms" or "System.Management" || a.Name!.StartsWith("NAudio")),
                "desktop host has no WPF, WinForms, managed WMI or NAudio references");
            var core = typeof(SonicRoute.Core.AudioService).Assembly;
            Check(!core.GetTypes().Any(t => t.Name is "AudioMeterService" or "AudioDeviceNotificationHub"
                or "SessionVolumeService" or "SystemVolumeService" or "GlobalMicMuteService" or "MicrophoneStateMonitor"
                or "EndpointVolumeSubscription" or "OutputVolumeMonitor" or "SystemDefaultDeviceService" or "LegacyAudioCatalog"),
                "historical COM audio fixtures stay out of Core");
            Check(assembly.GetType("SonicRoute.Native.Graphics.WinRect") != null &&
                assembly.GetType("SonicRoute.Native.Graphics.DrawingSurface") == null,
                "desktop keeps the shared rectangle without the graphics probe");
            foreach (var flow in new[] { SonicRoute.Core.Interop.EDataFlow.eRender, SonicRoute.Core.Interop.EDataFlow.eCapture })
            {
                const string endpoint = "{fixture}";
                var fullId = SonicRoute.Core.Interop.AudioPolicyConfig.EnsureFullDeviceId(endpoint, flow);
                Check(fullId != endpoint && SonicRoute.Core.Interop.AudioPolicyConfig.EnsureFullDeviceId(fullId, flow) == fullId &&
                    SonicRoute.Core.Interop.AudioPolicyConfig.UnpackDeviceId(fullId) == endpoint,
                    flow + " endpoint identity round-trips");
            }
            Check(SonicRoute.Core.OpenWithService.NormalizeExtension(@"C:TestTrack.WAV") == ".wav"
                && SonicRoute.Core.OpenWithService.NormalizeExtension(null) == "", "open-with extension normalization");
            string[] phoneReferences = {"SonicRoute.AndroidAudio","QRCoder","Concentus"};
            Check(assembly.GetReferencedAssemblies().Any(a => a.Name == "SonicRoute.AndroidAudio") == phone
                && (phone || !assembly.GetReferencedAssemblies().Any(a => phoneReferences.Contains(a.Name))),
                "Lite has no Android provider, QR or audio decoder assembly dependency");
            var resources = assembly.GetManifestResourceNames();
            foreach (string resource in new[] { "SonicRoute.SonicRoute.png", "SonicRoute.Resources.RuleCommand.ps1", "SonicRoute.License" })
            {
                using var embedded = assembly.GetManifestResourceStream(resource);
                Check(embedded is { Length: > 0 }, "embedded " + resource);
            }
            using (var archive = new ZipArchive(assembly.GetManifestResourceStream("SonicRoute.Resources.Lang.zip")!))
            {
                var codes = L10n.SupportedLanguages.Select(l => l.Code).ToArray();
                Check(codes.Length == 9 && archive.Entries.Count == codes.Length, "nine built-in language tables");
                foreach (string code in codes)
                {
                    using var data = archive.GetEntry(code + ".json")!.Open();
                    var table = JsonSerializer.Deserialize<Dictionary<string,string>>(data)!;
                    foreach (string feature in new[] { "WindowsLink", "Bluetooth" })
                    {
                        using var overlay = assembly.GetManifestResourceStream($"SonicRoute.Resources.{feature}.{code}.json");
                        Check((overlay != null) == phone, feature + " " + code);
                        if (overlay != null)
                            foreach (var pair in JsonSerializer.Deserialize<Dictionary<string,string>>(overlay)!)
                                table[pair.Key] = pair.Value;
                    }
                    Check(!table.Keys.Any(key => key is "St.StartMinimized" or "Settings.StartMinimizedHint" or "Qp.GlobalMute"
                        or "Qp.GlobalUnmute" or "Qp.GlobalMuted" or "Qp.GlobalUnmuted" or "Qp.AllApps"
                        or "Theme.OsdVolumeVisual" or "Theme.OsdVolumeVisualHint"
                        or "Th.OsdVolumeStyle" or "Th.OsdVolumeBar" or "Th.OsdVolumeText"), code + " omits retired controls");
                    L10n.Instance.SetLanguage(code);
                    Check(table.Count > 0 && table.Where(pair => pair.Key is not ("Lang.Code" or "Lang.NativeName" or "Lang.Custom"))
                        .All(pair => L10n.T(pair.Key) == pair.Value), code + " localization lookup");
                }
            }
            Check(assembly.GetManifestResourceNames().Contains("SonicRoute.FullRelease.files.json") == phone,
                "phone runtime package layout is embedded only in the full edition");
            var runtimeIdentity = assembly.GetType("SonicRoute.AppRuntimeIdentity")!;
            var id = Activator.CreateInstance(runtimeIdentity, BindingFlags.NonPublic | BindingFlags.Instance, null, new object?[]{false,false,null}, null)!;
            Check((string)runtimeIdentity.GetProperty("CommandEdition", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(id)! == "EditionChecks_" + edition,
                "command endpoints distinguish full and Lite instances");
            var packagedId = Activator.CreateInstance(runtimeIdentity, BindingFlags.NonPublic | BindingFlags.Instance, null, new object?[]{true,false,null}, null)!;
            string expectedStoreEdition = "EditionChecks_" + (phone ? "Store" : "StoreLite");
            Check((string)runtimeIdentity.GetProperty("CommandEdition", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(packagedId)! == expectedStoreEdition,
                "packaged store endpoints isolate Full Store and Lite Store instances");
            var store = typeof(SonicRoute.StoreInterop.NativePackageIdentity).Assembly;
            Check(store.GetReferencedAssemblies().Any(a => a.Name == "WinRT.Runtime"),
                "private WinRT projection uses the package runtime");
            Check(!store.GetExportedTypes().Any(t => t.Namespace?.StartsWith("Windows.", StringComparison.Ordinal) == true),
                "WinRT projection types stay internal");
            Check((store.GetType("SonicRoute.StoreInterop.BluetoothPlayback") != null) == phone,
                "Bluetooth playback wrapper follows the edition");
            CheckRestoreUpdateGate();
            CheckUpdatePackages(assembly,phone);
            CheckNativeCli(output);
            CheckAudioDiagnostics(output);
            CheckPhase3Capabilities(phone);
            if (phone) CheckCommandRouting(output);
            File.WriteAllText(Path.Combine(output,"result.json"),JsonSerializer.Serialize(new{Edition=edition,Assertions=_checks,PhoneCompiled=phone,
                ProductAssembly=assembly.Location,DeviceAccess=false,ProductLaunched=false,Scope="Offline Native assembly, resources, identity and protocol checks"},new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine($"PASS {_checks} {edition} edition assertions; offline only");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void CheckRestoreUpdateGate()
    {
        // A named event shares the Windows kernel namespace with mutexes. Force mutex
        // creation to fail without touching a real installation or launching a restart.
        string scope = AppRuntimeIdentity.Current.CommandEdition;
        Check(scope.StartsWith("EditionChecks_", StringComparison.Ordinal), "isolated restore probe");
        string gate = SonicRoute.Updates.UpdateInstaller.GateName(scope);
        using (var collision = new EventWaitHandle(false, EventResetMode.ManualReset, gate))
            Check(!ApplicationHost.IsUpdateGateFreeForRestore(), "restore declines an unavailable update gate");
        Check(ApplicationHost.IsUpdateGateFreeForRestore(), "restore can retry after the gate is available");
    }

    private static void CheckUpdatePackages(Assembly assembly,bool phone)
    {
        var protocol=assembly.GetType("SonicRoute.Updates.UpdateProtocol")!;
        var packageType=assembly.GetType("SonicRoute.Updates.UpdatePackage")!;
        var validate=protocol.GetMethod("ValidatePackage",Hidden)!;
        var data=new Dictionary<string,object?> { ["Edition"]="Lite",["Runtime"]="net10",["Architecture"]="x64",["Asset"]="SonicRoute-v1.30-Lite-x64.exe",
            ["Sha256"]=new string('a',64),["Size"]=100,["Files"]=new[]{new{Path="SonicRoute.exe",Sha256=new string('b',64),Size=100}} };
        object Parse()=>JsonSerializer.Deserialize(JsonSerializer.Serialize(data),packageType)!;
        validate.Invoke(null,new[]{Parse(),"Lite","x64","net10"});
        bool rejected=false; try {validate.Invoke(null,new[]{Parse(),"Full","x64","net10"});}catch(TargetInvocationException e) when(e.InnerException is InvalidDataException){rejected=true;}
        Check(rejected,"a Lite update is never accepted as the full edition");
        if (!phone) return;
        var names=((IEnumerable<string>)protocol.GetField("FullFiles",Hidden)!.GetValue(null)!).ToArray();
        data["Edition"]="Full"; data["Asset"]="SonicRoute-v1.30-x64.exe";
        data["Files"]=names.Select(n=>new{Path=n,Sha256=new string('c',64),Size=10}).ToArray();
        validate.Invoke(null,new[]{Parse(),"Full","x64","net10"});
        Check(names.SequenceEqual(new[]{"SonicRoute.exe"}),"full updates contain exactly one executable with embedded phone components");
        data["Files"]=names.Skip(1).Select(n=>new{Path=n,Sha256=new string('c',64),Size=10}).ToArray();
        rejected=false;try{validate.Invoke(null,new[]{Parse(),"Full","x64","net10"});}catch(TargetInvocationException e) when(e.InnerException is InvalidDataException){rejected=true;}
        Check(rejected,"incomplete full update is rejected before installation");
    }
}
