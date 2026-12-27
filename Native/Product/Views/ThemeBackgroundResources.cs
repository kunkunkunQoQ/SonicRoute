using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

// Owned by the UI thread. Each configured image has one render-size decode, shared
// between all its consumers. Changes to the opacity or the image crop do not reload it.
internal sealed class ThemeBackgroundResources(AppConfig config) : IDisposable
{
    internal const int MaxFileBytes = 96 * 1024 * 1024;
    internal const string FolderName = "theme-backgrounds";
    private readonly ImageSlot _main = new();
    private readonly ImageSlot _shared = new();
    private bool _cleaned;
    private static string DirectoryPath => Path.Combine(AppDataRoot.DirectoryPath, FolderName);

    internal bool SharedPreviewVisible { get; private set; }

    internal void SetSharedPreviewVisible(bool visible) =>
        SharedPreviewVisible = visible;

    internal static bool HasStoredImages => Directory.Exists(DirectoryPath);

    internal WicBackgroundImage? Get(bool shared, float width, float height)
    {
        string? id = shared ? config.SharedBackgroundImage : config.MainBackgroundImage;
        if (!Guid.TryParseExact(id, "N", out var key)) return null;
        if (!_cleaned) Clean();
        var slot = shared ? _shared : _main;
        return slot.Get(key, Bucket(width), Bucket(height));
    }

    internal bool TryImport(bool shared, string source, float width, float height, Func<bool> commit, out bool saveFailed)
    {
        saveFailed = false;
        var key = Guid.NewGuid();
        string target = PathFor(key);
        WicBackgroundImage? image = null;
        bool committed = false;
        string? previous = shared ? config.SharedBackgroundImage : config.MainBackgroundImage;
        var previousPosition = shared ? config.SharedBackgroundPosition : config.MainBackgroundPosition;
        var previousPanels = config.SharedBackgroundPanelPositions;
        try
        {
            using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length is <= 0 or > MaxFileBytes) return false;
                Directory.CreateDirectory(DirectoryPath);
                using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            int w = Bucket(width), h = Bucket(height);
            image = WicBackgroundImage.Load(target, w, h);
            if (image == null) return false;
            SetBackground(shared, key.ToString("N"), default);

            saveFailed = !commit();
            if (saveFailed) return false;
            committed = true;
            (shared ? _shared : _main).Set(key, w, h, image);
            image = null;
            Clean();
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally
        {
            image?.Dispose();
            if (!committed)
            {
                SetBackground(shared, previous, previousPosition, previousPanels);
                Delete(target);
            }
        }
    }

    internal bool TryRemove(bool shared, Func<bool> commit)
    {
        string? previous = shared ? config.SharedBackgroundImage : config.MainBackgroundImage;
        var previousPosition = shared ? config.SharedBackgroundPosition : config.MainBackgroundPosition;
        var previousPanels = config.SharedBackgroundPanelPositions;
        SetBackground(shared, null, default);

        if (!commit())
        {
            SetBackground(shared, previous, previousPosition, previousPanels);
            return false;
        }
        (shared ? _shared : _main).Dispose();
        Clean();
        return true;
    }

    private void SetBackground(bool shared, string? id, BackgroundImagePosition position, BackgroundPanelPositions panels = default)
    {
        if (shared)
        {
            config.SharedBackgroundImage = id;
            config.SharedBackgroundPosition = position;
            config.SharedBackgroundPanelPositions = panels;
        }
        else
        {
            config.MainBackgroundImage = id;
            config.MainBackgroundPosition = position;
        }
    }

    internal void ReleaseMain() => _main.Dispose();
    internal void ReleaseShared() => _shared.Dispose();

    public void Dispose()
    {
        ReleaseMain();
        ReleaseShared();
    }

    internal static string FileName(Guid key) => key.ToString("N") + ".image";
    internal static string PathFor(Guid key) => Path.Combine(DirectoryPath, FileName(key));
    private static int Bucket(float pixels) =>
        (int)Math.Clamp(MathF.Ceiling(pixels / 512f) * 512f, 512f, 3072f);

    internal void Clean()
    {
        _cleaned = true;
        // The config service retains one backup. Keep its assets until that snapshot
        // rotates as well, and remove abandoned imports left by an interrupted write.
        try
        {
            if (!Directory.Exists(DirectoryPath)) return;
            var keep = new HashSet<Guid>();
            void Keep(string? id)
            {
                if (Guid.TryParseExact(id, "N", out var key)) keep.Add(key);
            }

            Keep(config.MainBackgroundImage);
            Keep(config.SharedBackgroundImage);
            if (File.Exists(ConfigService.BackupPath))
            {
                using var backup = JsonDocument.Parse(File.ReadAllText(ConfigService.BackupPath));
                if (backup.RootElement.ValueKind != JsonValueKind.Object) return;
                foreach (var field in backup.RootElement.EnumerateObject())
                    if (field.Value.ValueKind == JsonValueKind.String &&
                        (field.Name.Equals(nameof(AppConfig.MainBackgroundImage), StringComparison.OrdinalIgnoreCase) ||
                         field.Name.Equals(nameof(AppConfig.SharedBackgroundImage), StringComparison.OrdinalIgnoreCase)))
                        Keep(field.Value.GetString());
            }
            foreach (string path in Directory.EnumerateFiles(DirectoryPath, "*.image"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var key) && !keep.Contains(key))
                    Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class ImageSlot : IDisposable
    {
        // A cached image is looked up on every animated frame. Resolve its
        // on-disk path only when a new image or a larger decode is needed.
        private Guid? _key;
        private WicBackgroundImage? _image;
        private int _width, _height;

        internal WicBackgroundImage? Get(Guid key, int width, int height)
        {
            if (_key != key || (_image is { FullResolution: false } && (width > _width || height > _height)))
            {
                if (_key == key)
                {
                    width = Math.Max(width, _width);
                    height = Math.Max(height, _height);
                }
                string path = PathFor(key);
                WicBackgroundImage? image = null;
                try
                {
                    if (new FileInfo(path).Length is > 0 and <= MaxFileBytes)
                        image = WicBackgroundImage.Load(path, width, height);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Set(key, width, height, image);
            }
            return _image;
        }

        internal void Set(Guid key, int width, int height, WicBackgroundImage? image)
        {
            _image?.Dispose();
            _image = image;
            _key = key;
            _width = width;
            _height = height;
        }

        public void Dispose()
        {
            _image?.Dispose();
            _image = null;
            _key = null;
        }
    }
}
