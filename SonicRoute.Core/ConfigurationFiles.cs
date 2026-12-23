#if NET10_0_OR_GREATER
using System.Text;

namespace SonicRoute.Core;

/// <summary>Applies a prepared transfer before the new instance opens any configuration store.</summary>
public static class ConfigurationFiles
{
    public static string BackupDirectory => Path.Combine(AppDataRoot.DirectoryPath, "ConfigBackups");
    private static string Journal => Path.Combine(BackupDirectory, ".restore-in-progress");
    public static bool RecoveryPending => File.Exists(Journal);

    public static void WriteAtomic(string path, Action<Stream> write) => AtomicFile.Write(path, write);

    public static string Apply(IReadOnlyDictionary<string, byte[]?> replacements)
    {
        if (File.Exists(Journal)) throw new IOException("An earlier configuration restore is pending.");
        string id = Guid.NewGuid().ToString("N");
        string backup = Path.Combine(BackupDirectory, id);
        RejectLinks(backup);
        Directory.CreateDirectory(backup);
        var entries = new List<string>();
        foreach (var pair in replacements)
        {
            string target = Target(pair.Key);
            if (Directory.Exists(target)) throw new IOException("A configuration file is occupied by a directory.");
            bool exists = File.Exists(target);
            if (!exists && pair.Value == null) continue;
            if (exists)
            {
                using var old = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                string saved = Path.Combine(backup, entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                AtomicFile.Write(saved, stream => old.CopyTo(stream));
            }
            entries.Add(pair.Key);
        }
        AtomicFile.WriteAllText(Path.Combine(backup, "files.txt"), string.Join("\n", entries));
        AtomicFile.WriteAllText(Journal, id);

        int touched = 0;
        try
        {
            foreach (string relative in entries)
            {
                string target = Target(relative);
                ++touched;
                if (replacements[relative] is { } bytes)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    AtomicFile.WriteAllBytes(target, bytes);
                }
                else File.Delete(target);
            }
            File.Delete(Journal);
            return backup;
        }
        catch
        {
            // The journal stays on disk if rollback itself is interrupted or denied.
            Restore(backup, entries, touched);
            File.Delete(Journal);
            throw;
        }
    }

    public static void RecoverInterrupted()
    {
        if (!File.Exists(Journal)) return;
        RejectLinks(Journal);
        string id = File.ReadAllText(Journal);
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid configuration restore journal.");
        string backup = Path.Combine(BackupDirectory, id);
        string manifest = Path.Combine(backup, "files.txt");
        RejectLinks(manifest);
        var entries = File.ReadAllLines(manifest);
        Restore(backup, entries, entries.Length);
        File.Delete(Journal);
    }

    private static void Restore(string backup, IReadOnlyList<string> entries, int count)
    {
        var errors = new List<Exception>();
        for (int i = count - 1; i >= 0; --i)
        {
            try
            {
                string target = Target(entries[i]);
                string saved = Path.Combine(backup, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                RejectLinks(saved);
                if (!File.Exists(saved)) File.Delete(target);
                else
                {
                    if (File.Exists(target) && SameFileContents(target, saved)) continue;
                    using var original = File.OpenRead(saved);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    AtomicFile.Write(target, stream => original.CopyTo(stream));
                }
            }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0) throw new AggregateException("Configuration rollback is pending.", errors);
    }

    private static bool SameFileContents(string first, string second)
    {
        using var left = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var right = File.OpenRead(second);
        if (left.Length != right.Length) return false;
        return System.Security.Cryptography.SHA256.HashData(left).AsSpan()
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(right));
    }

    public static bool IsManagedPath(string relative)
    {
        if (relative is "config.json" or "playback-outputs.json" or "android-audio.json" or "android-phone.json" or "windows-link.json")
            return true;
        if (relative.StartsWith("Plugins/", StringComparison.Ordinal))
        {
            if (relative.Split('/') is not [_, "Full" or "Lite", "state" or "enabled", var file]) return false;
            if (relative.Contains("/state/", StringComparison.Ordinal))
            {
                if (!file.EndsWith(".json", StringComparison.Ordinal)) return false;
                file = file[..^5];
            }
            string stem = file.Split('.')[0];
            return file.Length is > 0 and <= 64 && char.IsAsciiLetterLower(file[0]) &&
                !file.EndsWith('.') && !file.Contains("..") && stem is not ("aux" or "nul" or "con" or "prn") &&
                !(stem.Length == 4 && stem[..3] is "com" or "lpt" && char.IsAsciiDigit(stem[3])) &&
                file.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.');
        }
        int slash = relative.IndexOf('/');
        if (slash < 1) return false;
        string name = relative[(slash + 1)..];
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1) return false;
        return relative[..slash] switch
        {
            "Automation" or "Lang" => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase),
            "Icons" => AppIconFiles.IsFileName(name),
            "theme-backgrounds" => name.Length == 38 && name.EndsWith(".image", StringComparison.Ordinal) &&
                Guid.TryParseExact(name[..32], "N", out _),
            _ => false
        };
    }

    private static string Target(string relative)
    {
        if (!IsManagedPath(relative)) throw new InvalidDataException("Unexpected configuration path.");
        string path = Path.Combine(AppDataRoot.DirectoryPath, relative);
        RejectLinks(path);
        return path;
    }

    public static void RejectLinks(string path)
    {
        for (string? item = Path.GetFullPath(path); item != null; item = Path.GetDirectoryName(item))
            if ((File.Exists(item) || Directory.Exists(item)) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Configuration data cannot be replaced through a junction or symbolic link.");
    }
}
#endif
