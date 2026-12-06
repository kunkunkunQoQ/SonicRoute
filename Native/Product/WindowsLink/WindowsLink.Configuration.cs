using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    partial void CaptureEditionConfiguration(ref Func<Dictionary<string, byte[]>>? capture)
    {
        string? name = Windows?.Name;
        capture = () => new(StringComparer.Ordinal)
        {
            ["WindowsLink"] = JsonSerializer.SerializeToUtf8Bytes(
                name ?? WindowsLinkProtocol.Load(ConfigurationTransfer.WindowsLinkPath, requireValid: true).Name,
                WindowsLinkJson.Default.String)
        };
    }
}

internal static partial class ConfigurationTransfer
{
    internal static string WindowsLinkPath => Path.Combine(AppDataRoot.DirectoryPath, "windows-link.json");

    static partial void ValidateEditionSections(JsonElement root)
    {
        if (root.TryGetProperty("WindowsLink", out var name) && name.ValueKind != JsonValueKind.String)
            throw new JsonException("Invalid Windows Link device name.");
    }

    static partial void AddEditionChanges(JsonElement root, Dictionary<string, byte[]?> replacements)
    {
        if (!root.TryGetProperty("WindowsLink", out var name)) return;
        var local = WindowsLinkProtocol.Load(WindowsLinkPath, requireValid: true);
        replacements.Add("windows-link.json", JsonSerializer.SerializeToUtf8Bytes(
            local with { Name = WindowsLinkProtocol.Name(name.GetString()) }, WindowsLinkJson.Default.WindowsLinkSettings));
    }
}
