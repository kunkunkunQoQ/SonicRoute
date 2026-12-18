using System.Net;
using System.Security.Cryptography;
using SonicRoute.Updates;

internal static class Program
{
    private static int _checks;
    private static void Check(bool value, string label)
    { if (!value) throw new Exception(label); _checks++; Console.WriteLine("PASS " + label); }
    private sealed class Fake : HttpMessageHandler
    {
        internal byte[] Payload = Array.Empty<byte>();
        internal int Calls;
        internal string? Url;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        { Calls++; Url = request.RequestUri?.AbsoluteUri; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) }); }
    }
    private static async Task CheckChannels()
    {
        var fake = new Fake();
        using var transport = new UpdateTransport(fake);
        async Task<string> Read(string json, bool manual)
        {
            fake.Payload = System.Text.Encoding.UTF8.GetBytes(json);
            return (await transport.CheckAsync("Lite", "x64", "2.20", CancellationToken.None, manual)).Tag;
        }
        const string stable = """{"draft":false,"prerelease":false,"tag_name":"v2.21","assets":[]}""";
        const string beta = """{"draft":false,"prerelease":true,"tag_name":"v2.22-beta","assets":[]}""";
        string ignored = string.Join(",", beta.Replace("2.22", "9.0").Replace("false", "true"),
            beta.Replace("2.22-beta", "8.0-rc"), stable.Replace("2.21", "7.0-beta"), beta.Replace("2.22-beta", "6.0"));
        Check(await Read($"[{stable},{beta},{ignored}]", true) == "v2.22-beta" &&
            fake.Url?.StartsWith(UpdateProtocol.ReleasesApi + "?") == true, "manual picks only published stable and Beta tags");
        Check(await Read($"[{beta},{stable.Replace("2.21", "2.22")}]", true) == "v2.22" &&
            await Read($"[{stable.Replace("2.21", "2.23")},{beta}]", true) == "v2.23", "stable wins ties and newer releases");
        Check(await Read(stable, false) == "v2.21" && fake.Url == UpdateProtocol.LatestApi, "automatic only queries stable");
        bool rejected = false;
        try { await Read(beta, false); } catch (InvalidDataException) { rejected = true; }
        Check(rejected, "automatic rejects even a mislabeled latest response");
        Check(UpdateProtocol.IsNewer("v2.20", "2.20", true) && !UpdateProtocol.IsNewer("v2.20", "2.20", false) &&
            !UpdateProtocol.IsNewer("v2.20-beta", "2.20", false) && !UpdateProtocol.IsNewer("v2.19", "2.20", true) &&
            UpdateProtocol.IsNewer("v2.21-beta", "2.20", false), "Beta to same-version stable allowed without downgrades");
    }
    private static async Task<int> Main(string[] args)
    {
        try
        {
            await CheckChannels();
            string directory = Path.GetFullPath(args.Single()); Directory.CreateDirectory(directory);
            byte[] payload = new byte[2 * 1024 * 1024]; new Random(42).NextBytes(payload);
            string expected = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string file = Path.Combine(directory, "source.bin"); File.WriteAllBytes(file, payload);
            using var validToken = new CancellationTokenSource();
            Check(UpdateProtocol.Hash(file) == expected && UpdateProtocol.Hash(file, validToken.Token) == expected, "cancellable buffered hash matches SHA256 and existing hash API");
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            bool canceledHash = false;
            try { UpdateProtocol.Hash(file, canceled.Token); } catch (OperationCanceledException) { canceledHash = true; }
            Check(canceledHash, "hash accepts cancellation before file work");
            var fake = new Fake { Payload = payload }; using var transport = new UpdateTransport(fake);
            var release = new UpdateRelease { Tag = "v1.30", Package = new UpdatePackage { Sha256 = expected, Size = payload.Length },
                Asset = new ReleaseAsset { Name = "fixture.bin", Url = UpdateProtocol.Repository + "/releases/download/v1.30/fixture.bin" } };
            string destination = Path.Combine(directory, "download.bin"); int verified = 0;
            using var verificationCancel = new CancellationTokenSource(); bool canceledDownload = false;
            try { await transport.DownloadAsync(release, destination, (_, _) => { }, verificationCancel.Token,
                () => { verified++; verificationCancel.Cancel(); }); }
            catch (OperationCanceledException) { canceledDownload = true; }
            Check(canceledDownload && verified == 1 && !File.Exists(destination) && !File.Exists(destination + ".partial"), "cancel at verification cannot install or retain partial payload");
            release.Package.Sha256 = new string('0', 64); bool rejected = false;
            try { await transport.DownloadAsync(release, destination, (_, _) => { }, CancellationToken.None); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && !File.Exists(destination) && !File.Exists(destination + ".partial"), "checksum mismatch rejects payload and cleans its own partial file");
            release.Package.Sha256 = expected;
            await transport.DownloadAsync(release, destination, (_, _) => { }, CancellationToken.None, () => verified++);
            Check(File.ReadAllBytes(destination).SequenceEqual(payload) && verified == 2, "verified payload moves atomically to download cache");
            int before = fake.Calls;
            await transport.DownloadAsync(release, destination, (_, _) => { }, CancellationToken.None, () => verified++);
            Check(fake.Calls == before && verified == 3, "cached payload is verified without network");
            Console.WriteLine($"RESULT passed={_checks} NETWORK=FAKE INSTALLED_OR_EXECUTED=false"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
