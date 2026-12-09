using SonicRoute.Core;
using SonicRoute.Native.Product;

static void Check(bool valid, string label)
{
    if (!valid) throw new Exception("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
}

static int[] Writers(params (string? Endpoint, int Gain)[] sinks) =>
    Enumerable.Range(0, sinks.Length)
        .Select(i => MirrorAliasPolicy.Winner(sinks, i, static s => s.Endpoint, static s => s.Gain))
        .Where(i => i >= 0).ToArray();

Check(Writers(("A", 0), ("a", 80)).SequenceEqual([1]), "muted first alias cannot suppress an audible alias");
Check(Writers(("A", 80), ("a", 0)).SequenceEqual([0]), "audible alias wins in reverse order");
Check(Writers(("A", 80), ("B", 50), ("a", 110)).SequenceEqual([2, 1]), "loudest of overlapping outputs; separate endpoint unchanged");
Check(Writers(("A", 80), ("A", 80)).SequenceEqual([0]), "equal independent gains submit a single packet");
Check(Writers(("A", 0), ("A", 0)).SequenceEqual([0]), "all-muted aliases do not unmute or duplicate");
Check(Writers(("A", -1), (null, 100), ("A", 50), ("B", -1)).SequenceEqual([2]), "retired renderers and non-desktop sinks are excluded");
foreach (string name in new[] { "SonicRoute", "SonicRoute.EXE", "SonicRoute-v2.02-x64", "sonicroute-v2.02-Lite-x64.exe",
    "SonicRoute-v12.3.10-arm64", "SonicRoute-v2.0-Lite-arm64" })
    Check(AudioService.IsInternalApplication(0, name), "recognized host: " + name);
foreach (string name in new[] { "browser", "SonicRouteHelper", "SonicRoute-v2.02-x64-preview.exe",
    "SonicRoute-vx.2-x64", "SonicRoute-v2.02-Lite-aaa", "SonicRoute-v2.02.2.3.4-arm64", "SonicRoute-v2.1-Bench-x64" })
    Check(!AudioService.IsInternalApplication(0, name), "other process retained: " + name);
