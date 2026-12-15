using System.Security.Cryptography;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task CheckRuntimeCacheAsync(string output)
    {
        string root = Path.Combine(output, "catalog-check-" + Guid.NewGuid().ToString("N"));
        var bundle = new AndroidRuntimeBundle(root);
        await using var client = new AdbClient(bundle);
        string jar = client.CatalogFile;
        using var embedded = typeof(AndroidRuntimeBundle).Assembly.GetManifestResourceStream(
            "SonicRoute.AndroidRuntime.sonicroute-catalog.jar")!;
        var expected = SHA256.HashData(embedded);
        bool Intact() => File.Exists(jar) && SHA256.HashData(File.ReadAllBytes(jar)).SequenceEqual(expected)
            && !Directory.EnumerateFiles(bundle.DirectoryPath, "*.tmp").Any();
        string old = Path.Combine(root, "obsolete", Path.GetFileName(jar));
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "older helper");
        client.ValidateCatalog();
        Check(Intact() && File.ReadAllText(old) == "older helper", "embedded JAR prepares in an independent cache without overwriting the old component");

        // Make reuse observable even on filesystems with coarse timestamp precision.
        File.SetLastWriteTimeUtc(jar, DateTime.UtcNow.AddDays(-1));
        var stamp = File.GetLastWriteTimeUtc(jar);
        client.ValidateCatalog();
        using (var read = File.Open(jar, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await new AndroidRuntimeBundle(root).PrepareAsync("audio", default);
            client.ValidateCatalog();
            Check(stamp == File.GetLastWriteTimeUtc(jar), "valid cache is reused without rewriting the file");
        }
        var damaged = new byte[checked((int)new FileInfo(jar).Length)];
        File.WriteAllBytes(jar, damaged);
        File.SetLastWriteTimeUtc(jar, stamp);
        bundle.Prepare("audio", verify: true);
        Check(Intact(), "explicit transfer validation repairs a bad cache with unchanged length and timestamp");
        File.WriteAllBytes(jar, damaged);
        File.SetLastWriteTimeUtc(jar, stamp);
        client.ValidateCatalog();
        Check(Intact(), "same-size changed cache is repaired in the same client");
        File.WriteAllBytes(jar, [0, 1, 2]);
        using (var locked = File.Open(jar, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                bundle.Prepare("audio", verify: true);
                throw new InvalidOperationException("Unreadable cache accepted.");
            }
            catch (IOException) { Check(locked.Length == 3, "unreadable component fails closed without overwriting it"); }
        }
        await bundle.PrepareAsync("audio", default);
        Check(Intact(), "truncated cache is recovered");
        File.Delete(jar);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => new AndroidRuntimeBundle(root).PrepareAsync("audio", default)));
        Check(Intact(), "concurrent preparation publishes one complete component and no staging files");
        try
        {
            await bundle.PrepareAsync("audio", new CancellationToken(true));
            throw new InvalidOperationException("Cancelled preparation completed.");
        }
        catch (OperationCanceledException) { Check(Intact(), "cancelled preparation leaves the cache intact"); }
    }
}