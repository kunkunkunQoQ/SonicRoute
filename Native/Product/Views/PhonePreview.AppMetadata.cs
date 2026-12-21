#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private const int AppMetadataCacheCapacity = 128;
    private sealed record CachedAppMetadata(AndroidApp App, CancellationToken Attachment, long CatalogEpoch, bool AttemptedIcon);

    private readonly object appMetadataGate = new();
    private readonly Dictionary<(string DeviceKey, string Package), CachedAppMetadata> appMetadata = new();
    private readonly Queue<(string DeviceKey, string Package)> appMetadataOrder = new();
    private readonly Dictionary<(string DeviceKey, string Package), (CancellationToken Attachment, long CatalogEpoch)> appMetadataInFlight = new();

    internal AndroidApp ResolveKnownAppMetadata(AndroidDevice? device, string package, string? hintLabel = null, byte[]? hintIconPng = null)
    {
        if (package == AndroidApp.DeviceAudioPackage) return AndroidApp.DeviceAudio;

        string? bestName = IsMeaningfulName(hintLabel, package) ? hintLabel!.Trim() : null;
        byte[]? bestIcon = hintIconPng is { Length: > 0 } ? hintIconPng : null;
        string bestCategory = "";
        int bestPlatformCategory = -1;

        void Merge(AndroidApp? candidate)
        {
            if (candidate == null || !string.Equals(candidate.Package, package, StringComparison.Ordinal)) return;
            if (bestName == null && IsMeaningfulName(candidate.Name, package)) bestName = candidate.Name.Trim();
            if (bestIcon == null && candidate.IconPng is { Length: > 0 }) bestIcon = candidate.IconPng;
            if (string.IsNullOrEmpty(bestCategory) && !string.IsNullOrEmpty(candidate.Category)) bestCategory = candidate.Category;
            if (bestPlatformCategory < 0 && candidate.PlatformCategory >= 0) bestPlatformCategory = candidate.PlatformCategory;
        }

        if (device != null)
        {
            string deviceKey = AndroidDeviceIdentity.Key(device);
            var attachment = Connections.AudioOperationToken(device);
            long catalogEpoch = Operations.AppCatalogRevision(device);
            CachedAppMetadata? cached;
            lock (appMetadataGate)
                appMetadata.TryGetValue((deviceKey, package), out cached);

            // 1. Current device valid metadata (current attachment + current catalog epoch, live sources/displays).
            bool cachedIsCurrent = cached != null
                && !attachment.IsCancellationRequested
                && !cached.Attachment.IsCancellationRequested
                && cached.Attachment.Equals(attachment)
                && cached.CatalogEpoch == catalogEpoch;
            if (cachedIsCurrent) Merge(cached!.App);

            foreach (var source in Sources.Sources)
                if (AndroidDeviceIdentity.Matches(source.Device, device) && string.Equals(source.App.Package, package, StringComparison.Ordinal))
                    Merge(source.App);

            if (Displays.FindByPackage(package) is { } display && AndroidDeviceIdentity.Matches(display.Device, device))
                Merge(display.App);

            // 2. Same-device historical cache only (never pull metadata from other phones).
            if (cached != null && !cachedIsCurrent) Merge(cached.App);

            foreach (var profile in Store.Profiles)
            {
                if (!AndroidDeviceIdentity.Matches(profile.LastDevice, device)) continue;
                Merge(profile.RetainedApps.FirstOrDefault(a => string.Equals(a.Package, package, StringComparison.Ordinal)));
            }

            if (ExternalAudioPreference.AndroidKey(device, package) is { } prefKey
                && Settings.FindExternalAudio(prefKey) is { App: { } savedApp })
            {
                Merge(savedApp);
            }
        }

        return new AndroidApp(package, bestName ?? package, 0, bestCategory, bestIcon, bestPlatformCategory);
    }

    internal string? TryGetCachedAppName(string deviceKey, string package)
    {
        if (string.IsNullOrWhiteSpace(package) || package == AndroidApp.DeviceAudioPackage) return null;
        lock (appMetadataGate)
        {
            if (appMetadata.TryGetValue((deviceKey, package), out var entry) && !entry.Attachment.IsCancellationRequested
                && IsMeaningfulName(entry.App.Name, entry.App.Package))
                return entry.App.Name;
        }
        return null;
    }

    internal void CacheResolvedAppMetadata(AndroidDevice device, AndroidApp resolved, CancellationToken attachment, long catalogEpoch)
    {
        if (resolved.IsDeviceAudio || string.IsNullOrWhiteSpace(resolved.Package)) return;
        if (attachment.IsCancellationRequested || !Connections.IsCurrentAudioAttachment(device)) return;
        if (Operations.AppCatalogRevision(device) != catalogEpoch) return;

        var key = (AndroidDeviceIdentity.Key(device), resolved.Package);
        AndroidApp merged;
        lock (appMetadataGate)
        {
            if (attachment.IsCancellationRequested) return;
            if (appMetadata.TryGetValue(key, out var existing)
                && !existing.Attachment.IsCancellationRequested
                && existing.Attachment.Equals(attachment)
                && existing.CatalogEpoch > catalogEpoch)
                return;

            bool sameGeneration = existing != null
                && !existing.Attachment.IsCancellationRequested
                && existing.Attachment.Equals(attachment)
                && existing.CatalogEpoch == catalogEpoch;
            merged = sameGeneration ? MergeApps(existing!.App, resolved) : resolved;
            bool attemptedIcon = (sameGeneration && existing!.AttemptedIcon) || resolved.IconPng is { Length: > 0 };
            StoreAppMetadataLocked(key, new CachedAppMetadata(merged, attachment, catalogEpoch, attemptedIcon));
        }
        PublishAppMetadata(device, merged, attachment, catalogEpoch);
    }

    private bool PublishAppMetadata(AndroidDevice device, AndroidApp app, CancellationToken attachment, long epoch)
    {
        var session = device.IsApp ? appTransport.Session(device) : null;
        if (session != null && session.Token == attachment && session.CatalogEpoch == epoch && app.IconPng is { Length: > 0 })
        {
            try { Store.RememberAppIcon(device, app, attachment); }
            catch (IOException error) { ExceptionDiagnostics.RecordRateLimited("Phone.SaveAppIcon", error); }
        }
        bool updated = Sources.UpdateAppMetadata(device, app, () => !attachment.IsCancellationRequested
            && (!device.IsApp || session != null && !session.Token.IsCancellationRequested && session.CatalogEpoch == epoch));
        if (device.IsApp && !attachment.IsCancellationRequested)
        {
            foreach (var source in Sources.Sources)
            {
                if (!source.Device.IsApp || !AndroidDeviceIdentity.Matches(source.Device, device)) continue;
                var targets = source.CaptureTargets;
                if (targets is { DeviceMedia: false } && targets.ContainsApp(app.Package))
                {
                    var (label, icon) = FormatAppCaptureTargetDisplay(source.Device, targets);
                    updated |= Sources.UpdateCaptureTargets(source, targets, label, icon);
                }
            }
        }
        return updated;
    }

    internal void PruneDisconnectedAppMetadata()
    {
        lock (appMetadataGate)
        {
            if (appMetadata.Count == 0 && appMetadataInFlight.Count == 0) return;
            bool removedAny = false;
            foreach (var pair in appMetadata.ToArray())
            {
                if (pair.Value.Attachment.IsCancellationRequested)
                {
                    appMetadata.Remove(pair.Key);
                    removedAny = true;
                }
            }
            if (removedAny && appMetadataOrder.Count > 0)
            {
                int count = appMetadataOrder.Count;
                for (int i = 0; i < count; i++)
                {
                    var key = appMetadataOrder.Dequeue();
                    if (appMetadata.ContainsKey(key)) appMetadataOrder.Enqueue(key);
                }
            }
            foreach (var pair in appMetadataInFlight.ToArray())
                if (pair.Value.Attachment.IsCancellationRequested)
                    appMetadataInFlight.Remove(pair.Key);
        }
    }

    internal void ClearAppMetadata()
    {
        lock (appMetadataGate)
        {
            appMetadata.Clear();
            appMetadataOrder.Clear();
            appMetadataInFlight.Clear();
        }
    }

    internal void EnqueueAppMetadataResolution(AndroidDevice? device, string? package)
    {
        if (device == null || !device.IsApp || string.IsNullOrWhiteSpace(package) || package == AndroidApp.DeviceAudioPackage)
            return;
        if (Volatile.Read(ref closed) != 0 || token.IsCancellationRequested || !Operations.CanListApps(device))
            return;

        var attachment = Connections.AudioOperationToken(device);
        if (attachment.IsCancellationRequested) return;
        long catalogEpoch = Operations.AppCatalogRevision(device);

        var key = (AndroidDeviceIdentity.Key(device), package);
        lock (appMetadataGate)
        {
            if (appMetadataInFlight.TryGetValue(key, out var active)
                && !active.Attachment.IsCancellationRequested
                && active.Attachment.Equals(attachment)
                && active.CatalogEpoch == catalogEpoch)
                return;
            if (appMetadata.TryGetValue(key, out var cached)
                && !cached.Attachment.IsCancellationRequested
                && cached.Attachment.Equals(attachment)
                && cached.CatalogEpoch == catalogEpoch
                && cached.AttemptedIcon)
                return;
            appMetadataInFlight[key] = (attachment, catalogEpoch);
        }

        _ = ResolveAppMetadataAsync(device, package, key, attachment, catalogEpoch);
    }

    private async Task ResolveAppMetadataAsync(AndroidDevice device, string package,
        (string DeviceKey, string Package) key, CancellationToken attachment, long catalogEpoch)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, attachment);
        AndroidApp? resolved = null;
        bool terminalAttempt = false;
        try
        {
            var rows = await Operations.AppsAsync(device, scope.Token, [package]).ConfigureAwait(false);
            resolved = rows.FirstOrDefault(r => string.Equals(r.Package, package, StringComparison.Ordinal));
            terminalAttempt = true;
        }
        catch (OperationCanceledException) { }
        catch (SrapException error) when (error.Code is "target_unavailable" or "unsupported" or "permission_required" or "permission_lost")
        {
            terminalAttempt = true;
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("NativePhone.AppMetadata", error);
        }
        finally
        {
            AndroidApp? updated = null;
            lock (appMetadataGate)
            {
                if (appMetadataInFlight.TryGetValue(key, out var active)
                    && active.Attachment.Equals(attachment)
                    && active.CatalogEpoch == catalogEpoch)
                    appMetadataInFlight.Remove(key);

                if (!scope.IsCancellationRequested
                    && Connections.IsCurrentAudioAttachment(device)
                    && Operations.AppCatalogRevision(device) == catalogEpoch)
                {
                    appMetadata.TryGetValue(key, out var previous);
                    bool sameGeneration = previous != null
                        && !previous.Attachment.IsCancellationRequested
                        && previous.Attachment.Equals(attachment)
                        && previous.CatalogEpoch == catalogEpoch;

                    if (resolved != null)
                    {
                        updated = sameGeneration ? MergeApps(previous!.App, resolved) : resolved;
                        StoreAppMetadataLocked(key, new CachedAppMetadata(updated, attachment, catalogEpoch, AttemptedIcon: true));
                    }
                    else if (terminalAttempt)
                    {
                        var fallback = sameGeneration ? previous!.App : new AndroidApp(package, package, 0, "");
                        StoreAppMetadataLocked(key, new CachedAppMetadata(fallback, attachment, catalogEpoch, AttemptedIcon: true));
                    }
                }
            }

            if (updated != null && Volatile.Read(ref closed) == 0)
            {
                bool sourceUpdated = PublishAppMetadata(device, updated, attachment, catalogEpoch);
                if (!sourceUpdated) Notify();
            }
        }
    }

    private void StoreAppMetadataLocked((string DeviceKey, string Package) key, CachedAppMetadata entry)
    {
        if (!appMetadata.ContainsKey(key))
        {
            while (appMetadata.Count >= AppMetadataCacheCapacity && appMetadataOrder.Count > 0)
            {
                var oldest = appMetadataOrder.Dequeue();
                appMetadata.Remove(oldest);
            }
            appMetadataOrder.Enqueue(key);
        }
        appMetadata[key] = entry;
    }

    private static AndroidApp MergeApps(AndroidApp current, AndroidApp incoming)
    {
        string name = IsMeaningfulName(incoming.Name, incoming.Package) ? incoming.Name.Trim() : current.Name;
        byte[]? icon = incoming.IconPng is { Length: > 0 } ? incoming.IconPng : current.IconPng;
        string category = !string.IsNullOrEmpty(incoming.Category) ? incoming.Category : current.Category;
        int platformCategory = incoming.PlatformCategory >= 0 ? incoming.PlatformCategory : current.PlatformCategory;
        return current with { Name = name, IconPng = icon, Category = category, PlatformCategory = platformCategory };
    }

    private static bool IsMeaningfulName(string? name, string package) =>
        !string.IsNullOrWhiteSpace(name) && !string.Equals(name.Trim(), package, StringComparison.Ordinal);
}
#endif
