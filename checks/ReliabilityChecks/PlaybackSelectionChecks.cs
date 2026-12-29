using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private static void CheckPlaybackSelection()
    {
        // No host services or real policy reads. A second lookup would see a different device.
        int reads = 0;
        var audio = new ProductAudio(new ProductRouting
        {
            ReadPersisted = (pid, flow) =>
            {
                if (pid != 42 || flow != EDataFlow.eRender) throw new InvalidOperationException("unexpected lookup");
                return ++reads == 1 ? "speaker" : null;
            }
        });
        var app = new AudioAppInfo { ProcessId = 42 };
        var explicitRoute = audio.ReadPlaybackSelection(app);
        Check(reads == 1 && explicitRoute.DisplayPrimary == "speaker" && explicitRoute.Outputs is ["speaker"],
            "one policy read supplies both primary and membership");
        var follow = audio.ReadPlaybackSelection(app);
        Check(reads == 2 && follow.Primary == null && follow.DisplayPrimary == AudioService.SystemDefaultDeviceId
            && follow.Outputs is [AudioService.SystemDefaultDeviceId], "a new snapshot observes a switch to default");
        var mirrorFirst = new ProductAudio.PlaybackSelection(
            AudioPolicyConfig.GenerateDeviceId("primary", EDataFlow.eRender), ["mirror", "primary"]);
        Check(mirrorFirst.DisplayPrimary == "primary" && mirrorFirst.Outputs[0] == "mirror",
            "display primary is independent of the mirror order");
        var offline = audio.ReadPlaybackSelection(new AudioAppInfo { ProcessId = 0, ExternalSourceId = "plugin:offline" });
        Check(reads == 2 && offline.Primary == null && offline.Outputs is [AudioService.SystemDefaultDeviceId],
            "unavailable plugin output uses the default fallback without querying Windows");
    }
}
