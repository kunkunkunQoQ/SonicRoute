using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginHost
{
    internal const int MaxImport = 64;

    internal Task<PluginImport> ImportAsync(params string[] paths) => ImportCoreAsync(paths, null);

    internal async Task<PluginImport> ImportCoreAsync(string[] paths, PluginAsset? expected)
    {
        if (paths.Length > MaxImport)
            throw new InvalidDataException(string.Format(L10n.T("Plugin.ImportLimit"), MaxImport));
        var failures = new List<string>();
        var consent = new List<PluginSlot>();
        var seen = new HashSet<string>();
        int count = 0;
        await ManageAsync(async () =>
        {
            foreach (string path in paths)
            {
                if (_closed) break;
                try
                {
                    var manifest = Files.Stage(path, out var stage);
                    try
                    {
                        string id = manifest.Id;
                        expected?.CheckManifest(manifest);
                        string? source = Directory.Exists(path) ? Path.GetFullPath(path) : null;
                        if (!seen.Add(id)) throw new IOException(L10n.T("Plugin.Duplicate"));
                        if (Directory.Exists(PluginFiles.Resolve(Files.Packages, id)))
                        {
                            var old = Slots.FirstOrDefault(s => s.Manifest.Id == id) ?? new PluginSlot(this, id);
                            var next = await UpgradeAsync(old, stage, source).ConfigureAwait(false);
                            if (!SafeMode && next.Manifest.NeedsConsent(old.Manifest)) consent.Add(next);
                        }
                        else
                        {
                            Files.Install(stage, id);
                            var slot = new PluginSlot(this, id);
                            if (source != null) { slot.State.SourceDirectory = source; slot.Save(); }
                            Slots = [.. Slots, slot];
                        }
                        count++;
                    }
                    finally { PluginFiles.Discard(stage); }
                }
                catch (Exception e)
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    string reason = e is JsonException ? L10n.T("Plugin.Invalid") : e.Message;
                    failures.Add($"{name}  ·  {reason[..Math.Min(240, reason.Length)]}");
                }
            }
        }).ConfigureAwait(false);
        return new(count, failures.ToArray(), consent.ToArray());
    }

    // Stage and validate before interrupting audio. Never transfer the approval
    // digest to an unverified file or to a package with broader permissions.
    internal Task ReloadAsync(PluginSlot slot, string path) => ManageAsync(async () =>
    {
        if (slot.State.VersionLocked || !slot.Enabled || !slot.State.WatchSource || !Slots.Contains(slot) || path != slot.State.SourceDirectory) return;
        var manifest = Files.Stage(path, out var stage);
        try
        {
            PluginManifest.Check(manifest.Id == slot.Manifest.Id);
            if (Files.Digest(manifest.Id) == PluginFiles.HashPackage(stage)) return;
            var next = await UpgradeAsync(slot, stage, path).ConfigureAwait(false);
            if (!next.Enabled) next.Log = L10n.T("Plugin.Changed");
            Shell?.TryPost(() => Shell.PluginViewsChanged());
        }
        finally { PluginFiles.Discard(stage); }
    });

    private async Task<PluginSlot> UpgradeAsync(PluginSlot old, string stage, string? source)
    {
        if (old.State.VersionLocked) throw new InvalidOperationException(L10n.T("Plugin.VersionLock"));
        string id = old.Manifest.Id, path = old.DirectoryPath;
        string digest = PluginFiles.HashPackage(stage), backup = stage + ".old";
        old.Verify();
        bool enabled = old.Enabled && old.Dsp?.Bypassed != true;
        await old.SetAsync(false, shutdown: true).ConfigureAwait(false);
        if (!enabled) old.State.Approval = null;
        PluginSlot? next = null;
        bool moved = false, installed = false;
        try
        {
            Files.Save(id, old.State with { Approval = null });
            PluginFiles.MoveWithRetry(path, backup);
            moved = true;
            PluginFiles.MoveWithRetry(stage, path);
            installed = true;
            next = new PluginSlot(this, id);
            next.Verify(digest);
            next.State.WatchSource &= source != null && source == old.State.SourceDirectory && !next.Manifest.NeedsConsent(old.Manifest);
            next.State.SourceDirectory = source;
            Slots = Slots.Contains(old) ? Slots.Select(s => s == old ? next : s).ToArray() : [.. Slots, next];
            if (enabled && !next.Manifest.NeedsConsent(old.Manifest))
            {
                if (SafeMode) { next.State.Approval = digest; next.Save(); }
                else
                {
                    if (next.Manifest.HasProcess) next.Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await next.SetAsync(true, order: old.Order).ConfigureAwait(false);
                    if (next.Registered != null) await next.Registered.Task.WaitAsync(TimeSpan.FromSeconds(7)).ConfigureAwait(false);
                }
            }
            else next.Save();
        }
        catch
        {
            if (next != null) await next.SetAsync(false, shutdown: true).ConfigureAwait(false);
            bool rollbackOk = !installed && !moved;
            if (!rollbackOk)
            {
                try
                {
                    if (installed) PluginFiles.MoveWithRetry(path, stage);
                    if (moved) PluginFiles.MoveWithRetry(backup, path);
                    rollbackOk = true;
                }
                catch (Exception rollbackEx) { ExceptionDiagnostics.Record("Plugins.Rollback", rollbackEx); }
            }
            if (rollbackOk)
            {
                Slots = Slots.Select(s => s == next ? old : s).ToArray();
                old.Save();
                if (enabled && !SafeMode)
                {
                    try { await old.SetAsync(true, order: old.Order).ConfigureAwait(false); }
                    catch (Exception restoreEx) { ExceptionDiagnostics.Record("Plugins.RollbackRestore", restoreEx); }
                }
            }
            else
            {
                try { Files.Save(id, old.State with { Approval = null, WatchSource = false }); }
                catch (Exception stateEx) { ExceptionDiagnostics.Record("Plugins.RollbackState", stateEx); }
                PluginSlot? diskSlot = null;
                if (Directory.Exists(path))
                {
                    try { diskSlot = new PluginSlot(this, id); }
                    catch (Exception reloadEx) { ExceptionDiagnostics.Record("Plugins.RollbackReload", reloadEx); }
                }
                Slots = diskSlot != null
                    ? Slots.Select(s => s == next || s == old ? diskSlot : s).ToArray()
                    : Slots.Where(s => s != next && s != old).ToArray();
                try { PluginFiles.Discard(backup); }
                catch (Exception backupEx) { ExceptionDiagnostics.Record("Plugins.RollbackBackup", backupEx); }
            }
            throw;
        }
        finally { if (next != null) next.Registered = null; }
        try { PluginFiles.Discard(backup); }
        catch (Exception e) { ExceptionDiagnostics.Record("Plugins.Backup", e); }
        return next;
    }
}
