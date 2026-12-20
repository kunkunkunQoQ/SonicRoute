using Microsoft.Win32;

namespace SonicRoute.Native.Product;

// Launch the interpreter itself: a shell or the py launcher would break PID authentication.
internal readonly record struct PluginLaunch(string Executable, string Arguments, string? Directory)
{
    internal static PluginLaunch For(string entry)
    {
        string? directory = Path.GetDirectoryName(entry);
        switch (Path.GetExtension(entry).ToLowerInvariant())
        {
            case ".exe": return new(entry, "", directory);
            case ".ps1":
                var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(shell)) throw new FileNotFoundException(L10n.T("Plugin.PowerShellMissing"));
                return new(shell, $" -NoLogo -NoProfile -NonInteractive -File \"{entry}\"", directory);
            case ".py":
                var python = Python() ?? throw new FileNotFoundException(L10n.T("Plugin.PythonMissing"));
                return new(python, $" -E -B -u -X utf8 \"{entry}\"", directory);
            default: throw new InvalidDataException();
        }
    }

    internal static string? Python()
    {
        // Ignore relative PATH entries and Store execution aliases. Never search the plugin's working directory.
        static bool Installed(string path) => Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
            !path.Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string dir = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            string exe = Path.Combine(dir, "python.exe");
            if (Installed(exe)) return exe;
            exe = Path.Combine(dir, "python3.exe");
            if (Installed(exe)) return exe;
        }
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
