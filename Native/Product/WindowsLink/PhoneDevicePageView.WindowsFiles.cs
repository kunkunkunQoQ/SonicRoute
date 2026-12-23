using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private string? _windowsFileDevice;
    private WindowsLinkPeer? _windowsFilePeer;
    private WindowsFileInfo? _windowsFileInfo;
    private CancellationTokenSource? _windowsFileInfoRequest;
    private WindowsRemoteBrowser? _windowsBrowser;
    private readonly Dictionary<string, WindowsFileEntry> _windowsEntries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _windowsSharedRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AndroidStorageFile> _windowsRows = [];
    private bool _windowsMore;

    private void OnWindowsTransferChanged(string id)
    {
        if (id == _windowsConfigId) OnWindowsDevicesChanged();
    }

    private void RefreshWindowsFiles()
    {
        string? id = IsConnectionPage ? null : _windowsConfigId;
        var current = id == null ? null : _actions.Host.Windows?.Connected(id);
        if (_windowsFileDevice == id && _windowsFilePeer == current) return;
        if (_windowsBrowser != null) CloseAndroidPicker();
        DetachWindowsFiles();
        _windowsFilePeer = current;
        _windowsFileDevice = id;
        if (current is not { SupportsFiles: true }) return;
        current.FileSettingsChanged += OnWindowsFileSettings;
        LoadWindowsFileInfo(current);
    }

    private void DetachWindowsFiles()
    {
        if (_windowsFilePeer != null) _windowsFilePeer.FileSettingsChanged -= OnWindowsFileSettings;
        _windowsFilePeer = null;
        _windowsFileDevice = null;
        _windowsFileInfo = null;
        CancelCts(ref _windowsFileInfoRequest);
    }

    private void OnWindowsFileSettings() => _actions.Host.TryPost(() =>
    {
        if (_active && _windowsFilePeer is { SupportsFiles: true } peer) LoadWindowsFileInfo(peer);
    });

    private void LoadWindowsFileInfo(WindowsLinkPeer peer)
    {
        CancelCts(ref _windowsFileInfoRequest);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        _windowsFileInfoRequest = cts;
        var files = _actions.Host.Windows!.Files;
        _ = Task.Run(async () =>
        {
            WindowsFileInfo? info = null;
            try { info = await files.InfoAsync(peer, cts.Token).ConfigureAwait(false); }
            catch (Exception failure) when (failure is IOException or OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException
                or System.Security.Authentication.AuthenticationException or System.Text.Json.JsonException) { }
            if (!_actions.Host.TryPost(() =>
            {
                if (ReferenceEquals(_windowsFileInfoRequest, cts))
                {
                    _windowsFileInfoRequest = null;
                    _windowsFileInfo = info;
                    _actions.Invalidate();
                }
                cts.Dispose();
            })) cts.Dispose();
        });
    }

    private float RenderWindowsDeviceConfiguration(D2dTarget g, UiThemePalette t, float x, float y, float w, WindowsLinkDevice peer)
    {
        y = RenderWindowsDevice(g, t, x, y, w, peer);
        if (_actions.Host.Windows is not { } link || link.FindTrust(peer.Id) == null) return y;
        bool online = _windowsFilePeer?.SupportsFiles == true;
        bool remoteDisabled = online && _windowsFileInfo is { FileSharingEnabled: false };
        bool canUseRemoteFiles = online && !remoteDisabled;
        string local;
        try { local = link.Files.ReceiveFolder(peer.Id); }
        catch (Exception) { local = WindowsFileText.Error(WindowsFileError.Folder); }
        string remote = remoteDisabled
            ? L10n.T("WindowsLink.Off")
            : _windowsFileInfo?.ReceiveFolder is { Length: > 0 } known
                ? AndroidFileTransfer.EscapeUnsafeCharacters(known, fullPath: true) : "—";
        var status = link.Files.Transfers.Get(peer.Id);
        y = RenderFileTransferCard(g, t, x, y, w, new FileCardData(canUseRemoteFiles ? "" : null, canUseRemoteFiles, remote, local, status, Windows: true, RemoteDisabled: remoteDisabled));
        if (_showFileBrowser) return y;
        if (peer.Connected && !online)
        {
            string unsupported = L10n.T("WindowsLink.File.Unsupported");
            float height = PhoneTextHeight(unsupported, w - 2 * DeviceCardPadding);
            g.DrawText(unsupported, new UiRect(x + DeviceCardPadding, y, w - 2 * DeviceCardPadding, height), t.TextSecondary, 12f, wrap: true);
            y += height + DeviceCardGap;
        }
        y = RenderWindowsFilePermissionsCard(g, t, link, x, y, w);
        return y;
    }

    private string[]? _shareDrives;

    private void ToggleShare(WindowsLink link, string path, bool remove)
    {
        string normalized;
        try { normalized = WindowsFileTree.LocalFolder(path); }
        catch (WindowsFileException error) { _actions.ShowNotice(WindowsFileText.Error(error.Code)); return; }
        if (link.SharedFolders.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            if (remove) RunWindows(() => Task.Run(() => link.RemoveSharedFolder(normalized)));
            return;
        }
        if (normalized.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase) &&
            !NativeDialogs.Confirm(_actions.OwnerWindow.Handle, L10n.T("WindowsLink.File.AddSharedFolder"),
                string.Format(L10n.T("WindowsLink.File.SystemDrive"), normalized))) return;
        RunWindows(() => Task.Run(() => link.AddSharedFolder(normalized)));
    }

    private float RenderWindowsFilePermissionsCard(D2dTarget g, UiThemePalette theme, WindowsLink link, float x, float y, float w)
    {
        const float pad = DeviceCardPadding, switchW = 40f, folderRowH = 34f;
        float inner = MathF.Max(1f, w - 2f * pad);
        bool enabled = link.FileSharingEnabled;
        var folders = link.SharedFolders;

        string title = L10n.T("WindowsLink.File.PermissionsTitle");
        string desc = L10n.T("WindowsLink.File.PermissionsHint");
        float descH = PhoneTextHeight(desc, inner);

        var drives = _shareDrives ??= Environment.GetLogicalDrives().Where(WindowsFileTree.LocalDrive).ToArray();
        int perRow = Math.Max(1, (int)(inner / 58));
        float driveHeight = 34 * ((drives.Length + perRow - 1) / perRow);
        float listHeaderH = 28f;
        string noFoldersText = L10n.T("WindowsLink.File.NoSharedFolders");
        float foldersBodyH = folders.Length == 0
            ? PhoneTextHeight(noFoldersText, inner)
            : folders.Length * folderRowH;
        float cardH = pad * 2f + 26f + 6f + descH + 12f + listHeaderH + 8f + driveHeight + foldersBodyH;

        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);

        float cx = x + pad;
        float cy = y + pad;
        var toggle = new UiRect(card.Right - pad - switchW, cy + 1f, switchW, 24f);
        UiPrimitives.DrawSwitch(g, theme, _hit, "windowslink.filesharing", toggle, enabled, !_windowsBusy);
        _hit.DescribeControl("windowslink.filesharing", toggle, title, UiAccessibleRole.CheckBox, enabled, !_windowsBusy);
        g.DrawText(title, new UiRect(cx, cy, MathF.Max(20f, toggle.X - cx - 10f), 26f),
            theme.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);
        cy += 32f;

        DrawHint(g, theme, "windowslink.filesharing.hint", new UiRect(cx, cy, inner, descH), desc);
        cy += descH + 12f;

        string listTitle = L10n.T("WindowsLink.File.SharedFoldersTitle") + (folders.Length > 0 ? $" ({folders.Length})" : "");
        string addLabel = L10n.T("WindowsLink.File.AddSharedFolder");
        float addW = MathF.Min(inner * 0.48f, UiPrimitives.MeasureSecondaryButtonWidth(addLabel, 11.5f, hasIcon: true, minWidth: 96f));
        g.DrawText(listTitle, new UiRect(cx, cy, MathF.Max(20f, inner - addW - 8f), listHeaderH),
            theme.TextPrimary, 12.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.addshare",
            new UiRect(card.Right - pad - addW, cy, addW, listHeaderH), addLabel,
            enabled: !_windowsBusy && folders.Length < WindowsLinkProtocol.MaxSharedFolders, fontSize: 11.5f, icon: UiIcon.Folder);
        cy += listHeaderH + 8f;
        for (int i = 0; i < drives.Length; i++)
        {
            var rect = new UiRect(cx + 58 * (i % perRow), cy + 34 * (i / perRow), 52, 27);
            string id = "windowslink.drive:" + drives[i];
            bool shared = folders.Contains(drives[i], StringComparer.OrdinalIgnoreCase);
            bool canChange = !_windowsBusy && (shared || folders.Length < WindowsLinkProtocol.MaxSharedFolders);
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, id, rect, drives[i], active: shared, enabled: canChange);
            _hit.DescribeControl(id, rect, listTitle + " " + drives[i], UiAccessibleRole.CheckBox, shared, canChange);
        }
        cy += driveHeight;

        if (folders.Length == 0)
        {
            DrawHint(g, theme, "windowslink.sharedfolders.empty", new UiRect(cx, cy, inner, foldersBodyH), noFoldersText);
        }
        else
        {
            for (int i = 0; i < folders.Length; i++)
            {
                if (i > 0)
                    g.DrawLine(cx, cy, card.Right - pad, cy, theme.Border.WithAlphaFraction(0.5f), 1f, roundCaps: false);
                string folderPath = AndroidFileTransfer.EscapeUnsafeCharacters(folders[i], fullPath: true);
                var removeRect = new UiRect(card.Right - pad - 28f, cy + 3f, 28f, 28f);
                UiPrimitives.DrawGhostIconButton(g, theme, _hit, "windowslink.unshare:" + i, removeRect,
                    UiIcon.Close, 12f, enabled: !_windowsBusy, tooltip: L10n.T("WindowsLink.File.RemoveSharedFolder"));
                var pathRect = new UiRect(cx, cy, MathF.Max(20f, removeRect.X - cx - 8f), folderRowH);
                g.DrawText(folderPath, pathRect, theme.TextPrimary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                if (PhoneTextWidth(folderPath, 12f) > pathRect.Width)
                    _hit.Add("windowslink.sharedfolder.tip:" + i, pathRect, UiCursorKind.Arrow, folderPath);
                cy += folderRowH;
            }
        }

        return card.Bottom + DeviceCardGap;
    }

    private bool HandleWindowsFileAction(string id, UiRect bounds)
    {
        if (IsConnectionPage || _windowsConfigId is not { } device || _actions.Host.Windows is not { } link ||
            link.FindTrust(device) is not { } record) return false;
        var peer = _windowsFilePeer is { SupportsFiles: true } current ? current : null;
        var files = link.Files;
        switch (id)
        {
            case "phone.sendfile":
                if (peer != null) SendWindowsFiles(NativeDialogs.OpenMultiple(_actions.OwnerWindow.Handle, "All Files|*.*", L10n.T("Phone.FileSend")));
                return true;
            case "phone.sendfolder":
                if (peer != null && NativeDialogs.BrowseFolder(_actions.OwnerWindow.Handle, L10n.T("WindowsLink.File.SendFolder")) is { } send)
                    SendWindowsFiles([send]);
                return true;
            case "phone.browsefiles":
                if (peer != null && _windowsFileInfo?.FileSharingEnabled != false) OpenWindowsPicker();
                return true;
            case "phone.localfolder":
                string? currentPath = record.ReceiveFolder;
                if (currentPath == null)
                {
                    try { currentPath = files.ReceiveFolder(device); }
                    catch (Exception) { }
                }
                if (NativeDialogs.BrowseFolder(_actions.OwnerWindow.Handle, L10n.T("Phone.FileReceiveFolder"), currentPath) is { } local &&
                    _active && _windowsConfigId == device)
                    SetWindowsReceiveFolder(() => Task.Run(() => files.SetReceiveFolder(device, local)), peer, null);
                return true;
            case "phone.cancelfile":
                files.Transfers.Cancel(device);
                return true;
            case "phone.fileclose":
                CloseAndroidPicker();
                return true;
            case "phone.folderup":
                if (peer != null && _showFileBrowser) GoUpWindows();
                return true;
            case "phone.filerefresh":
                if (peer != null && _showFileBrowser) LoadWindowsFolder(_remoteFolder);
                return true;
            case "phone.filemore":
                if (!_remoteLoading && _windowsMore && _windowsBrowser is { } browser) ReadWindowsPage(browser);
                return true;
            case "phone.filepath":
                if (peer != null && _showFileBrowser)
                    _actions.StartInlineEdit(id, bounds, _remoteFolder, null, (value, _) =>
                    {
                        if (_active && _windowsFilePeer == peer) LoadWindowsFolder(value);
                    }, selectAll: true, maxLength: WindowsFileTree.MaxFolderPath);
                return true;
            case "phone.rfileact":
                if (peer != null && _showFileBrowser && !_remoteLoading && _remoteError == null && _selectedRemoteFiles.Count > 0)
                {
                    var entries = _selectedRemoteFiles.Select(name => _windowsEntries[name]).ToArray();
                    if (files.StartPull(peer, _remoteFolder, entries, out _)) CloseAndroidPicker();
                    else _actions.ShowNotice(WindowsFileText.Error(WindowsFileError.Busy));
                }
                return true;
        }

        if (peer == null || !_showFileBrowser || _remoteLoading) return false;
        const string checkPrefix = "phone.rcheck:";
        string rowPrefix = $"phone.rfile:{_remoteFolder}/";
        bool check = id.StartsWith(checkPrefix, StringComparison.Ordinal);
        if (!check && !id.StartsWith(rowPrefix, StringComparison.Ordinal)) return false;
        string name = id[(check ? checkPrefix.Length : rowPrefix.Length)..];
        if (!_windowsEntries.TryGetValue(name, out var entry)) return true;
        if (entry.Directory && !check) LoadWindowsFolder(entry.Location ?? Path.Combine(_remoteFolder, name));
        else if (!_selectedRemoteFiles.Remove(name)) _selectedRemoteFiles.Add(name);
        _actions.Invalidate();
        return true;
    }

    private void SendWindowsFiles(string[] paths)
    {
        if (paths.Length == 0 || !_active || _showFileBrowser || _windowsConfigId == null ||
            _windowsFilePeer is not { SupportsFiles: true } peer || peer.Id != _windowsConfigId) return;
        if (!_actions.Host.Windows!.Files.StartPush(peer, paths, out _))
            _actions.ShowNotice(WindowsFileText.Error(WindowsFileError.Disconnected));
    }

    private async void SetWindowsReceiveFolder(Func<Task> work, WindowsLinkPeer? peer, WindowsRemoteBrowser? picker)
    {
        if (picker != null)
        {
            _remoteLoading = true;
            _actions.Invalidate();
        }
        string? message = null;
        try { await work().ConfigureAwait(false); }
        catch (Exception error) { message = WindowsFileText.Error(WindowsFileException.From(error)); }
        _actions.Host.TryPost(() =>
        {
            if (!_active) return;
            if (picker != null && _windowsBrowser == picker)
            {
                _remoteLoading = false;
                if (message == null) CloseAndroidPicker();
            }
            if (picker != null && message == null && peer != null && _windowsFilePeer == peer)
                LoadWindowsFileInfo(peer);
            if (message != null) _actions.ShowNotice(message);
            _actions.Invalidate();
        });
    }

    private void RenderWindowsBrowsePath(D2dTarget g, UiThemePalette t, UiRect box)
    {
        const string tag = "phone.filepath";
        string path = _remoteFolder.Length == 0 ? L10n.T("WindowsLink.File.SharedRoots")
            : AndroidFileTransfer.EscapeUnsafeCharacters(_remoteFolder, fullPath: true);
        UiPrimitives.DrawTextBox(g, t, _hit, tag, box, _actions.ActiveInlineEditTag == tag ? "" : path,
            focused: _actions.ActiveInlineEditTag == tag);
        _hit.DescribeControl(tag, box, L10n.T("WindowsLink.File.PathLabel") + " · " + path, UiAccessibleRole.TextBox, null, true);
    }

    private void GoUpWindows()
    {
        if (_remoteFolder.Length <= 3 || _windowsSharedRoots.Contains(_remoteFolder))
        {
            LoadWindowsFolder("");
            return;
        }
        LoadWindowsFolder(Path.GetDirectoryName(_remoteFolder) ?? "");
    }

    private void OpenWindowsPicker()
    {
        _choosingPhoneFolder = false;
        LoadWindowsFolder("", useComputerOnInvalidPath: true);
    }

    private void LoadWindowsFolder(string address, bool useComputerOnInvalidPath = false)
    {
        if (_windowsFilePeer is not { SupportsFiles: true } peer) return;
        try { if (address.Length != 0) address = WindowsFileTree.LocalFolder(address); }
        catch (WindowsFileException error)
        {
            if (!useComputerOnInvalidPath)
            {
                _actions.ShowNotice(WindowsFileText.Error(error.Code));
                return;
            }
            address = "";
        }
        CloseWindowsBrowser();
        _showFileBrowser = true;
        _remoteFolder = address;
        _remoteFiles = _windowsRows;
        _selectedRemoteFiles.Clear();
        _fileScroll.Offset = 0;
        _remoteError = null;
        var browser = new WindowsRemoteBrowser(peer, address);
        _windowsBrowser = browser;
        ReadWindowsPage(browser);
    }

    private void ReadWindowsPage(WindowsRemoteBrowser browser)
    {
        _remoteLoading = true;
        _actions.Invalidate();
        _ = Task.Run(async () =>
        {
            WindowsFilePage? page = null;
            string? error = null;
            try { page = await browser.ReadPageAsync().ConfigureAwait(false); }
            catch (Exception failure) { error = WindowsFileText.Error(WindowsFileException.From(failure)); }
            _actions.Host.TryPost(() =>
            {
                if (!ReferenceEquals(_windowsBrowser, browser)) return;
                _remoteLoading = false;
                if (error != null && _windowsRows.Count > 0)
                {
                    if (_active) _actions.ShowNotice(error);
                }
                else _remoteError = error;
                _windowsMore = page?.More == true;
                if (page != null)
                {
                    if (_remoteFolder.Length == 0)
                    {
                        _windowsSharedRoots.Clear();
                        foreach (var rootEntry in page.Entries)
                            if (rootEntry.Location is { Length: > 0 } loc) _windowsSharedRoots.Add(loc);
                    }
                    foreach (var item in page.Entries.Where(item => !_choosingPhoneFolder || item.Directory)
                        .OrderBy(item => item.Location is { Length: 3 }).ThenBy(item => !item.Directory)
                        .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                        if (_windowsEntries.TryAdd(item.Name, item))
                            _windowsRows.Add(new(item.Name, item.Directory)
                            {
                                Label = item.Location == null ? AndroidFileTransfer.EscapeUnsafeCharacters(item.Name) : item.Name switch
                                {
                                    "Desktop" => L10n.T("WindowsLink.File.Desktop"),
                                    "Downloads" => L10n.T("WindowsLink.File.Downloads"),
                                    _ => AndroidFileTransfer.EscapeUnsafeCharacters(item.Name)
                                },
                                Size = (ulong)item.Length,
                                Modified = item.Modified
                            });
                }
                if (_active) _actions.Invalidate();
            });
        });
    }

    private void CloseWindowsBrowser()
    {
        var browser = _windowsBrowser;
        _windowsBrowser = null;
        if (browser != null) _ = browser.CloseAsync();
        _windowsMore = false;
        _windowsEntries.Clear();
        _windowsRows.Clear();
    }

    private static string FormatWindowsTransferStatus(AndroidFileProgress state)
    {
        string counts = state.Count == 0 ? "" : $" · {state.Completed}/{state.Count}";
        string bytes = state.Count == 0 ? "" :
            $" · {AndroidStorageFile.FormatSize((ulong)state.Bytes)} / {AndroidStorageFile.FormatSize((ulong)state.TotalBytes)}";
        string status = state.Phase switch
        {
            AndroidFilePhase.Waiting => L10n.T("WindowsLink.File.Waiting"),
            AndroidFilePhase.Running => L10n.T(state.Receiving == true ? "WindowsLink.File.Receiving" : "WindowsLink.File.Sending"),
            AndroidFilePhase.Saved => L10n.T("WindowsLink.File.Completed"),
            AndroidFilePhase.Cancelled => L10n.T("Phone.StatusCancelled"),
            _ => Enum.TryParse<WindowsFileError>(state.Text, out var error)
                ? WindowsFileText.Error(error) : WindowsFileText.Error(WindowsFileError.Transfer)
        };
        return status + counts + bytes;
    }

    private void DrawFileProgress(D2dTarget g, UiThemePalette t, UiRect box, AndroidFileProgress state, string status)
    {
        if (state.Phase == AndroidFilePhase.Running || state.Phase == AndroidFilePhase.Saved)
        {
            float progress = state.TotalBytes > 0 ? (float)((double)state.Bytes / state.TotalBytes) :
                state.Count > 0 ? (float)state.Completed / state.Count : 0f;
            g.FillRoundedRect(box, 2f, t.Overlay);
            float width = box.Width * Math.Clamp(progress, 0f, 1f);
            if (width > 0) g.FillRoundedRect(new UiRect(box.X, box.Y, width, box.Height), 2f, t.Accent);
        }
        _hit.DescribeText("phone.fileprogress", box, status);
    }
}

internal static class WindowsFileText
{
    internal static string Error(WindowsFileError code) =>
        L10n.T(code switch
        {
            WindowsFileError.Unsupported => "WindowsLink.File.Unsupported",
            WindowsFileError.Timeout => "WindowsLink.Timeout",
            _ => "WindowsLink.File.Error." + code
        });
}
