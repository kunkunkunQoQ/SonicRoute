using System.Diagnostics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    internal string ImagePath(string source) => source.StartsWith("data:", StringComparison.Ordinal)
        ? PluginFiles.Resolve(slot.Files.Data(slot.Manifest.Id), source[5..])
        : PluginFiles.Resolve(DirectoryPath, source);

    internal NativeAppIconService.IconBitmap? ReadImage(string source, int size)
    {
        string path = ImagePath(source);
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 16777216) return null;
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return UiBitmap.TryDecodePng(bytes, size, out var pixels, out int w, out int h) ? new(pixels, w, h) : null;
    }

    private bool _prompting;
    private long _nextPrompt;
    private void Prompt(PluginFrame f)
    {
        bool open = f.Type == "shell.open";
        PluginManifest.Check(session != null && !_prompting && Environment.TickCount64 >= _nextPrompt &&
            (open ? Has("ui.shell") : Has("ui.page") || Has("ui.modify_existing")));
        var value = (open ? f.Value : f.Text) ?? "";
        PluginManifest.Check(value.Length is > 0 and <= 2048 && !value.Any(char.IsControl));
        bool directory = open && f.Verb == "folder";
        if (directory)
        {
            var root = slot.Files.Data(slot.Manifest.Id);
            value = value == "." ? root : PluginFiles.Resolve(root, value);
            PluginFiles.Safe(value);
            PluginManifest.Check(Directory.Exists(value));
        }
        else if (open)
        {
            PluginManifest.Check(Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.UserInfo == "" && uri.Host != "" && !value.Contains('\\'));
            value = uri.AbsoluteUri;
        }
        _prompting = true;
        try
        {
            bool ok = NativeDialogs.Confirm(Host.PluginWindow.Handle, Title, value) && Online;
            if (ok && open)
            {
                if (directory) PluginFiles.Safe(value);
                using var process = Process.Start(new ProcessStartInfo(value) { UseShellExecute = true });
            }
            Send(new("reply", Id: f.Id, Ok: ok));
        }
        finally { _prompting = false; _nextPrompt = Environment.TickCount64 + 1000; }
    }
}
