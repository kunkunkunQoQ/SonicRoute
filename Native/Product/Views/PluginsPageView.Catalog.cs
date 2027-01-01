using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PluginsPageView
{
    private PluginListing[]? _catalog;
    private CancellationTokenSource? _request;
    private string? _category;
    private string _installedQuery = "";

    private void CloseCatalog()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        if (_catalog == null) return;
        _catalog = null;
        _category = null;
        _search = _installedQuery;
        _scroll.Offset = 0;
        if (_active) actions.Invalidate();
    }

    private void BrowseCatalog(PluginHost host)
    {
        if (_busy || !_active) return;
        _request?.Dispose();
        var source = _request = new();
        var token = source.Token;
        _report = null;
        PluginListing[]? result = null;
        Work(async () =>
        {
            try { result = await PluginCatalog.BrowseAsync(token).ConfigureAwait(false); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Catalog", e);
                throw new InvalidDataException(L10n.T("Plugin.CatalogFailed"));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }, completed: () =>
        {
            if (_request != source || _host != host || result == null) return;
            if (_catalog == null) { _installedQuery = _search; _search = ""; }
            _catalog = result;
            _category = null;
            _scroll.Offset = 0;
        });
    }

    private void InstallAsset(PluginHost host, PluginListing listing, PluginAsset asset)
    {
        if (!_active || _busy || _host != host || _request == null || _catalog?.Contains(listing) != true) return;
        var installed = host.Slots.FirstOrDefault(s => s.Manifest.Id == listing.Id);
        if (installed?.State.VersionLocked == true) { actions.ShowNotice(L10n.T("Plugin.VersionLock")); return; }
        var prior = installed?.Manifest.Permissions ?? [];
        var added = asset.Permissions.Except(prior).Select(PermissionName);
        var removed = prior.Except(asset.Permissions).Select(PermissionName);
        string version = installed == null ? asset.Version : installed.Manifest.Version + " → " + asset.Version;
        string prompt = $"{listing.Name}  ·  {version}  ·  {asset.Arch}\n{asset.Repo}\n{asset.Url}\n" +
            $"SHA-256  {asset.Digest}\n\n{L10n.T("Plugin.Added")}  + {string.Join(", ", added)}";
        if (removed.Any()) prompt += "\n− " + string.Join(", ", removed);
        prompt += "\n\n" + L10n.T(asset.Runtime is "native_dsp" or "hybrid" ? "Plugin.Danger" :
            asset.Runtime == "declarative" ? "Plugin.DeclarationTrust" : "Plugin.Trust") +
            "\n" + L10n.T("Plugin.DownloadConfirm");
        if (!NativeDialogs.Confirm(actions.OwnerWindow.Handle, listing.Name, prompt) || _request == null) return;
        _report = null;
        var token = _request.Token;
        FinishImport(host, Download());

        async Task<PluginImport> Download()
        {
            try { return await PluginCatalog.DownloadAsync(host, asset, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(0, [], []); }
            catch (Exception e)
            {
                Core.ExceptionDiagnostics.RecordRateLimited("Plugins.Download", e);
                return new(0, [L10n.T("Plugin.CatalogFailed")], []);
            }
        }
    }

    private float DrawCatalog(D2dTarget g, UiThemePalette t, UiHitMap hit, PluginHost host, float x, float y, float width)
    {
        bool any = false;
        foreach (var listing in _catalog!)
        {
            if (_category != null && listing.Category != _category) continue;
            if (_search != "" && !(listing.Name + " " + listing.Id + " " + listing.Summary + " " + listing.Category)
                    .Contains(_search, StringComparison.CurrentCultureIgnoreCase)) continue;
            any = true;
            var slot = host.Slots.FirstOrDefault(s => s.Manifest.Id == listing.Id);
            var latest = listing.Assets[0];
            string state = slot == null ? latest.Version : slot.State.VersionLocked ? slot.Manifest.Version + " · " + L10n.T("Plugin.Pin")
                : latest.IsNewer(slot.Manifest.Version) ? slot.Manifest.Version + " → " + latest.Version : slot.Manifest.Version;
            string key = "plugins.catalog/" + listing.Id;
            string title = $"{listing.Name}  ·  {state}";
            string detail = $"{listing.Category}  ·  {latest.Repo}  ·  {latest.Arch}\n{listing.Summary}";
            float inner = width - 32;
            var info = new UiRect(x + 16, y + 42, inner, UiPrimitives.MeasureWrappedTextHeight(detail, 12, inner));
            var card = new UiRect(x, y, width, info.Bottom - y + 60);
            y = card.Bottom + 10;
            if (card.Bottom <= _viewport.Y || card.Y >= _viewport.Bottom) continue;
            UiPrimitives.DrawCard(g, t, card);
            var heading = new UiRect(info.X, card.Y + 10, inner, 24);
            g.DrawText(title, heading, t.TextPrimary, 14, 600);
            g.DrawText(detail, info, t.TextSecondary, 12, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
            hit.DescribeText(key, card, title + " " + detail);
            float w = Math.Min(190, (inner - 8) / 2);
            var button = new UiRect(info.X, info.Bottom + 12, w, 32);
            bool enabled = !_busy && slot?.State.VersionLocked != true;
            UiPrimitives.DrawSecondaryButton(g, t, hit, key + "/install", button,
                L10n.T("Plugin.Install") + " " + latest.Version, enabled && slot?.Manifest.Version != latest.Version, 12);
            if (enabled && slot?.Manifest.Version != latest.Version) _clicks[key + "/install"] = () => InstallAsset(host, listing, latest);
            var versions = button.Offset(w + 8, 0);
            UiPrimitives.DrawSecondaryButton(g, t, hit, key + "/releases", versions, L10n.T("Plugin.Release"), enabled, 12);
            if (enabled) _clicks[key + "/releases"] = () => actions.ShowCombo(versions, listing.Assets
                .Select(a => new ComboChoice(a.Url, a.Version + "  ·  " + a.Arch)).ToArray(), "",
                c => InstallAsset(host, listing, listing.Assets.First(a => a.Url == c.Key)));
        }
        if (any) return y;
        var empty = new UiRect(x, y, width, 40);
        g.DrawText(L10n.T("Plugin.CatalogEmpty"), empty, t.TextSecondary, 13, 400, UiTextAlign.Center);
        return empty.Bottom;
    }
}
