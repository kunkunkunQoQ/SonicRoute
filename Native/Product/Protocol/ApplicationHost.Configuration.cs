using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal async Task ExportConfigurationAsync(string path, bool plugins = false)
    {
        FlushVolumeWrites();
        var groupWrites = Task.WhenAll(_groupVolumeWriter.Completion, _volumeWriter.Completion,
            _forwardWriter?.Completion ?? Task.CompletedTask);
#if SONICROUTE_PHONE
        Task externalVolumeWrites = _externalVolumeWriter.Completion;
        var audio = externalAudioSettings;
        var phones = phone?.Store;
#endif
        var edition = CaptureEditionConfiguration();
        await _panelAudioClicks.ConfigureAwait(false);
        await groupWrites.ConfigureAwait(false);
#if SONICROUTE_PHONE
        await externalVolumeWrites.ConfigureAwait(false);
#endif
        var resolveSettings = await OnOwner(() => ConfigService.CapturePortableSettings(_config)).ConfigureAwait(false);
        await Task.Run(() =>
        {
            var sections = edition?.Invoke() ?? new Dictionary<string, byte[]>(StringComparer.Ordinal);
#if SONICROUTE_PHONE
            sections.Add("AndroidAudio", (audio ?? new(ConfigurationTransfer.AndroidAudioPath)).CaptureTransfer());
            string phonePath = ConfigurationTransfer.AndroidPhonePath;
            string legacy = Path.Combine(_environment.DataDirectory, "android-phones.json");
            string existingPath = File.Exists(phonePath) || File.Exists(phonePath + ".bak") ? phonePath : legacy;
            if (phones != null || File.Exists(existingPath) || File.Exists(existingPath + ".bak"))
                sections.Add("AndroidPhones", (phones ?? new(existingPath)).CaptureTransfer());
#endif
            if (plugins) sections.Add("Plugins", PluginPreferences.Export());
            ConfigurationTransfer.Export(path, resolveSettings(), sections);
        }).ConfigureAwait(false);
    }

    private Func<Dictionary<string, byte[]>>? CaptureEditionConfiguration()
    {
        Func<Dictionary<string, byte[]>>? capture = null;
        CaptureEditionConfiguration(ref capture);
        return capture;
    }

    partial void CaptureEditionConfiguration(ref Func<Dictionary<string, byte[]>>? capture);

    internal async Task<string?> ResetConfigurationAsync()
    {
        if (Interlocked.CompareExchange(ref _handoff, 1, 0) != 0) return "Exp.ImportRestartFailed";
        bool ready = false;
        try
        {
            if (ProductProtocol.TransactionActive()) return "Exp.ImportRestartFailed";
            using (var availability = ConfigurationTransfer.ProfileLease.TryAcquire())
                if (availability == null) return "Exp.ImportProfileBusy";
            ready = await ProductProtocol.ResetConfigurationOnRestartAsync().ConfigureAwait(false);
            if (ready) _window.RequestExit();
            return ready ? null : "Exp.ImportRestartFailed";
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Reset.Restart", error);
            return "Exp.ImportRestartFailed";
        }
        finally { if (!ready) Volatile.Write(ref _handoff, 0); }
    }

    // A failed mutex probe must not fault the async void import confirmation or start a handoff.
    internal static bool IsUpdateGateFreeForRestore()
    {
        try { return !ProductProtocol.TransactionActive(); }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Transfer.UpdateGate", error);
            return false;
        }
    }

    internal async Task<string?> RestoreConfigurationAsync(ConfigurationTransfer.Prepared prepared, bool allowScriptRules)
    {
        if (!IsUpdateGateFreeForRestore() || Interlocked.CompareExchange(ref _handoff, 1, 0) != 0) return "Exp.ImportRestartFailed";
        bool ready = false;
        string id = Guid.NewGuid().ToString("N");
        try
        {
            using (var availability = ConfigurationTransfer.ProfileLease.TryAcquire())
                if (availability == null) return "Exp.ImportProfileBusy";
            // All file I/O and child readiness waits happen off the settings owner.
            await Task.Run(() => ConfigurationTransfer.Stage(prepared, id)).ConfigureAwait(false);
            ready = await ProductProtocol.RestartWithConfigurationAsync(id, allowScriptRules).ConfigureAwait(false);
            if (ready) _window.RequestExit();
            return ready ? null : "Exp.ImportRestartFailed";
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Transfer.Restart", error);
            return "Exp.ImportRestartFailed";
        }
        finally
        {
            if (!ready)
            {
                ConfigurationTransfer.Discard(id);
                Volatile.Write(ref _handoff, 0);
            }
        }
    }
}
