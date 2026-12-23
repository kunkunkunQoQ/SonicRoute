using System.Reflection;

namespace SonicRoute;

internal static class BuildIdentity
{
    internal static string ProductVersion { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var assembly = typeof(BuildIdentity).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version!.ToString(2);
        int suffix = version.IndexOf('+');
        return suffix < 0 ? version : version.Substring(0, suffix);
    }

#if SONICROUTE_PHONE
    internal const string Edition = "Full";
    public const string DisplayName = "SonicRoute";
#else
    internal const string Edition = "Lite";
    public const string DisplayName = "SonicRoute Lite";
#endif
#if SONICROUTE_PLUGINS
    internal const bool PluginsEnabled = true;
#else
    internal const bool PluginsEnabled = false;
#endif
}
