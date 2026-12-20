using Microsoft.Win32;

namespace SonicRoute.Native.Product;

// Launch the interpreter itself: a shell or the py launcher would break PID authentication.
internal readonly record struct PluginLaunch(string Executable, string Arguments, string? Directory, bool FallbackAnsi = false)
{
    internal static PluginLaunch For(string entry, string? interpreter = null)
    {
        string? directory = Path.GetDirectoryName(entry);
        switch (Path.GetExtension(entry).ToLowerInvariant())
        {
            case ".exe": return new(entry, "", directory);
            case ".ps1":
                if (interpreter == "pwsh")
                {
                    var pwsh = PowerShell7() ?? throw new FileNotFoundException(L10n.T("Plugin.PwshMissing"));
                    return new(pwsh, $" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{entry}\"", directory);
                }
                var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(shell)) throw new FileNotFoundException(L10n.T("Plugin.PowerShellMissing"));
                return new(shell, $" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{entry}\"", directory, FallbackAnsi: true);
            case ".py":
                var python = Python() ?? throw new FileNotFoundException(L10n.T("Plugin.PythonMissing"));
                return new(python, $" -B -u -X utf8 \"{entry}\"", directory);
            case ".js":
            case ".mjs":
                var node = Node() ?? throw new FileNotFoundException(L10n.T("Plugin.NodeMissing"));
                return new(node, $" \"{entry}\"", directory);
            default: throw new InvalidDataException();
        }
    }

    // Ignore relative PATH entries and Store execution aliases. Never search the plugin's working directory.
    private static bool Installed(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    private static string? FindOnPath(params string[] names)
    {
        foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string dir = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (string name in names)
            {
                string exe = Path.Combine(dir, name);
                if (Installed(exe)) return exe;
            }
        }
        return null;
    }

    internal static string? PowerShell7()
    {
        if (FindOnPath("pwsh.exe") is { } path) return path;
        string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
        return Installed(standard) ? standard : null;
    }

    internal static string? Node()
    {
        if (FindOnPath("node.exe") is { } path) return path;
        string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"nodejs\node.exe");
        return Installed(standard) ? standard : null;
    }

    internal static string? Python()
    {
        if (FindOnPath("python.exe", "python3.exe") is { } found) return found;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var core = hive.OpenSubKey(@"Software\Python\PythonCore");
            if (core == null) continue;
            foreach (string version in core.GetSubKeyNames().Where(v => v.StartsWith("3.", StringComparison.Ordinal))
                .OrderByDescending(v => Version.TryParse(v.Split('-')[0], out var parsed) ? parsed : null))
            {
                using var install = core.OpenSubKey(version + @"\InstallPath");
                if (install?.GetValue("ExecutablePath") is string path && Installed(path)) return path;
                if (install?.GetValue(null) is string root && Installed(Path.Combine(root, "python.exe")))
                    return Path.Combine(root, "python.exe");
            }
        }
        return null;
    }
}
