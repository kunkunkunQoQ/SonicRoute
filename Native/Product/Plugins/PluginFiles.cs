using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Updates;

namespace SonicRoute.Native.Product;

internal sealed class PluginFiles(string root)
{
    internal string Enabled => Path.Combine(root, "enabled");
    internal string Presets => Path.Combine(root, "dsp-presets.json");
    internal string Packages => Path.Combine(root, "packages");
    internal string Package(string id) => Path.Combine(Packages, id);
    internal string Data(string id) => Path.Combine(root, "data", id);
    private string StatePath(string id) => Path.Combine(root, "state", id + ".json");
    private const int Limit = 1024 * 1024 * 1024;

    internal static bool SafeSegment(string s)
    {
        if (s.Length is 0 or > 128 || s.EndsWith('.') || s.EndsWith(' ') || s.Contains('~') ||
            s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)) return false;
        var name = s.Split('.')[0].TrimEnd().ToUpperInvariant();
        return name is not ("CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$") &&
            !(name.Length == 4 && name[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(name[3]));
    }

    internal static void Safe(string path)
    {
        UpdateProtocol.RejectReparsePoints(path);
        // File.Exists returns false for some dangling links and access errors.
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static string Resolve(string directory, string name)
    {
        var parts = name.Replace('\\', '/').Split('/');
        PluginManifest.Check(parts.Length <= 12 && parts.All(SafeSegment));
        var path = Path.GetFullPath(Path.Combine(directory, name));
        PluginManifest.Check(path.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Safe(path);
        return path;
    }

    private static void Create(string path)
    {
        Safe(path);
        Directory.CreateDirectory(path);
        Safe(path);
    }

    private static bool IgnoredDevSegment(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".hg", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".svn", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".vscode", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".idea", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".pytest_cache", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".mypy_cache", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".swp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase);

    internal static bool IsIgnoredDevPath(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return false;
        foreach (string part in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (IgnoredDevSegment(part)) return true;
        return false;
    }

    private static IEnumerable<string> Walk(string path, int depth = 0, bool skipDev = false)
    {
        PluginManifest.Check(depth <= 12);
        Safe(path);
        foreach (string item in Directory.EnumerateFileSystemEntries(path))
        {
            if (skipDev && IgnoredDevSegment(Path.GetFileName(item))) continue;
            Safe(item);
            yield return item;
            if (Directory.Exists(item))
                foreach (var child in Walk(item, depth + 1, skipDev)) yield return child;
        }
    }

    internal static void MoveWithRetry(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception e) when (attempt < 4 && (e is IOException or UnauthorizedAccessException) &&
                Directory.Exists(source) && !Directory.Exists(destination))
            {
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    internal void CleanStaleImports()
    {
        if (!Directory.Exists(root)) return;
        Safe(root);
        foreach (string dir in Directory.EnumerateDirectories(root, ".import-*"))
        {
            try { Discard(dir); }
            catch (Exception e) { ExceptionDiagnostics.RecordRateLimited("Plugins.CleanTemp", e); }
        }
    }

    internal PluginManifest Import(string input)
    {
        var manifest = Stage(input, out var stage);
        try { Install(stage, manifest.Id); return manifest; }
        finally { Discard(stage); }
    }

    internal void Install(string stage, string id)
    {
        var destination = Resolve(Packages, id);
        if (Directory.Exists(destination)) throw new IOException(L10n.T("Plugin.Duplicate"));
        Save(id, new());
        Directory.Move(stage, destination);
    }

    internal static void Discard(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var _ in Walk(path)) { }
        Directory.Delete(path, recursive: true);
    }

    internal PluginManifest Stage(string input, out string staged)
    {
        PluginManifest.Check(!string.IsNullOrWhiteSpace(input) && Path.IsPathFullyQualified(input));
        input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        Safe(input);
        bool directory = Directory.Exists(input);
        if (directory)
        {
            // A dropped parent folder or drive must never trigger a recursive search.
            PluginManifest.Check(input != Path.GetPathRoot(input) && File.Exists(Resolve(input, "plugin.json")));
            Read(input);
        }
        else PluginManifest.Check(input.EndsWith(".srplugin", StringComparison.OrdinalIgnoreCase) && new FileInfo(input).Length <= Limit);
        string stage = Path.Combine(root, ".import-" + Guid.NewGuid().ToString("N"));
        PluginManifest.Check(!stage.StartsWith(Path.TrimEndingDirectorySeparator(input) + "\\", StringComparison.OrdinalIgnoreCase));
        Create(stage);
        try
        {
            long remaining = Limit;
            byte[] buffer = new byte[65536];
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Copy(string name, Stream? source, long size)
            {
                string file = Resolve(stage, name);
                PluginManifest.Check(paths.Add(file) && paths.Count <= 4096 && size >= 0 && (remaining -= size) >= 0);
                if (source == null) { Create(file); return; }
                Create(Path.GetDirectoryName(file)!);
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int count;
                while ((count = source.Read(buffer)) != 0)
                {
                    PluginManifest.Check((size -= count) >= 0);
                    output.Write(buffer, 0, count);
                }
                PluginManifest.Check(size == 0);
            }
            if (directory)
            {
                foreach (string file in Walk(input, skipDev: true))
                {
                    using var source = Directory.Exists(file) ? null : File.OpenRead(file);
                    Copy(Path.GetRelativePath(input, file), source, source?.Length ?? 0);
                }
            }
            else
            {
                using var zip = ZipFile.OpenRead(input);
                foreach (var e in zip.Entries)
                {
                    PluginManifest.Check((e.ExternalAttributes & 0x400) == 0 && ((e.ExternalAttributes >> 16) & 0xf000) is 0 or 0x4000 or 0x8000);
                    bool folder = e.FullName.EndsWith('/');
                    using var source = folder ? null : e.Open();
                    Copy(folder ? e.FullName[..^1] : e.FullName, source, e.Length);
                }
            }
            var manifest = Read(stage);
            manifest.CheckCompatibility();
            Create(Packages);
            staged = stage;
            return manifest;
        }
        catch
        {
            Discard(stage);
            throw;
        }
    }

    internal static PluginManifest Read(string directory)
    {
        var file = Resolve(directory, "plugin.json");
        long bytes = new FileInfo(file).Length;
        PluginManifest.Check(bytes <= 1024 * 1024);
        var m = JsonSerializer.Deserialize(File.ReadAllBytes(file), PluginJson.Default.PluginManifest)
            ?? throw new InvalidDataException();
        m.Validate();
        PluginManifest.Check((m.Ui != null || File.Exists(Resolve(directory, m.Entry))) &&
            (m.DspEntry == null || File.Exists(Resolve(directory, m.DspEntry))) &&
            (m.DriverInstaller == null || File.Exists(Resolve(directory, m.DriverInstaller))));
        return m;
    }

    internal string Digest(string id) => HashPackage(Package(id));
    internal static string HashPackage(string dir)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Walk(dir).Where(File.Exists).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(dir, file) + "\0"));
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private string LockPath(string id) => Path.Combine(root, "locks", id);
    internal void LockVersion(string id, bool enabled)
    {
        PluginManifest.Check(PluginManifest.Identifier(id));
        string path = LockPath(id);
        Safe(path);
        if (!enabled) { if (File.Exists(path)) File.Delete(path); return; }
        Create(Path.GetDirectoryName(path)!);
        ConfigurationFiles.WriteAtomic(path, static _ => { });
    }

    internal PluginState Load(string id)
    {
        string file = StatePath(id);
        Safe(file);
        bool locked = File.Exists(LockPath(id));
        if (!File.Exists(file)) return new() { VersionLocked = locked };
        PluginManifest.Check(new FileInfo(file).Length <= 8 * 1024 * 1024);
        var state = JsonSerializer.Deserialize(File.ReadAllBytes(file), PluginJson.Default.PluginState) ?? throw new InvalidDataException();
        state.VersionLocked = locked;
        return state;
    }

    internal void Save(string id, PluginState state)
    {
        Create(Path.Combine(root, "state"));
        string file = StatePath(id);
        Safe(file);
        ConfigurationFiles.WriteAtomic(file, s => JsonSerializer.Serialize(s, state, PluginJson.Default.PluginState));
        // Only a discovery hint. The catalog always checks the approval digest.
        string marker = Path.Combine(Enabled, id);
        Safe(marker);
        if (state.Approval == null)
        {
            if (File.Exists(marker)) File.Delete(marker);
        }
        else if (!File.Exists(marker))
        {
            Create(Enabled);
            ConfigurationFiles.WriteAtomic(marker, static _ => { });
        }
    }

    internal void RemovePackage(string id)
    {
        PluginManifest.Check(PluginManifest.Identifier(id));
        string directory = Resolve(Packages, id);
        Discard(directory);
        LockVersion(id, false);
    }

    internal void ClearPrivateData(string id)
    {
        PluginManifest.Check(PluginManifest.Identifier(id));
        string dataDir = Resolve(Path.Combine(root, "data"), id);
        Discard(dataDir);
    }

    internal void RemoveData(string id)
    {
        ClearPrivateData(id);
        string stateFile = StatePath(id);
        Safe(stateFile);
        if (File.Exists(stateFile)) File.Delete(stateFile);
        string marker = Path.Combine(Enabled, id);
        Safe(marker);
        if (File.Exists(marker)) File.Delete(marker);
    }

    internal void OpenData(string id)
    {
        PluginManifest.Check(PluginManifest.Identifier(id));
        Prepare(id);
        if (!ShellOpen.Folder(Data(id))) throw new IOException(L10n.T("Plugin.OpenFailed"));
    }

    internal void OpenPackages()
    {
        Create(Packages);
        if (!ShellOpen.Folder(Packages)) throw new IOException(L10n.T("Plugin.OpenFailed"));
    }

    internal void Prepare(string id) => Create(Data(id));
}
