#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed class PhoneAppIconCache(ApplicationHost host, int capacity, Action invalidate)
{
    // The media card and application row can supply different PNGs for the same package.
    private readonly record struct IconKey(string AppKey, byte[] Png)
    {
        public bool Equals(IconKey other) => AppKey == other.AppKey
            && (ReferenceEquals(Png, other.Png) || Png.AsSpan().SequenceEqual(other.Png));

        public override int GetHashCode() => HashCode.Combine(AppKey, Png.Length);
    }

    private sealed record Icon(byte[] Pixels, int Width, int Height, int Version);
    private sealed record Metadata(AndroidDevice Device, CancellationToken Attachment, long CatalogEpoch, AndroidApp? App);
    private readonly Dictionary<IconKey, Icon> _icons = new();
    private readonly Queue<IconKey> _order = new();
    private readonly HashSet<IconKey> _decoding = new();
    private readonly Dictionary<string, Icon> _lastGood = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Device, string Package), Metadata> _metadata = new();
    private readonly HashSet<(string Device, string Package)> _reading = new();
    private CancellationTokenSource? _visible;
    private string? _profileId;
    private int _generation;
    private int _version;

    internal void SetProfile(string id)
    {
        if (_profileId == id) return;
        Clear();
        _profileId = id;
    }

    internal void Clear()
    {
        ++_generation;
        _icons.Clear();
        _order.Clear();
        _decoding.Clear();
        _lastGood.Clear();
        ResetMetadata();
    }

    internal void ResetMetadata()
    {
        _metadata.Clear();
        _reading.Clear();
        _visible?.Cancel();
        _visible?.Dispose();
        _visible = null;
    }

    internal AndroidApp Resolve(AndroidDevice? device, AndroidApp app)
    {
        if (app.IconPng is { Length: > 0 } || device == null || app.IsDeviceAudio) return app;
        var phone = host.Phone;
        long catalogEpoch = phone.Operations.AppCatalogRevision(device);
        var key = (AndroidDeviceIdentity.Key(device), app.Package);
        if (_metadata.TryGetValue(key, out var found) && found.Device == device
            && !found.Attachment.IsCancellationRequested && found.CatalogEpoch == catalogEpoch)
        {
            if (found.App is not { } resolved) return app;
            return resolved.Name == resolved.Package && app.Name != app.Package ? resolved with { Name = app.Name } : resolved;
        }
        if (_reading.Count >= 4 || _reading.Contains(key)) return app;
        if (!phone.Operations.CanListApps(device)) return app;
        var attachment = phone.Connections.AudioOperationToken(device);
        if (!attachment.IsCancellationRequested)
        {
            _reading.Add(key);
            _visible ??= new();
            _ = ReadMetadataAsync(device, app.Package, key, attachment, catalogEpoch, _visible.Token);
        }
        return app;
    }

    private async Task ReadMetadataAsync(AndroidDevice device, string package, (string, string) key,
        CancellationToken attachment, long catalogEpoch, CancellationToken visible)
    {
        // The reserved phone-microphone identity is not an installable package: no catalog icon to read.
        if (package == AndroidApp.DeviceMicPackage) return;
        var phone = host.Phone;
        AndroidApp? resolved = null;
        try
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(attachment, visible);
            read.Token.ThrowIfCancellationRequested();
            var rows = await phone.Operations.AppsAsync(device, read.Token, [package]).ConfigureAwait(false);
            if (rows.Count == 1 && rows[0].Package == package) resolved = rows[0];
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception error) { ExceptionDiagnostics.Record("Phone.AppIcon", error); }
        host.PostContinuation(() =>
        {
            if (visible.IsCancellationRequested) return;
            _reading.Remove(key);
            if (!attachment.IsCancellationRequested
                && phone.Connections.IsCurrentAudioAttachment(device)
                && phone.Operations.AppCatalogRevision(device) == catalogEpoch)
            {
                if (_metadata.Count >= capacity && !_metadata.ContainsKey(key)) _metadata.Remove(_metadata.Keys.First());
                _metadata[key] = new(device, attachment, catalogEpoch, resolved);
                if (resolved != null && (resolved.IconPng is { Length: > 0 } || !string.Equals(resolved.Name, resolved.Package, StringComparison.Ordinal)))
                    phone.CacheResolvedAppMetadata(device, resolved, attachment, catalogEpoch);
            }
            invalidate();
        });
    }

    internal bool TryGet(AndroidApp app, out byte[] pixels, out int width, out int height, out int version, string? key = null)
    {
        key ??= app.Package;
        Icon? icon = null;
        if (app.IconPng is { Length: > 0 } png)
        {
            var request = new IconKey(key, png);
            if (!_icons.TryGetValue(request, out icon) && _decoding.Add(request)) Decode(request, _generation);
        }
        if (icon is not { Pixels.Length: > 0 }) _lastGood.TryGetValue(key, out icon);
        if (icon != null)
        {
            (pixels, width, height, version) = (icon.Pixels, icon.Width, icon.Height, icon.Version);
            return true;
        }
        pixels = [];
        width = height = version = 0;
        return false;
    }

    private void Decode(IconKey request, int generation)
    {
        _ = Task.Run(() =>
        {
            byte[] pixels = [];
            int width = 0, height = 0;
            try { UiBitmap.TryDecodePng(request.Png, 48, out pixels, out width, out height); }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Phone.AppIcon.Decode", error);
                pixels = [];
            }
            host.PostContinuation(() =>
            {
                if (generation != _generation || !_decoding.Remove(request)) return;
                if (_icons.Count >= capacity)
                {
                    var oldest = _order.Dequeue();
                    _icons.Remove(oldest, out var evicted);
                    if (_lastGood.TryGetValue(oldest.AppKey, out var last) && ReferenceEquals(evicted, last))
                        _lastGood.Remove(oldest.AppKey);
                }
                var icon = new Icon(pixels, width, height, ++_version);
                _order.Enqueue(request);
                _icons.Add(request, icon);
                if (pixels.Length == 0) return;
                _lastGood[request.AppKey] = icon;
                invalidate();
            });
        });
    }
}
#endif
