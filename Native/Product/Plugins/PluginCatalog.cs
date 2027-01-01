using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginAsset(string Id, string Version, string Arch, string Url, string Digest,
    string Repo, string Runtime, string[] Permissions)
{
    internal void CheckManifest(PluginManifest manifest)
    {
        PluginManifest.Check(manifest.Id == Id && manifest.Version == Version && manifest.Runtime == Runtime &&
            manifest.Permissions.ToHashSet(StringComparer.Ordinal).SetEquals(Permissions));
        manifest.CheckCompatibility();
    }

    internal bool IsNewer(string installed) => PluginManifest.TryParseVersion(Version, out var next) &&
        PluginManifest.TryParseVersion(installed, out var current) && next > current;
}

internal sealed record PluginListing(string Id, string Name, string Summary, string Category, PluginAsset[] Assets);

// No static client, startup fetch or telemetry. Only the catalog view creates
// a request. Never send the user's installed plugins, locale or device list.
internal static class PluginCatalog
{
    private const string Registry = "kunkunkunQoQ/SonicRoute-Plugins";
    private const int MetadataLimit = 1024 * 1024;
    internal static PluginListing? Parse(JsonElement entry, string id)
    {
        const string origin = "https://github.com/";
        PluginManifest.Check(entry.Str("repo").StartsWith(origin, StringComparison.Ordinal));
        string repo = entry.Str("repo")[origin.Length..], runtime = entry.Str("runtime"), category = entry.Str("category");
        string title = entry.Get("names").Str(L10n.CurrentLanguage, entry.Str("name"));
        string summary = entry.Get("summaries").Str(L10n.CurrentLanguage, entry.Str("summary"));
        PluginManifest.Check(PluginManifest.Identifier(id) && id == entry.Str("id") && PluginManifest.Label(title) &&
            PluginManifest.Text(summary, 2048) && PluginManifest.Label(category) && PluginManifest.Label(runtime) &&
            repo.Length is > 2 and <= 201 && repo.Split('/') is [var owner, var project] &&
            SafeName(owner) && SafeName(project) && (!entry.Flag("official") || repo == Registry));
        if (!entry.Get("editions").EnumerateArray().Any(e => e.GetString() == BuildIdentity.Edition) ||
            !PluginManifest.TryParseVersion(entry.Str("minHostVersion"), out var min) ||
            !PluginManifest.TryParseVersion(BuildIdentity.ProductVersion, out var current) || min > current) return null;
        var permissions = entry.Get("permissions").EnumerateArray().Select(p => p.GetString() ?? "").ToArray();
        PluginManifest.Check(permissions.Length is >= 1 and <= 64 && permissions.All(PluginManifest.Identifier));
        List<PluginAsset> assets = [];
        foreach (var item in entry.Get("releases").EnumerateArray())
        {
            string arch = item.Str("arch"), version = item.Str("version");
            if (arch != "any" && arch != PluginManifest.CurrentArch) continue;
            string url = item.Str("url"), hash = item.Str("sha256");
            string prefix = $"https://github.com/{repo}/releases/download/{id}-v{version}/";
            PluginManifest.Check(SafeName(version) && url.StartsWith(prefix, StringComparison.Ordinal) &&
                SafeName(url[prefix.Length..]) && url.EndsWith(".srplugin", StringComparison.OrdinalIgnoreCase) &&
                hash.Length == 64 && hash.All(char.IsAsciiHexDigit) && assets.Count < 256);
            assets.Add(new(id, version, arch, url, hash, repo, runtime, permissions));
        }
        return assets.Count == 0 ? null : new(id, title, summary, category, assets.ToArray());
    }

    private static bool SafeName(string name) => name.Length is > 0 and <= 255 && name is not ("." or "..") &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '+');

    private static HttpClient Client()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SonicRoute-Catalog/1");
        return http;
    }

    private static async Task Transfer(HttpClient http, string address, Stream output, int limit, CancellationToken token)
    {
        var uri = new Uri(address);
        for (int hop = 0; hop < 5; hop++)
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                PluginManifest.Check(uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo == "" &&
                    uri.Host is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com" or "github-releases.githubusercontent.com");
                continue;
            }
            response.EnsureSuccessStatusCode();
            PluginManifest.Check(response.Content.Headers.ContentLength is not long length || length <= limit);
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] buffer = new byte[65536];
            while (await body.ReadAsync(buffer, token).ConfigureAwait(false) is > 0 and var n)
            {
                PluginManifest.Check((limit -= n) >= 0);
                await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
            }
            return;
        }
        throw new InvalidDataException();
    }

    internal static async Task<PluginListing[]> BrowseAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var http = Client();
        async Task<JsonElement> Read(string url)
        {
            using var buffer = new MemoryStream();
            await Transfer(http, url, buffer, MetadataLimit, deadline.Token).ConfigureAwait(false);
            return JsonElement.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        var folders = await Read($"https://api.github.com/repos/{Registry}/contents/plugins").ConfigureAwait(false);
        var ids = folders.EnumerateArray().Where(f => f.Str("type") == "dir")
            .Select(f => f.Str("name")).Where(PluginManifest.Identifier).Distinct().ToArray();
        PluginManifest.Check(ids.Length <= 256);
        var result = new List<PluginListing>();
        foreach (var batch in ids.Chunk(4))
        {
            var entries = await Task.WhenAll(batch.Select(async id => Parse(
                await Read($"https://raw.githubusercontent.com/{Registry}/main/plugins/{id}/entry.json").ConfigureAwait(false), id))).ConfigureAwait(false);
            result.AddRange(entries.OfType<PluginListing>());
        }
        return result.ToArray();
    }

    internal static async Task<PluginImport> DownloadAsync(PluginHost host, PluginAsset asset, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".srplugin");
        using var http = Client();
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
        {
            try { await Transfer(http, asset.Url, file, 1024 * 1024 * 1024, deadline.Token).ConfigureAwait(false); }
            catch { file.Dispose(); File.Delete(path); throw; }
        }
        try
        {
            // Keep the validated file read-locked until staging is complete.
            using var read = File.OpenRead(path);
            byte[] hash = await SHA256.HashDataAsync(read, deadline.Token).ConfigureAwait(false);
            PluginManifest.Check(Convert.ToHexString(hash).Equals(asset.Digest, StringComparison.OrdinalIgnoreCase));
            deadline.Token.ThrowIfCancellationRequested();
            return await host.ImportCoreAsync([path], asset).ConfigureAwait(false);
        }
        finally { File.Delete(path); }
    }
}
