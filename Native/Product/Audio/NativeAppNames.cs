using System.Diagnostics;
using System.Runtime.InteropServices;
using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal static unsafe partial class NativeAppNames
{
    private const int CacheLimit = 128;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string?> ExecutableNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string?> IndirectNames = new(StringComparer.Ordinal);

    internal static string? SessionLabel(string? name)
    {
        name = Clean(name);
        if (name?.StartsWith('@') != true) return name;
        lock (Gate)
        {
            if (IndirectNames.TryGetValue(name, out var cached)) return cached;
            string? resolved = null;
            Span<char> buffer = stackalloc char[1024];
            fixed (char* output = buffer)
                if (LoadIndirectString(name, output, (uint)buffer.Length, 0) >= 0)
                    resolved = Clean(new string(output));
            if (IndirectNames.Count >= CacheLimit) IndirectNames.Clear();
            return IndirectNames[name] = resolved;
        }
    }

    internal static string? ExecutableLabel(AudioAppInfo app)
    {
        if (app.ProcessId == 0) return null;
        string? key = app.AppIdentityKey;
        string? path = NativeAppIconService.IsExecutableKey(key)
            ? key[4..] : NativeAppIconService.TryResolveProcessPath((int)app.ProcessId);
        if (path == null) return null;
        lock (Gate)
        {
            if (ExecutableNames.TryGetValue(path, out var cached)) return cached;
            string? name = null;
            try
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                name = Clean(version.FileDescription) ?? Clean(version.ProductName);
            }
            catch (Exception error) when (error is IOException or ArgumentException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
            if (ExecutableNames.Count >= CacheLimit) ExecutableNames.Clear();
            return ExecutableNames[path] = name;
        }
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    [LibraryImport("shlwapi.dll", EntryPoint = "SHLoadIndirectString", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LoadIndirectString(string source, char* target, uint capacity, nint reserved);
}
