#if SONICROUTE_PHONE
using System.Diagnostics;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

// First-launch bootstrap for the bundled VB-CABLE virtual microphone. Windows only
// exposes microphone recording endpoints through an audio driver, so without a
// loopback cable (VB-CABLE / VAC / VoiceMeeter / SonicRoute driver) the
// "手机当麦克风" feature has no recording endpoint to feed. On startup, when no
// loopback pair exists yet, the bundled installer runs once elevated (UAC is the
// consent gate). Declining or failing stops future attempts; the pack stays in
// the vbcable\ folder next to the executable for manual setup.
internal static class VbCableBootstrap
{
    internal static void Ensure(AppConfig config, nint window, Func<Action, bool> post)
    {
        if (config.VbCableBootstrap is "done" or "declined") return;
        _ = Task.Run(() =>
        {
            string outcome = "declined";
            try
            {
                if (HasLoopbackPair()) outcome = "done";
                else
                {
                    string installer = Path.Combine(AppContext.BaseDirectory, "vbcable", "VBCABLE_Setup_x64.exe");
                    if (File.Exists(installer) && Run(installer))
                    {
                        outcome = "done";
                        post(() => NativeDialogs.ShowWarning(window, BuildIdentity.DisplayName, L10n.T("Config.VbCableInstalled")));
                    }
                }
            }
            catch
            {
                // A bootstrap failure must never take the app down.
            }
            if (config.VbCableBootstrap != outcome)
            {
                config.VbCableBootstrap = outcome;
                ConfigService.QueueSave(config);
            }
        });
    }

    // Any real loopback cable (or the SonicRoute driver) already gives the mic
    // feature a recording endpoint. UU远程 / Steam Streaming are not loopbacks
    // and never count — see VirtualMicTargets.
    private static bool HasLoopbackPair() =>
        VirtualMicTargets.Match(
            ProductAudio.Devices(SonicRoute.Native.Audio.Flow.Render).Select(e => (e.Id, e.Name)).ToList(),
            ProductAudio.Devices(SonicRoute.Native.Audio.Flow.Capture).Select(e => (e.Id, e.Name)).ToList()).Count > 0;

    private static bool Run(string installer)
    {
        using var process = Process.Start(new ProcessStartInfo(installer, "-i")
        {
            UseShellExecute = true,
            Verb = "runas", // driver installation requires elevation
            WorkingDirectory = Path.GetDirectoryName(installer)!
        });
        if (process == null) return false;
        if (!process.WaitForExit(180_000))
        {
            try { process.Kill(); } catch { }
            return false;
        }
        return process.ExitCode == 0;
    }
}
#endif
