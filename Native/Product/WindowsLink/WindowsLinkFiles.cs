using System.Net.Security;
using System.Text.Json;
using SonicRoute.AndroidAudio;

namespace SonicRoute.Native.Product;

internal sealed class WindowsLinkFiles(WindowsLink link)
{
    private static readonly WindowsFileJson Json = WindowsFileJson.Default;
    private readonly Lazy<string> _downloads = new(() => ReceiveDirectorySettings.GetDownloadsFolder(requireKnownFolder: true));
    internal AndroidFileTransfers Transfers { get; } = new();
    internal event Action? Changed;

    internal string ReceiveFolder(string id)
    {
        var trust = link.FindTrust(id) ?? throw new WindowsFileException(WindowsFileError.Disconnected);
        return trust.ReceiveFolder ?? _downloads.Value;
    }

    internal void NotifyChanged() => Changed?.Invoke();

    internal void SetReceiveFolder(string id, string? path, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var folder = OpenFolder(path, write: true);
            token.ThrowIfCancellationRequested();
            link.SetFileReceiveFolder(id, folder.Path);
        }
        catch (Exception error)
        {
            WindowsFileDiagnostics.Record("SetLocalReceive", error, path);
            throw;
        }
        link.Connected(id)?.NotifyFileSettings();
        Changed?.Invoke();
    }

    internal void PeerClosed(string id)
    {
        Transfers.Cancel(id);
        Changed?.Invoke();
    }

    internal async Task<WindowsFileInfo> InfoAsync(WindowsLinkPeer peer, CancellationToken token)
    {
        using var client = await peer.OpenFileAsync(WindowsFileOperation.Info, null, null, token).ConfigureAwait(false);
        try { return await client.Lane.ReadJsonAsync(WindowsLinkMessage.FileInfo, Json.WindowsFileInfo, client.Token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            WindowsFileDiagnostics.Record("ReadInfo", error, request: client.Lane.Id);
            throw;
        }
    }

    internal bool StartPush(WindowsLinkPeer peer, string[] paths, out Task completion)
    {
        completion = Task.CompletedTask;
        if (paths.Length == 0 || !peer.SupportsFiles) return false;
        return Start(peer, WindowsFileOperation.Push, null, null, paths, out completion);
    }

    internal bool StartPull(WindowsLinkPeer peer, string folder, WindowsFileEntry[] items, out Task completion)
    {
        completion = Task.CompletedTask;
        if (items.Length == 0 || !peer.SupportsFiles) return false;
        return Start(peer, WindowsFileOperation.Pull, folder, items, null, out completion);
    }

    private bool Start(WindowsLinkPeer peer, WindowsFileOperation operation, string? folder, WindowsFileEntry[]? items,
        string[]? paths, out Task completion)
    {
        bool receiving = operation == WindowsFileOperation.Pull;
        return Transfers.TryStart(peer.Id, Initial(receiving), async (report, token) =>
        {
            var progress = new WindowsFileBatch.Progress(receiving, report);
            string? localFolder = null;
            Guid requestId = default;
            try
            {
                if (receiving) localFolder = ReceiveFolder(peer.Id);
                using var root = receiving ? OpenFolder(localFolder, write: true) : null;
                IEnumerable<WindowsFileEntry[]?> groups;
                if (receiving) groups = PullGroups(peer, folder!, items!);
                else groups = [null];
                AndroidFileProgress? result = null;
                foreach (var selection in groups)
                {
                    using var client = await peer.OpenFileAsync(operation, folder, selection, token).ConfigureAwait(false);
                    requestId = client.Lane.Id;
                    try
                    {
                        await client.Lane.ExpectAckAsync(client.Token).ConfigureAwait(false);
                        result = root != null
                            ? await WindowsFileBatch.ReceiveAsync(client.Lane, root, selection, progress, client.Token).ConfigureAwait(false)
                            : await WindowsFileBatch.PushAsync(client.Lane, paths!, progress, client.Token).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        if (error is OperationCanceledException && token.IsCancellationRequested && !peer.Token.IsCancellationRequested)
                            await peer.SendFileCancellationAsync(client.Lane.Id).ConfigureAwait(false);
                        else if (error is not WindowsFileException { Remote: true })
                            await client.Lane.ReportErrorAsync(error).ConfigureAwait(false);
                        throw;
                    }
                }
                return result ?? throw new WindowsFileException(WindowsFileError.Invalid);
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException || !token.IsCancellationRequested)
                    WindowsFileDiagnostics.Record("Transfer." + operation, error,
                        error is WindowsFileException { Remote: true } ? folder : localFolder ?? folder ?? paths?.FirstOrDefault(), requestId);
                return progress.Failed(error);
            }
        }, peer.Token, out completion, allowConcurrent: true);
    }

    private static IEnumerable<WindowsFileEntry[]> PullGroups(WindowsLinkPeer peer, string folder, WindowsFileEntry[] entries)
    {
        int limit = WindowsFileLane.MaxRequest - JsonSerializer.SerializeToUtf8Bytes(folder, Json.String).Length - 256;
        var group = new List<WindowsFileEntry>();
        int used = 0;
        foreach (var entry in entries)
        {
            int bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Json.WindowsFileEntry).Length + 1;
            if (bytes > limit) throw new WindowsFileException(WindowsFileError.Limit);
            if (used + bytes > limit || !peer.RemoteExtendedFiles && group.Count == 128)
            {
                yield return group.ToArray();
                group.Clear();
                used = 0;
            }
            group.Add(entry);
            used += bytes;
        }
        if (group.Count != 0) yield return group.ToArray();
    }

    internal async Task ServeAsync(string id, SslStream stream, CancellationToken transport)
    {
        using var lane = new WindowsFileLane(stream, transport);
        WindowsFileRequest? request = null;
        try
        {
            using var start = CancellationTokenSource.CreateLinkedTokenSource(transport);
            start.CancelAfter(TimeSpan.FromSeconds(6));
            request = await lane.ReadJsonAsync(WindowsLinkMessage.FileRequest, Json.WindowsFileRequest, start.Token).ConfigureAwait(false);
            var peer = link.Connected(id);
            if (peer == null || !peer.TryBindFile(lane.Id, request, transport, out var operation))
                throw new WindowsFileException(WindowsFileError.Disconnected);
            using (operation)
            {
                try
                {
                    var token = operation.Token;
                    token.ThrowIfCancellationRequested();
                    switch (request.Operation)
                    {
                        case WindowsFileOperation.Info:
                            await lane.WriteJsonAsync(WindowsLinkMessage.FileInfo,
                                new WindowsFileInfo(link.FileSharingEnabled ? ReceiveFolder(id) : "", link.FileSharingEnabled),
                                Json.WindowsFileInfo, token).ConfigureAwait(false);
                            break;
                        case WindowsFileOperation.Browse:
                            if (!link.FileSharingEnabled) throw new WindowsFileException(WindowsFileError.Access);
                            await BrowseAsync(request.Folder, lane, token).ConfigureAwait(false);
                            break;
                        case WindowsFileOperation.Push:
                        case WindowsFileOperation.Pull:
                            if (!link.FileSharingEnabled) throw new WindowsFileException(WindowsFileError.Access);
                            await BulkAsync(peer, request, lane, token).ConfigureAwait(false);
                            break;
                        default: throw new WindowsFileException(WindowsFileError.Unsupported);
                    }
                }
                finally { peer.ReleaseFile(lane.Id, operation); }
            }
        }
        catch (Exception failure)
        {
            if (failure is not OperationCanceledException || !transport.IsCancellationRequested)
                WindowsFileDiagnostics.Record("Serve." + (request?.Operation.ToString() ?? "Request"), failure, request?.Folder, lane.Id);
            await lane.ReportErrorAsync(failure).ConfigureAwait(false);
        }
    }

    private async Task BrowseAsync(string? address, WindowsFileLane lane, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (address == "")
        {
            await lane.WriteJsonAsync(WindowsLinkMessage.FilePage, new WindowsFilePage(SharedFoldersRoot(), false),
                Json.WindowsFilePage, token).ConfigureAwait(false);
            return;
        }
        using var directory = OpenAuthorizedSharedFolder(address);
        using var entries = new WindowsFileTree.Entries(directory, request: lane.Id);
        WindowsFileEntry? next = entries.Next(token);
        do
        {
            var page = new List<WindowsFileEntry>(WindowsFileLane.PageSize);
            while (next != null && page.Count < WindowsFileLane.PageSize)
            {
                page.Add(next);
                next = entries.Next(token);
            }
            await lane.WriteJsonAsync(WindowsLinkMessage.FilePage, new WindowsFilePage(page.ToArray(), next != null),
                Json.WindowsFilePage, token).ConfigureAwait(false);
            if (next != null)
            {
                try { await lane.ExpectAckAsync(token).ConfigureAwait(false); }
                catch (EndOfStreamException) { return; } // The peer closed the directory browser before requesting another page.
            }
        } while (next != null);
    }

    private WindowsFileEntry[] SharedFoldersRoot()
    {
        var configured = link.SharedFolders;
        if (configured.Length == 0) return [];
        var locations = new List<WindowsFileEntry>(configured.Length);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in configured)
        {
            try
            {
                string clean = WindowsFileTree.SharedFolder(raw);
                using var opened = OpenFolder(clean, write: false);
                _ = WindowsFileTree.VerifyShare(opened.Handle, clean);
                string baseName = clean.Length == 3 ? clean[..2] : Path.GetFileName(clean);
                if (string.IsNullOrEmpty(baseName)) continue;
                string label = baseName;
                for (int i = 1; !usedNames.Add(label); i++)
                    label = AndroidFileTransfer.NumberedName(baseName, i);
                locations.Add(new(label, true, 0, 0, 0, Location: clean));
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                WindowsFileDiagnostics.Record("SharedFolderRoot", error, raw);
            }
        }
        return locations.ToArray();
    }

    private WindowsFileTree.Folder OpenAuthorizedSharedFolder(string? address)
    {
        if (!link.FileSharingEnabled) throw new WindowsFileException(WindowsFileError.Access);
        string normalized = WindowsFileTree.LocalFolder(address);
        string? matchedRoot = null;
        foreach (string allowed in link.SharedFolders)
        {
            if (WindowsFileTree.IsPathWithin(normalized, allowed))
            {
                matchedRoot = WindowsFileTree.SharedFolder(allowed);
                break;
            }
        }
        if (matchedRoot == null) throw new WindowsFileException(WindowsFileError.Access);
        string allowedFinalPath;
        using (var rootHandle = OpenFolder(matchedRoot, write: false))
            allowedFinalPath = WindowsFileTree.VerifyShare(rootHandle.Handle, matchedRoot);
        return OpenFolder(normalized, write: false, allowedRootFinalPath: allowedFinalPath);
    }

    private async Task BulkAsync(WindowsLinkPeer peer, WindowsFileRequest request, WindowsFileLane lane, CancellationToken transport)
    {
        bool receiving = request.Operation == WindowsFileOperation.Push;
        if (!receiving && request.Items is not { Length: > 0 })
            throw new WindowsFileException(WindowsFileError.Invalid);
        if (!Transfers.TryStart(peer.Id, Initial(receiving), async (report, token) =>
        {
            var progress = new WindowsFileBatch.Progress(receiving, report);
            string? path = request.Folder;
            try
            {
                token.ThrowIfCancellationRequested();
                if (receiving) path = ReceiveFolder(peer.Id);
                using var root = receiving ? OpenFolder(path, write: true) : OpenAuthorizedSharedFolder(path);
                await lane.AckAsync(token).ConfigureAwait(false);
                return receiving
                    ? await WindowsFileBatch.ReceiveAsync(lane, root, null, progress, token).ConfigureAwait(false)
                    : await WindowsFileBatch.PullAsync(lane, root, request.Items!, progress, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException || !token.IsCancellationRequested)
                    WindowsFileDiagnostics.Record("Serve." + request.Operation, error, path, lane.Id);
                if (error is OperationCanceledException && !transport.IsCancellationRequested)
                    await peer.SendFileCancellationAsync(lane.Id).ConfigureAwait(false);
                else if (error is not WindowsFileException { Remote: true })
                    await lane.ReportErrorAsync(error).ConfigureAwait(false);
                return progress.Failed(error);
            }
        }, transport, out Task completion, allowConcurrent: true))
            throw new WindowsFileException(WindowsFileError.Disconnected);
        await completion.ConfigureAwait(false);
    }

    private static AndroidFileProgress Initial(bool receiving) => new(AndroidFilePhase.Waiting, 0, 0, "", Receiving: receiving);
    private static WindowsFileTree.Folder OpenFolder(string? path, bool write = false, string? allowedRootFinalPath = null)
    {
        try { return WindowsFileTree.OpenRoot(path, write, allowedRootFinalPath: allowedRootFinalPath); }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 2 or 3)
        { throw new WindowsFileException(WindowsFileError.Folder, inner: error); }
    }

    internal Task CloseAsync() => Transfers.CloseAsync();
}


internal sealed class WindowsRemoteBrowser(WindowsLinkPeer peer, string folder)
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
    private readonly SemaphoreSlim _read = new(1, 1);
    private WindowsLinkPeer.FileClient? _client;
    private int _closed;

    internal async Task<WindowsFilePage> ReadPageAsync()
    {
        if (Volatile.Read(ref _closed) != 0) throw new OperationCanceledException();
        await _read.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            if (_client == null) _client = await peer.OpenFileAsync(WindowsFileOperation.Browse, folder, null, _stop.Token).ConfigureAwait(false);
            else await _client.Lane.AckAsync(_stop.Token).ConfigureAwait(false);
            var page = await _client.Lane.ReadJsonAsync(WindowsLinkMessage.FilePage, WindowsFileJson.Default.WindowsFilePage,
                _stop.Token).ConfigureAwait(false);
            if (page.Entries is not { Length: <= WindowsFileLane.PageSize } || folder == "" && page.More)
                throw new WindowsFileException(WindowsFileError.Invalid);
            var valid = new List<WindowsFileEntry>(page.Entries.Length);
            foreach (var item in page.Entries)
            {
                try
                {
                    if (item == null || item.Length < 0 || item.Directory && item.Length != 0)
                        throw new WindowsFileException(WindowsFileError.Invalid);
                    if (folder == "")
                    {
                        string path = WindowsFileTree.LocalFolder(item.Location);
                        bool legacyDrive = path.Length == 3 && string.Equals(item.Name, path[..2], StringComparison.OrdinalIgnoreCase);
                        if (!item.Directory) throw new WindowsFileException(WindowsFileError.Invalid);
                        if (!legacyDrive) WindowsFileTree.RequireName(item.Name);
                    }
                    else if (item.Location != null)
                        throw new WindowsFileException(WindowsFileError.Invalid);
                    else WindowsFileTree.RequireName(item.Name);
                    valid.Add(item);
                }
                catch (WindowsFileException error)
                {
                    WindowsFileDiagnostics.Record("ReadDirectoryEntry", error, folder + "\\" + item?.Name, _client.Lane.Id);
                }
            }
            if (!page.More) CloseLane();
            return page with { Entries = valid.ToArray() };
        }
        catch (Exception error)
        {
            if (!_stop.IsCancellationRequested && _client != null)
                WindowsFileDiagnostics.Record("ReadDirectory", error, folder, _client.Lane.Id);
            CloseLane();
            throw;
        }
        finally { _read.Release(); }
    }

    private void CloseLane()
    {
        _client?.Dispose();
        _client = null;
    }

    internal async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _stop.Cancel();
        await _read.WaitAsync().ConfigureAwait(false);
        try { CloseLane(); _stop.Dispose(); }
        finally { _read.Release(); }
    }
}
