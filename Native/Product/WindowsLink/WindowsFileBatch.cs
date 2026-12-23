using System.Buffers;
using System.Security.Cryptography;
using SonicRoute.AndroidAudio;

namespace SonicRoute.Native.Product;

internal static class WindowsFileBatch
{
    private sealed record Item(string Folder, WindowsFileEntry Entry, string Destination);
    private sealed record Walk(WindowsFileTree.Folder Folder, WindowsFileTree.Entries Entries, string Path, string Identity) : IDisposable
    {
        public void Dispose() { Entries.Dispose(); Folder.Dispose(); }
    }
    private static readonly WindowsFileJson Json = WindowsFileJson.Default;

    // Retain the source identities for the length/count handshake without keeping the batch in RAM.
    // The metadata spool belongs to the live operation and Windows deletes it when its handle closes.
    private sealed class Manifest : IDisposable
    {
        private readonly FileStream _file = new(Path.Combine(Path.GetTempPath(), "sonicroute-" + Guid.NewGuid().ToString("N") + ".manifest"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 16 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        private BinaryWriter? _writer;
        private int _count;
        private long _length;
        internal WindowsFilePlan Plan => new(_count, _length);

        internal void Add(string folder, WindowsFileEntry entry, string destination)
        {
            if (entry.Length < 0 || destination.Length > WindowsFileTree.MaxFolderPath)
                throw new WindowsFileException(WindowsFileError.Path);
            try { _count = checked(_count + 1); _length = checked(_length + entry.Length); }
            catch (OverflowException error) { throw new WindowsFileException(WindowsFileError.Limit, inner: error); }
            var writer = _writer ??= new BinaryWriter(_file, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(folder);
            writer.Write(destination);
            writer.Write(entry.Name);
            writer.Write(entry.Directory);
            writer.Write(entry.Length);
            writer.Write(entry.Modified);
            writer.Write(entry.FileId);
            writer.Write(entry.Volume);
        }

        internal IEnumerable<Item> Read()
        {
            _writer?.Flush();
            _file.Position = 0;
            using var reader = new BinaryReader(_file, System.Text.Encoding.UTF8, leaveOpen: true);
            for (int i = 0; i < _count; i++)
            {
                string folder = reader.ReadString(), destination = reader.ReadString();
                yield return new(folder, new(reader.ReadString(), reader.ReadBoolean(), reader.ReadInt64(),
                    reader.ReadInt64(), reader.ReadInt64(), reader.ReadUInt32()), destination);
            }
        }

        public void Dispose()
        {
            try { _writer?.Dispose(); }
            finally { _file.Dispose(); }
        }
    }

    internal static async Task<AndroidFileProgress> PushAsync(WindowsFileLane lane, string[] paths, Progress progress, CancellationToken token)
    {
        using var manifest = new Manifest();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string absolute = WindowsFileTree.LocalFolder(path);
                string name = Path.GetFileName(absolute);
                string? parent = Path.GetDirectoryName(absolute);
                if (parent == null && name.Length == 0) name = absolute[..1];
                WindowsFileTree.RequireName(name);
                string destination = name;
                for (int i = 1; !names.Add(destination); i++) destination = AndroidFileTransfer.NumberedName(name, i);
                using var root = WindowsFileTree.OpenRoot(parent ?? absolute, readIdentity: parent == null);
                if (parent == null)
                {
                    manifest.Add(root.Path, root.AsDirectory(name), destination);
                    Scan(manifest, root, destination, token);
                }
                else AddSelection(manifest, root, root.Stat(name), destination, token);
            }
            catch (Exception error) { WindowsFileDiagnostics.Path(error, path); throw; }
        }
        return await SendAsync(lane, manifest, progress, token).ConfigureAwait(false);
    }

    internal static async Task<AndroidFileProgress> PullAsync(WindowsFileLane lane, WindowsFileTree.Folder root,
        WindowsFileEntry[] selected, Progress progress, CancellationToken token)
    {
        using var manifest = new Manifest();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var expected in selected)
        {
            token.ThrowIfCancellationRequested();
            if (expected == null || expected.Location != null || !names.Add(expected.Name))
                throw new WindowsFileException(WindowsFileError.Invalid);
            WindowsFileTree.RequireName(expected.Name);
            var current = root.Stat(expected.Name);
            bool sameIdentity = expected.FileId == 0 || (expected.Volume, expected.FileId) == (current.Volume, current.FileId);
            if (expected.Directory != current.Directory || !sameIdentity ||
                !current.Directory && (current.Length != expected.Length || current.Modified != expected.Modified))
                throw new WindowsFileException(WindowsFileError.Changed);
            AddSelection(manifest, root, current, expected.Name, token);
        }
        return await SendAsync(lane, manifest, progress, token, root.AllowedRootFinalPath).ConfigureAwait(false);
    }

    private static void AddSelection(Manifest manifest, WindowsFileTree.Folder parent, WindowsFileEntry entry,
        string destination, CancellationToken token)
    {
        manifest.Add(parent.Path, entry, destination);
        if (!entry.Directory) return;
        using var directory = parent.Descend(entry.Name);
        RequireSameDirectory(directory, entry);
        Scan(manifest, directory, destination, token);
    }

    private static void RequireSameDirectory(WindowsFileTree.Folder folder, WindowsFileEntry entry)
    {
        if (entry.FileId != 0 && folder.Identity != (entry.Volume, entry.FileId))
        {
            var error = new WindowsFileException(WindowsFileError.Changed);
            WindowsFileDiagnostics.Path(error, folder.Path);
            throw error;
        }
    }

    private static void Scan(Manifest manifest, WindowsFileTree.Folder root, string destination, CancellationToken token)
    {
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<Walk>();
        Push(root, destination);
        try
        {
            while (stack.TryPeek(out var current))
            {
                if (current.Entries.Next(token) is not { } item)
                {
                    Pop();
                    continue;
                }
                string relative = current.Path + "/" + item.Name;
                manifest.Add(current.Folder.Path, item, relative);
                if (!item.Directory) continue;
                var child = current.Folder.Descend(item.Name);
                try { RequireSameDirectory(child, item); Push(child, relative); }
                catch { child.Dispose(); throw; }
            }
        }
        finally { while (stack.Count > 0) Pop(); }

        void Push(WindowsFileTree.Folder folder, string path)
        {
            string identity = folder.TraversalIdentity();
            if (!ancestors.Add(identity))
            {
                var error = new WindowsFileException(WindowsFileError.Path);
                WindowsFileDiagnostics.Path(error, folder.Path);
                throw error;
            }
            stack.Push(new(folder, new WindowsFileTree.Entries(folder, strict: true), path, identity));
        }

        void Pop()
        {
            var current = stack.Pop();
            ancestors.Remove(current.Identity);
            if (current.Folder == root) current.Entries.Dispose();
            else current.Dispose();
        }
    }

    private static async Task<AndroidFileProgress> SendAsync(WindowsFileLane lane, Manifest manifest,
        Progress progress, CancellationToken token, string? allowedRootFinalPath = null)
    {
        var plan = manifest.Plan;
        await lane.WriteJsonAsync(WindowsLinkMessage.FilePlan, plan, Json.WindowsFilePlan, token).ConfigureAwait(false);
        await lane.ExpectAckAsync(token).ConfigureAwait(false);
        progress.Start(plan);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(WindowsFileLane.ChunkSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string saved = "";
        WindowsFileTree.Folder? parent = null;
        try
        {
            foreach (var item in manifest.Read())
            {
                token.ThrowIfCancellationRequested();
                progress.Item(item.Entry.Name);
                await lane.WriteJsonAsync(WindowsLinkMessage.FileItem,
                    new WindowsFileItem(item.Destination, item.Entry.Directory, item.Entry.Length), Json.WindowsFileItem, token).ConfigureAwait(false);
                if (!item.Entry.Directory)
                {
                    if (!string.Equals(parent?.Path, item.Folder, StringComparison.Ordinal))
                    {
                        parent?.Dispose();
                        parent = WindowsFileTree.OpenRoot(item.Folder, allowedRootFinalPath: allowedRootFinalPath);
                    }
                    await using var source = parent!.ReadFile(item.Entry);
                    long remaining = item.Entry.Length;
                    while (remaining > 0)
                    {
                        var part = buffer.AsMemory(0, (int)Math.Min(remaining, WindowsFileLane.ChunkSize));
                        await source.ReadExactlyAsync(part, token).ConfigureAwait(false);
                        hash.AppendData(part.Span);
                        await lane.WriteAsync(WindowsLinkMessage.FileChunk, part, token).ConfigureAwait(false);
                        remaining -= part.Length;
                        progress.Add(part.Length);
                    }
                    await lane.WriteAsync(WindowsLinkMessage.FileDigest, hash.GetHashAndReset(), token).ConfigureAwait(false);
                }
                saved = await lane.ReadJsonAsync(WindowsLinkMessage.FileSaved, Json.String, token).ConfigureAwait(false);
                WindowsFileTree.RequireName(saved);
                progress.Completed();
            }
            await lane.WriteAsync(WindowsLinkMessage.FileDone, default, token).ConfigureAwait(false);
            await lane.ExpectAckAsync(token).ConfigureAwait(false);
            return progress.Saved(plan.Count == 1 ? saved : "");
        }
        finally { parent?.Dispose(); ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal static async Task<AndroidFileProgress> ReceiveAsync(WindowsFileLane lane, WindowsFileTree.Folder root,
        WindowsFileEntry[]? requested, Progress progress, CancellationToken token)
    {
        var plan = await lane.ReadJsonAsync(WindowsLinkMessage.FilePlan, Json.WindowsFilePlan, token).ConfigureAwait(false);
        if (plan.Count <= 0 || plan.Length < 0)
            throw new WindowsFileException(WindowsFileError.Limit);
        root.RequireSpace(plan.Length);
        await lane.AckAsync(token).ConfigureAwait(false);
        progress.Start(plan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var wanted = requested?.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
        var directories = new Stack<(string Source, string Saved)>();
        long remaining = plan.Length;
        string saved = "";
        for (int i = 0; i < plan.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = await lane.ReadJsonAsync(WindowsLinkMessage.FileItem, Json.WindowsFileItem, token).ConfigureAwait(false);
            string[] parts = WindowsFileTree.Parts(item.Path);
            if (parts.Length == 0 || item.Length < 0 || item.Length > remaining || item.Directory && item.Length != 0)
                throw new WindowsFileException(WindowsFileError.Invalid);
            string name = parts[^1];
            string address = "";
            string sourceParent = parts.Length == 1 ? "" : item.Path[..^(name.Length + 1)];
            while (directories.TryPeek(out var directory) && directory.Source != sourceParent) directories.Pop();
            if (parts.Length > 1)
            {
                if (!directories.TryPeek(out var parent))
                    throw new WindowsFileException(WindowsFileError.Invalid);
                address = parent.Saved;
            }
            else if (wanted != null && (!wanted.Remove(name, out var expected) ||
                expected.Directory != item.Directory || expected.Length != item.Length))
                throw new WindowsFileException(WindowsFileError.Changed);

            using var folder = address.Length == 0 ? null : root.Descend(address, write: true);
            var target = folder ?? root;
            progress.Item(name);
            if (item.Directory)
            {
                saved = target.CreateDirectory(name, token);
                directories.Push((item.Path, address.Length == 0 ? saved : address + "/" + saved));
            }
            else
            {
                token.ThrowIfCancellationRequested();
                using var stage = target.Stage();
                await using var output = new FileStream(stage, FileAccess.Write, 1, isAsync: true);
                long bytes = item.Length;
                while (bytes > 0)
                {
                    var part = await lane.ReadAsync(WindowsLinkMessage.FileChunk, token).ConfigureAwait(false);
                    if (part.Length == 0 || part.Length > bytes) throw new WindowsFileException(WindowsFileError.Invalid);
                    hash.AppendData(part.Span);
                    await output.WriteAsync(part, token).ConfigureAwait(false);
                    bytes -= part.Length;
                    progress.Add(part.Length);
                }
                var digest = await lane.ReadAsync(WindowsLinkMessage.FileDigest, token).ConfigureAwait(false);
                if (!hash.GetHashAndReset().AsSpan().SequenceEqual(digest.Span))
                    throw new WindowsFileException(WindowsFileError.Invalid);
                await output.FlushAsync(token).ConfigureAwait(false);
                saved = target.Commit(stage, name, token);
                remaining -= item.Length;
            }
            progress.Completed();
            await lane.WriteJsonAsync(WindowsLinkMessage.FileSaved, saved, Json.String, token).ConfigureAwait(false);
        }
        if (remaining != 0 || wanted?.Count > 0) throw new WindowsFileException(WindowsFileError.Invalid);
        _ = await lane.ReadAsync(WindowsLinkMessage.FileDone, token).ConfigureAwait(false);
        await lane.AckAsync(token).ConfigureAwait(false);
        return progress.Saved(plan.Count == 1 ? saved : "");
    }

    internal sealed class Progress(bool receiving, Action<AndroidFileProgress> report)
    {
        private AndroidFileProgress _current = new(AndroidFilePhase.Waiting, 0, 0, "", Receiving: receiving);
        private long _last, _bytes;
        private int _completed;

        internal void Start(WindowsFilePlan plan)
        {
            try
            {
                _current = _current with
                {
                    Phase = AndroidFilePhase.Running,
                    Count = checked(_current.Count + plan.Count),
                    TotalBytes = checked(_current.TotalBytes + plan.Length)
                };
            }
            catch (OverflowException error) { throw new WindowsFileException(WindowsFileError.Limit, inner: error); }
            report(Snapshot());
        }

        internal void Item(string name) => _current = _current with { Index = _completed + 1, Text = name };

        internal void Add(int length)
        {
            _bytes += length;
            Update();
        }

        internal void Completed()
        {
            _completed++;
            Update();
        }

        private void Update()
        {
            long time = Environment.TickCount64;
            if (time - _last < 120) return;
            _last = time;
            report(Snapshot());
        }

        private AndroidFileProgress Snapshot() => _current with { Bytes = _bytes, Completed = _completed };

        internal AndroidFileProgress Saved(string name) => Snapshot() with { Phase = AndroidFilePhase.Saved, Text = _current.Count == 1 ? name : "" };
        internal AndroidFileProgress Failed(Exception error)
        {
            var code = WindowsFileException.From(error);
            return Snapshot() with
            {
                Phase = code == WindowsFileError.Cancelled ? AndroidFilePhase.Cancelled : AndroidFilePhase.Failed,
                Text = code.ToString()
            };
        }
    }
}
