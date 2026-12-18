using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Product;

internal static class WindowsFileChecks
{
    private static readonly WindowsFileJson Json = WindowsFileJson.Default;

    private static void CheckProgressAcrossGroups()
    {
        var snapshots = new List<AndroidFileProgress>();
        var progress = new WindowsFileBatch.Progress(true, snapshots.Add);
        progress.Start(new(2, 12));
        progress.Item("one"); progress.Add(5); progress.Completed();
        progress.Item("two"); progress.Add(7); progress.Completed();
        progress.Start(new(1, 8));
        Require(snapshots[^1] is { Count: 3, Completed: 2, TotalBytes: 20, Bytes: 12 },
            "group two retains earlier totals");
        progress.Item("three"); progress.Add(4);
        Require(progress.Failed(new IOException()) is { Phase: AndroidFilePhase.Failed, Count: 3,
            Completed: 2, TotalBytes: 20, Bytes: 16 }, "later failure retains earlier files");
        progress.Add(4); progress.Completed();
        Require(progress.Saved("three") is { Phase: AndroidFilePhase.Saved, Count: 3, Completed: 3,
            TotalBytes: 20, Bytes: 20, Text: "" }, "whole operation result");
    }

    internal static async Task RunAsync(string path)
    {
        CheckProgressAcrossGroups();
        string root = Path.GetFullPath(path);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Use an empty test root.");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "config"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        using var aAudio = new ProductAudio();
        using var bAudio = new ProductAudio();
        string aState = Path.Combine(root, "a");
        await using var a = new WindowsLink(aState, aAudio, new AppConfig());
        await using var b = new WindowsLink(Path.Combine(root, "b"), bAudio, new AppConfig());
        string nonce = Guid.NewGuid().ToString("N")[..8];
        a.Rename("File A " + nonce);
        b.Rename("File B " + nonce);
        await a.SetEnabledAsync(true);
        await b.SetEnabledAsync(true);
        await Task.WhenAll(a.FindAsync(), b.FindAsync());
        await Until(() => a.Nearby.Any(item => item.Name == b.Name) && b.Nearby.Any(item => item.Name == a.Name), token);
        var target = a.Nearby.Single(item => item.Name == b.Name);
        string bid = target.Id, aid = b.Nearby.Single(item => item.Name == a.Name).Id;
        var pair = a.PairAsync(bid);
        await Until(() => a.Pairing is { } first && b.Pairing is { } second && first.Code == second.Code, token);
        a.Pairing!.Decision.SetResult(true);
        b.Pairing!.Decision.SetResult(true);
        await pair.WaitAsync(token);
        await Until(() => a.Connected(bid) != null && b.Connected(aid) != null, token);
        var fromA = a.Connected(bid)!;
        var fromB = b.Connected(aid)!;
        Require(fromA.SupportsFiles && fromB.SupportsFiles, "files negotiated beside control protocol v1");
        Require(a.Files.ReceiveFolder(bid) == ReceiveDirectorySettings.GetDownloadsFolder(requireKnownFolder: true), "actual Downloads Known Folder");
        Require(!a.FileSharingEnabled && !b.FileSharingEnabled, "file sharing is off by default and decoupled from audio sharing");
        string rxA = Make(root, "received-a"), rxB = Make(root, "received-b");
        a.Files.SetReceiveFolder(bid, rxA);
        b.Files.SetReceiveFolder(aid, rxB);

        // When FileSharingEnabled is off, Info must not leak local paths, and Browse/Push/Pull must return Access.
        var disabledInfo = await a.Files.InfoAsync(fromA, token);
        Require(!disabledInfo.FileSharingEnabled && disabledInfo.ReceiveFolder == "", "disabled file sharing hides local receive path");
        await Expect(WindowsFileError.Access, () => Page(fromA, "", token));

        // Legacy remote ChangeReceive (operation ordinal 2) must return Unsupported without disconnecting the session.
        using (var legacyClient = await fromA.OpenFileAsync((WindowsFileOperation)2, rxB, null, token))
        {
            await Expect(WindowsFileError.Unsupported, async () => await legacyClient.Lane.ExpectAckAsync(token));
        }
        Require(a.Connected(bid) == fromA && b.Connected(aid) == fromB, "unsupported legacy ChangeReceive leaves control session intact");

        // Enable file sharing independently on both peers (still zero shared folders -> cannot browse/pull arbitrary paths).
        a.SetFileSharingEnabled(true);
        b.SetFileSharingEnabled(true);
        var info = await a.Files.InfoAsync(fromA, token);
        Require(info.FileSharingEnabled && info.ReceiveFolder == rxB && b.Files.ReceiveFolder(aid) == rxB, "local receive directory change reflected in Info");
        Require((await Page(fromA, "", token)).Entries.Length == 0, "empty shared-folder whitelist exposes nothing at root");
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)!;
        await Expect(WindowsFileError.Access, () => Page(fromB, systemDrive, token));
        await Expect(WindowsFileError.Access, () => Page(fromB, Path.GetDirectoryName(Environment.SystemDirectory)!, token));
        await Expect(WindowsFileError.Access, () => Page(fromA, rxB, token));
        Require(WindowsFileTree.IsPathWithin(@"D:\任意子目录", @"d:\") &&
            WindowsFileTree.IsPathWithin(@"D:\", @"D:\") && !WindowsFileTree.IsPathWithin(@"E:\", @"D:\") &&
            WindowsFileTree.IsPathWithin(@"D:\Share\a", @"D:\Share\") &&
            !WindowsFileTree.IsPathWithin(@"D:\Share2", @"D:\Share\"), "drive and directory boundaries");
        string drive = Path.GetPathRoot(rxB)!;
        b.AddSharedFolder(drive);
        Require((await Page(fromA, "", token)).Entries.Single().Location == drive, "explicit local drive visible");
        _ = await Page(fromA, drive, token);
        _ = await Page(fromA, rxB, token);
        b.RemoveSharedFolder(drive);
        await Expect(WindowsFileError.Access, () => Page(fromA, drive, token));
        await Expect(WindowsFileError.Access, () => Page(fromA, rxB, token));
        Console.WriteLine("PASS local drive whitelist, descendant access, boundary checks and revocation");
        try { b.AddSharedFolder(@"\\server\share"); throw new InvalidOperationException("UNC share was accepted as shared folder."); }
        catch (WindowsFileException error) when (error.Code == WindowsFileError.Path) { }

        string source = Make(root, "source");
        string file = Path.Combine(source, "测试 🚲 #100%.txt");
        byte[] bytes = "SonicRoute 流式传输 √"u8.ToArray();
        await File.WriteAllBytesAsync(file, bytes, token);
        string empty = Path.Combine(source, "空文件.bin");
        File.Create(empty).Dispose();
        string tree = Make(source, "项目");
        string sub = Make(tree, "子目录");
        string blank = Make(sub, "空目录");
        await File.WriteAllBytesAsync(Path.Combine(sub, "a.bin"), bytes, token);
        string tail = sub;
        for (int i = 0; i < 72; i++) tail = Make(tail, "深层目录" + i.ToString("D2"));
        await File.WriteAllBytesAsync(Path.Combine(tail, "深.bin"), bytes, token);
        File.WriteAllText(Path.Combine(rxB, Path.GetFileName(file)), "existing");
        Make(rxB, "项目");
        await Push(a, fromA, [file, empty, tree], token);
        Require(File.ReadAllText(Path.Combine(rxB, Path.GetFileName(file))) == "existing" &&
            File.ReadAllBytes(Path.Combine(rxB, AndroidFileTransfer.NumberedName(Path.GetFileName(file), 1))).SequenceEqual(bytes) &&
            new FileInfo(Path.Combine(rxB, "空文件.bin")).Length == 0 &&
            Directory.Exists(Path.Combine(rxB, "项目 (1)", Path.GetRelativePath(tree, blank))) &&
            File.ReadAllBytes(Path.Combine(rxB, "项目 (1)", Path.GetRelativePath(tree, tail), "深.bin")).SequenceEqual(bytes) &&
            NoStages(rxB), "mixed batch, conflict suffixes, preserved files, deep Unicode tree and empty items");
        string reply = Path.Combine(rxB, "reply.bin");
        await File.WriteAllBytesAsync(reply, bytes, token);
        await Push(b, fromB, [reply], token);
        Require(File.ReadAllBytes(Path.Combine(rxA, "reply.bin")).SequenceEqual(bytes), "reverse single file content");
        Console.WriteLine("PASS pairing alone enables direct receive-directory changes and bidirectional mixed transfers with conflicts");

        string browsed = Make(root, "browse-source");
        b.AddSharedFolder(browsed);
        var sharedRootEntries = (await Page(fromA, "", token)).Entries;
        Require(sharedRootEntries.Length == 1 && sharedRootEntries[0].Name == "browse-source" &&
            sharedRootEntries[0].Location == browsed, "remote root exposes only explicitly authorized shared folders");
        string child = Make(browsed, "传输子目录");
        Make(child, "空目录");
        string pagesFolder = Make(browsed, "page-items");
        string sample = Path.Combine(child, "pull.txt");
        await File.WriteAllBytesAsync(sample, bytes, token);
        for (int i = 0; i < 123; i++) File.WriteAllText(Path.Combine(pagesFolder, $"file-{i:D3}.txt"), i.ToString());
        var list = await Page(fromA, child, token);
        var original = list.Entries.Single(entry => entry.Name == "pull.txt");
        Require(original.Length == bytes.Length && original.Modified > 0, "browsing exposes size and modification time");

        using (var browse = await fromA.OpenFileAsync(WindowsFileOperation.Browse, pagesFolder, null, token))
        {
            var names = new HashSet<string>();
            int pages = 0;
            WindowsFilePage page;
            do
            {
                if (pages++ != 0) await browse.Lane.AckAsync(token);
                page = await browse.Lane.ReadJsonAsync(WindowsLinkMessage.FilePage, Json.WindowsFilePage, token);
                foreach (var record in page.Entries) Require(names.Add(record.Name), "no duplicate directory paging items");
            } while (page.More);
            Require(pages == 4 && names.Count == 123, "paged browsing without omitted entries");
        }
        var roots = (await Page(fromA, browsed, token)).Entries;
        var pageItems = roots.Single(entry => entry.Name == "page-items");
        await Pull(a, fromA, browsed, [pageItems], token);
        var many = Directory.GetFiles(Path.Combine(rxA, "page-items"));
        Require(many.Length == 123 && Enumerable.Range(0, 123).All(i =>
            File.ReadAllText(Path.Combine(rxA, "page-items", $"file-{i:D3}.txt")) == i.ToString()),
            "all 123 small files in a folder match their source content");

        var pick = roots.Single(entry => entry.Name == "传输子目录");
        Directory.SetLastWriteTimeUtc(child, DateTime.UtcNow.AddSeconds(5));
        await Pull(a, fromA, browsed, [pick], token);
        Require(Directory.Exists(Path.Combine(rxA, "传输子目录", "空目录")) &&
            File.ReadAllBytes(Path.Combine(rxA, "传输子目录", "pull.txt")).SequenceEqual(bytes), "downloaded folder bytes and empty directory");
        await File.AppendAllTextAsync(sample, "edited", token);
        Require(a.Files.StartPull(fromA, child, [original], out var modified), "start changed fixture");
        await modified.WaitAsync(token);
        Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Changed" }, "changed file fails stale selection");
        var changed = (await Page(fromA, child, token)).Entries.Single(item => item.Name == "pull.txt");
        File.Delete(sample);
        Require(a.Files.StartPull(fromA, child, [changed], out var missing), "start deleted fixture");
        await missing.WaitAsync(token);
        Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Changed" }, "deleted file fails stale selection");
        Console.WriteLine("PASS authorized whitelist browsing with paged and recursive pull");

        foreach (string bad in new[] { "../source", @"\\server\share\folder", "//server/share", @"\\server\pipe\sample", @"\\server\IPC$",
                     @"\\server\share\..\escape", @"\\?\C:\", @"\\.\PhysicalDrive0", "C:folder",
                     Path.Combine(browsed, "..", "source"), Path.Combine(browsed, "name:stream"),
                     Path.Combine(browsed, "CON.txt"), Path.Combine(browsed, "LPT¹"), Path.Combine(browsed, "trailing.") })
            await Expect(WindowsFileError.Path, () => Page(fromA, bad, token));
        string outside = Make(root, "outside");
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "untouched");
        string linkPath = Path.Combine(browsed, "junction");
        CreateJunction(linkPath, outside);
        Require((await Page(fromA, browsed, token)).Entries.All(entry => entry.Name != "junction"),
            "escaping junction pointing outside shared whitelist is hidden from browse");
        await Expect(WindowsFileError.Access, () => Page(fromA, linkPath, token));
        string innerTarget = Make(browsed, "inner-target");
        File.WriteAllText(Path.Combine(innerTarget, "inside.txt"), "allowed");
        string innerLink = Path.Combine(browsed, "inner-junction");
        CreateJunction(innerLink, innerTarget);
        var junction = (await Page(fromA, browsed, token)).Entries.Single(entry => entry.Name == "inner-junction");
        Require(junction.Directory && (await Page(fromA, innerLink, token)).Entries.Any(entry => entry.Name == "inside.txt"),
            "junction staying inside the authorized shared folder remains navigable");
        await Pull(a, fromA, browsed, [junction], token);
        Require(File.ReadAllText(Path.Combine(rxA, "inner-junction", "inside.txt")) == "allowed", "in-scope junction target files can be pulled");
        string cycle = Make(browsed, "cycle");
        CreateJunction(Path.Combine(cycle, "again"), cycle);
        var cyclePick = (await Page(fromA, browsed, token)).Entries.Single(entry => entry.Name == "cycle");
        Require(a.Files.StartPull(fromA, browsed, [cyclePick], out var loop), "start cycle fixture");
        await loop.WaitAsync(token);
        Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Path" } &&
            !Directory.Exists(Path.Combine(rxA, "cycle")), "recursive link cycles fail before creating destination entries");
        string junctionInReceive = Path.Combine(rxB, "junction");
        CreateJunction(junctionInReceive, outside);
        string legitimate = Make(source, "junction");
        File.WriteAllText(Path.Combine(legitimate, "outside.txt"), "copy");
        await Push(a, fromA, [legitimate], token);
        Require(File.ReadAllText(Path.Combine(outside, "outside.txt")) == "untouched" &&
            File.ReadAllText(Path.Combine(rxB, "junction (1)", "outside.txt")) == "copy", "destination junction not traversed or replaced");

        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(a.Files.StartPush(fromA, [file], out var locked), "start locked fixture");
            await locked.WaitAsync(token);
            Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Locked" }, "locked source reports an explicit error");
        }
        var folderInfo = new DirectoryInfo(rxB);
        var deny = folderInfo.GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(user.User!, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny);
        deny.AddAccessRule(rule);
        folderInfo.SetAccessControl(deny);
        try
        {
            Require(a.Files.StartPush(fromA, [file], out var access), "start access fixture");
            await access.WaitAsync(token);
            Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Access" }, "read-only destination returns an ACL error");
        }
        finally
        {
            deny.RemoveAccessRuleSpecific(rule);
            folderInfo.SetAccessControl(deny);
        }
        var fileOnly = new FileSystemAccessRule(user.User!, FileSystemRights.CreateDirectories, AccessControlType.Deny);
        deny.AddAccessRule(fileOnly);
        folderInfo.SetAccessControl(deny);
        try
        {
            b.Files.SetReceiveFolder(aid, rxB);
            var singleFile = Path.Combine(source, "file-only-drop.bin");
            File.WriteAllBytes(singleFile, bytes);
            await Push(a, fromA, [singleFile], token);
            Require(File.ReadAllBytes(Path.Combine(rxB, Path.GetFileName(singleFile))).SequenceEqual(bytes),
                "Windows may allow adding files even when it denies adding directories");
            Require(a.Files.StartPush(fromA, [tree], out var cannotMakeDirectory), "start directory write under file-only ACL");
            await cannotMakeDirectory.WaitAsync(token);
            Require(a.Files.Transfers.Get(bid) is { Phase: AndroidFilePhase.Failed, Text: "Access" },
                "directory creation obeys the Windows ACL independently of file creation");
        }
        finally
        {
            deny.RemoveAccessRuleSpecific(fileOnly);
            folderInfo.SetAccessControl(deny);
        }
        string deniedRead = Make(browsed, "cannot-list");
        var readInfo = new DirectoryInfo(deniedRead);
        var readAcl = readInfo.GetAccessControl();
        var readRule = new FileSystemAccessRule(user.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        readAcl.AddAccessRule(readRule);
        readInfo.SetAccessControl(readAcl);
        try { await Expect(WindowsFileError.Access, () => Page(fromA, deniedRead, token)); }
        finally
        {
            readAcl.RemoveAccessRuleSpecific(readRule);
            readInfo.SetAccessControl(readAcl);
        }

        string listOnly = Make(browsed, "list-without-read-attributes");
        string hiddenFolder = Make(listOnly, "hidden-folder");
        File.SetAttributes(hiddenFolder, FileAttributes.Directory | FileAttributes.Hidden);
        string hiddenFile = Path.Combine(listOnly, "hidden-system.txt");
        File.WriteAllBytes(hiddenFile, bytes);
        File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);
        string vanished = Make(root, "vanished-target");
        CreateJunction(Path.Combine(listOnly, "broken-link"), vanished);
        Directory.Delete(vanished);
        var listInfo = new DirectoryInfo(listOnly);
        var listAcl = listInfo.GetAccessControl();
        var attributesRule = new FileSystemAccessRule(user.User!, FileSystemRights.ReadAttributes, AccessControlType.Deny);
        listAcl.AddAccessRule(attributesRule);
        listInfo.SetAccessControl(listAcl);
        try
        {
            var entries = Directory.EnumerateFileSystemEntries(listOnly, "*",
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToArray();
            Require(entries.Contains(hiddenFile) && entries.Contains(hiddenFolder), "the current token can enumerate the fixture without directory ReadAttributes");
            Console.WriteLine("PASS System.IO can enumerate a real Windows directory without directory ReadAttributes");
            var remoteEntries = (await Page(fromA, listOnly, token)).Entries;
            Require(remoteEntries.Any(entry => entry.Name == "hidden-system.txt" && !entry.Directory) &&
                remoteEntries.Any(entry => entry.Name == "hidden-folder" && entry.Directory) &&
                remoteEntries.All(entry => entry.Name != "broken-link"),
                "remote browsing includes hidden and system entries using the same list permission");
            await Pull(a, fromA, listOnly, [remoteEntries.Single(entry => entry.Name == "hidden-system.txt")], token);
            Require(File.ReadAllBytes(Path.Combine(rxA, "hidden-system.txt")).SequenceEqual(bytes), "listed hidden file is transferable");
        }
        finally
        {
            listAcl.RemoveAccessRuleSpecific(attributesRule);
            listInfo.SetAccessControl(listAcl);
        }
        string largeDirectory = Make(browsed, "over-previous-directory-limit");
        const int largeDirectoryCount = 20_005;
        for (int i = 0; i < largeDirectoryCount; i++)
            File.Create(Path.Combine(largeDirectory, $"item-{i:D5}.txt")).Dispose();
        var paged = new WindowsRemoteBrowser(fromA, largeDirectory);
        var allNames = new HashSet<string>(StringComparer.Ordinal);
        var multiple = new List<WindowsFileEntry>();
        try
        {
            WindowsFilePage page;
            do
            {
                page = await paged.ReadPageAsync().WaitAsync(token);
                foreach (var item in page.Entries)
                {
                    Require(allNames.Add(item.Name), "large directory pagination does not repeat entries");
                    if (multiple.Count < 145) multiple.Add(item);
                }
            } while (page.More);
        }
        finally { await paged.CloseAsync(); }
        Require(allNames.Count == largeDirectoryCount, "directory larger than the previous 20,000-entry limit enumerates fully");
        await Pull(a, fromA, largeDirectory, multiple.ToArray(), token);
        Require(multiple.All(item => File.Exists(Path.Combine(rxA, item.Name))), "more than 128 individually selected entries can be downloaded");
        string simultaneousA = Path.Combine(source, "parallel-a.txt"), simultaneousB = Path.Combine(outside, "parallel-b.txt");
        File.WriteAllBytes(simultaneousA, bytes);
        File.WriteAllBytes(simultaneousB, bytes);
        bool submitA = a.Files.StartPush(fromA, [simultaneousA], out var simultaneousSendA);
        bool submitB = b.Files.StartPush(fromB, [simultaneousB], out var simultaneousSendB);
        Require(submitA && submitB, "both simultaneous transfers start");
        await Task.WhenAll(simultaneousSendA, simultaneousSendB).WaitAsync(token);
        Require(File.ReadAllBytes(Path.Combine(rxB, "parallel-a.txt")).SequenceEqual(bytes) &&
            File.ReadAllBytes(Path.Combine(rxA, "parallel-b.txt")).SequenceEqual(bytes), "both ends send and receive simultaneously");
        Console.WriteLine("PASS hidden and system files, a broken junction, absolute UNC syntax, 20,005 paged entries, 145 selections and simultaneous transfers");
        using (var tooLarge = await fromA.OpenFileAsync(WindowsFileOperation.Push, null, null, token))
        {
            await tooLarge.Lane.ExpectAckAsync(token);
            await tooLarge.Lane.WriteJsonAsync(WindowsLinkMessage.FilePlan, new WindowsFilePlan(1, long.MaxValue), Json.WindowsFilePlan, token);
            await Expect(WindowsFileError.Space, async () => await tooLarge.Lane.ExpectAckAsync(token));
        }
        await Until(() => !Active(b, aid), token);
        foreach (string malicious in new[] { "../evil", @"C:\evil", "evil:ads", "NUL", "folder/evil", "empty", "digest" })
        {
            using var client = await fromA.OpenFileAsync(WindowsFileOperation.Push, null, null, token);
            var lane = client.Lane;
            await lane.ExpectAckAsync(token);
            await lane.WriteJsonAsync(WindowsLinkMessage.FilePlan, new WindowsFilePlan(1, 1), Json.WindowsFilePlan, token);
            await lane.ExpectAckAsync(token);
            await lane.WriteJsonAsync(WindowsLinkMessage.FileItem, new WindowsFileItem(malicious, false, 1), Json.WindowsFileItem, token);
            var error = malicious.Contains('/') && malicious != "../evil" ? WindowsFileError.Invalid : WindowsFileError.Path;
            if (malicious is "empty" or "digest")
            {
                error = WindowsFileError.Invalid;
                await lane.WriteAsync(WindowsLinkMessage.FileChunk, malicious == "empty" ? new byte[] { 1, 2 } : new byte[] { 1 }, token);
                if (malicious == "digest") await lane.WriteAsync(WindowsLinkMessage.FileDigest, new byte[32], token);
            }
            await Expect(error, async () => _ = await lane.ReadAsync(WindowsLinkMessage.FileSaved, token));
            await Until(() => !Active(b, aid), token);
            Require(NoStages(rxB), "temporary file removed after invalid data");
        }
        Require(!File.Exists(Path.Combine(rxB, "digest")) && !File.Exists(Path.Combine(root, "evil")), "no partial or escaped file");
        Console.WriteLine("PASS Win32 path guards, real junction, file lock, Windows ACL, simulated disk exhaustion and wire integrity checks");

        using (var writing = await BeginPartial(fromA, b, aid, rxB, token))
        {
            var elapsed = Stopwatch.StartNew();
            await fromA.SendFileCancellationAsync(writing.Lane.Id);
            await Until(() => !Active(b, aid) && NoStages(rxB), token);
            Console.WriteLine($"METRIC control cancel and staged-file cleanup ms={elapsed.Elapsed.TotalMilliseconds:F1}");
            Require(b.Files.Transfers.Get(aid)?.Phase == AndroidFilePhase.Cancelled, "control cancel reaches separate file lane");
        }
        using (var writing = await BeginPartial(fromA, b, aid, rxB, token)) { } // Close just the file socket.
        await Until(() => !Active(b, aid) && NoStages(rxB), token);
        Require(fromA.SupportsFiles && !File.Exists(Path.Combine(rxB, "unfinished.bin")), "file socket loss leaves control and final path intact");

        Guid retired = fromB.FileSession;
        using (var writing = await BeginPartial(fromA, b, aid, rxB, token))
        {
            await a.DisconnectAsync(bid);
            await Until(() => b.Connected(aid) == null && !Active(b, aid) && NoStages(rxB), token);
        }
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        Require(a.Connected(bid) == null && b.Connected(aid) == null && a.FindTrust(bid)?.Paused == true,
            "manual disconnect is respected by automatic recovery");
        await a.ConnectAsync(bid);
        await Until(() => a.Connected(bid)?.SupportsFiles == true && b.Connected(aid)?.SupportsFiles == true, token);
        fromA = a.Connected(bid)!;
        fromB = b.Connected(aid)!;
        Require(b.Files.ReceiveFolder(aid) == rxB, "configuration is tied to TLS identity across sessions");

        using (var writing = await BeginPartial(fromA, b, aid, rxB, token))
        {
            await b.SetEnabledAsync(false);
            await Until(() => a.Connected(bid) == null && NoStages(rxB), token);
        }
        await b.SetEnabledAsync(true);
        await Until(() => a.Connected(bid)?.SupportsFiles == true && b.Connected(aid)?.SupportsFiles == true, token);
        fromA = a.Connected(bid)!;
        fromB = b.Connected(aid)!;
        var newTarget = a.Devices.Single().Id;
        Require(newTarget == bid && fromB.FileSession != retired, "new control generation");
        Console.WriteLine("PASS turning Windows Link back on reconnects a remembered peer automatically without a discovery or connection action");
        // Use the open session's actual current discovery endpoint, including a changed listen port.
        var endpoint = fromA.FileEndpoint!;
        await AuthenticateRaw(aState, bid, endpoint, new WindowsFileRequest(retired, 1000, WindowsFileOperation.Info), false, token);
        // Leave the normal client's next sequence numbers inside the replay window.
        var replay = new WindowsFileRequest(fromB.FileSession, 48, WindowsFileOperation.Info);
        await AuthenticateRaw(aState, bid, endpoint, replay, true, token);
        await AuthenticateRaw(aState, bid, endpoint, replay, false, token);
        using (var paging = await fromA.OpenFileAsync(WindowsFileOperation.Browse, pagesFolder, null, token))
        using (var writing = await BeginPartial(fromA, b, aid, rxB, token))
        {
            var first = await paging.Lane.ReadJsonAsync(WindowsLinkMessage.FilePage, Json.WindowsFilePage, token);
            Require(first.More, "browser has an open directory cursor");
            var revoke = b.ForgetAsync(aid);
            Require(!fromB.SupportsFiles && b.FindTrust(aid) == null, "local file authorization closes when unpair starts");
            await ExpectClosure(async () =>
            {
                await paging.Lane.AckAsync(token);
                _ = await paging.Lane.ReadAsync(WindowsLinkMessage.FilePage, token);
            });
            await revoke;
            await Until(() => a.FindTrust(bid) == null && !Active(b, aid) && NoStages(rxB), token);
        }
        Require(a.FindTrust(bid) == null && b.FindTrust(aid) == null && NoStages(rxB), "unpair removes trust and staged file");
        await AuthenticateRaw(aState, bid, endpoint, new WindowsFileRequest(fromB.FileSession, 1001, WindowsFileOperation.Info), false, token);
        Span<byte> frame = stackalloc byte[WindowsLinkProtocol.HeaderSize];
        frame[0] = (byte)WindowsLinkMessage.FileChunk;
        Guid.NewGuid().TryWriteBytes(frame[1..]);
        BinaryPrimitives.WriteInt32LittleEndian(frame[17..], WindowsFileLane.ChunkSize + 1);
        try { _ = WindowsLinkProtocol.Header(frame); throw new InvalidOperationException("Oversized chunk accepted"); }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS active revocation, control cancellation, data/control disconnects, feature stop, session rollover, replay and unpair");
        await CheckOptionalHelloAsync(b, aState, aid, a.Name, bid, endpoint, listOnly, token);
    }

    private static async Task CheckOptionalHelloAsync(WindowsLink host, string profile, string clientId, string clientName,
        string serverId, IPEndPoint server, string folder, CancellationToken token)
    {
        host.SavePeer(clientId, clientName, pairing: true);
        using var identity = new SrapIdentity(profile, windowsPeer: true);
        using var socket = new TcpClient();
        await socket.ConnectAsync(server, token);
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) => WindowsLinkProtocol.CertificateId(cert) == serverId);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "SonicRoute Windows Link", ClientCertificates = new X509CertificateCollection { identity.Certificate },
            LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
            EnabledSslProtocols = SslProtocols.Tls12
        }, token);
        Require(tls.SslProtocol == SslProtocols.Tls12 && tls.IsMutuallyAuthenticated, "Windows 10 Schannel protocol subset");
        var reader = new WindowsLinkReader();
        var hello = await reader.ReadAsync(tls, token);
        Require(hello.Kind == WindowsLinkMessage.Hello, "server advertises its currently accepted file session");
        var offer = System.Text.Json.JsonSerializer.Deserialize(hello.Data.Span, WindowsLinkJson.Default.WindowsLinkHello)!;
        var reply = new WindowsLinkHello(77, 1 << 21, clientName, Trusted: true, Pair: false, [], FileVersion: 99);
        string replyJson = System.Text.Json.JsonSerializer.Serialize(reply, WindowsLinkJson.Default.WindowsLinkHello);
        byte[] replyWithOptionalField = System.Text.Encoding.UTF8.GetBytes(replyJson[..^1] + ",\"FutureFlag\":true}");
        await WindowsLinkProtocol.WriteAsync(tls, WindowsLinkMessage.Hello, Guid.Empty, replyWithOptionalField, token);
        var ready = await reader.ReadAsync(tls, token);
        Require(ready.Kind == WindowsLinkMessage.Ready, "paired identity works with different version and without PCM/file listener claims");
        await WindowsLinkProtocol.WriteAsync(tls, WindowsLinkMessage.Ready, Guid.Empty, default, token);
        await Until(() => host.Connected(clientId) is { SupportsFiles: false }, token);
        await WindowsLinkProtocol.WriteAsync(tls, (WindowsLinkMessage)200, Guid.NewGuid(), new byte[] { 42 }, token);
        Guid watch = Guid.NewGuid();
        await WindowsLinkProtocol.WriteAsync(tls, WindowsLinkMessage.Watch, watch, new byte[] { 1 }, token);
        var catalog = await reader.ReadAsync(tls, token);
        Require(catalog.Kind == WindowsLinkMessage.Catalog && catalog.Id == watch, "unknown optional frame leaves known catalog working");
        await AuthenticateRaw(profile, serverId, server,
            new WindowsFileRequest(offer.FileSession, 1, WindowsFileOperation.Browse, folder), true, token, SslProtocols.Tls12);
        Console.WriteLine("PASS TLS 1.2 peer with different versions, unknown optional data and no inbound file declaration can authenticate, watch audio and browse");
    }

    internal static async Task MeasureAsync(string root, WindowsLink sender, WindowsLinkPeer peer,
        WindowsLink receiver, string senderId, AndroidPcmSource audio)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        string target = Make(root, "parallel-files");
        receiver.SetFileSharingEnabled(true);
        receiver.Files.SetReceiveFolder(senderId, target);
        using var self = Process.GetCurrentProcess();
        byte[] data = new byte[128 * 1024];
        new Random(92117).NextBytes(data);
        long Baseline() { self.Refresh(); return self.PrivateMemorySize64; }

        var idle = await SampleAsync(Task.Delay(600, token));
        Console.WriteLine($"METRIC files idle consumed={idle.Consumed} maxAudioGapMs={idle.Gap:F1} " +
            $"bufferMs={idle.Buffer:F1} targetMs={idle.Target:F1} underrun={idle.Underruns} dropped={idle.Drops}");
        foreach (var mib in new[] { 16, 192, 192 })
        {
            string name = $"parallel-{mib}-{Guid.NewGuid():N}.bin";
            string file = Path.Combine(root, name);
            await using (var output = File.Create(file))
                for (int i = 0; i < mib * 1024 * 1024 / data.Length; i++) await output.WriteAsync(data, token);
            long baseline = Baseline();
            var elapsed = Stopwatch.StartNew();
            Require(sender.Files.StartPush(peer, [file], out var completion), "parallel push accepted");
            var during = await SampleAsync(completion);
            await completion.WaitAsync(token);
            elapsed.Stop();
            await Until(() => !Active(receiver, senderId), token);
            long after = Baseline();
            Require(sender.Files.Transfers.Get(peer.Id)?.Phase == AndroidFilePhase.Saved &&
                receiver.Files.Transfers.Get(senderId)?.Phase == AndroidFilePhase.Saved &&
                NoStages(target), "parallel push completes and releases staging");
            await using (var input = File.OpenRead(file))
            await using (var output = File.OpenRead(Path.Combine(target, name)))
            {
                byte[] sourceHash = await SHA256.HashDataAsync(input, token);
                byte[] destinationHash = await SHA256.HashDataAsync(output, token);
                Require(sourceHash.SequenceEqual(destinationHash), "large file SHA256");
            }
            if (mib > 16)
            {
                Require(during.Consumed > 0 && during.Signal > 0, "non-silent PCM rendered during large file transfer");
                Require(during.Gap < 350 && during.Buffer <= 500 && during.Memory - baseline < 96L * 1024 * 1024,
                    "bounded audio gap and memory during large file transfer");
            }
            Console.WriteLine($"METRIC files sizeMiB={mib} timeMs={elapsed.Elapsed.TotalMilliseconds:F1} MiBs={mib / elapsed.Elapsed.TotalSeconds:F1} " +
                $"privateBaseline={baseline} privatePeak={during.Memory} privateAfter={after} consumed={during.Consumed} " +
                $"signal={during.Signal} maxAudioGapMs={during.Gap:F1} bufferMs={during.Buffer:F1} targetMs={during.Target:F1} " +
                $"underrun={during.Underruns} dropped={during.Drops}");
        }
        Console.WriteLine("PASS repeated streaming SHA256 and real PCM rendering concurrent with bulk transfer");

        async Task<(long Memory, long Consumed, long Signal, long Underruns, long Drops, double Gap, double Buffer, double Target)> SampleAsync(Task stop)
        {
            long initial = audio.SamplesConsumed, last = initial, signal = audio.NonSilentSamplesWritten;
            long underflow = audio.UnderflowSamples, dropped = audio.DroppedSamples;
            long memory = Baseline();
            double gap = 0, buffer = 0, target = audio.TargetBufferMs;
            var lastRender = Stopwatch.StartNew();
            do
            {
                await Task.WhenAny(Task.Delay(15, token), stop);
                token.ThrowIfCancellationRequested();
                long next = audio.SamplesConsumed;
                gap = Math.Max(gap, lastRender.Elapsed.TotalMilliseconds);
                if (next != last) { last = next; lastRender.Restart(); }
                buffer = Math.Max(buffer, audio.BufferedDurationMs);
                target = Math.Max(target, audio.TargetBufferMs);
                memory = Math.Max(memory, Baseline());
            } while (!stop.IsCompleted);
            return (memory, last - initial, audio.NonSilentSamplesWritten - signal, audio.UnderflowSamples - underflow,
                audio.DroppedSamples - dropped, gap, buffer, target);
        }
    }

    private static async Task AuthenticateRaw(string profile, string expectedId, IPEndPoint endpoint,
        WindowsFileRequest request, bool allowed, CancellationToken token, SslProtocols protocols = SslProtocols.Tls12 | SslProtocols.Tls13)
    {
        using var identity = new SrapIdentity(profile, windowsPeer: true);
        using var socket = new TcpClient();
        await socket.ConnectAsync(endpoint, token);
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) => WindowsLinkProtocol.CertificateId(cert) == expectedId);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "SonicRoute Windows Link", ClientCertificates = new X509CertificateCollection { identity.Certificate },
            LocalCertificateSelectionCallback = (_, _, _, _, _) => identity.Certificate,
            EnabledSslProtocols = protocols, ApplicationProtocols = [WindowsFileLane.Protocol]
        }, token);
        using var lane = new WindowsFileLane(tls, token, Guid.NewGuid());
        await lane.WriteJsonAsync(WindowsLinkMessage.FileRequest, request, Json.WindowsFileRequest, token);
        if (allowed && request.Operation == WindowsFileOperation.Browse)
        {
            var page = await lane.ReadJsonAsync(WindowsLinkMessage.FilePage, Json.WindowsFilePage, token);
            Require(page.Entries.Length > 0, "authenticated TLS file listing contains data");
        }
        else if (allowed) _ = await lane.ReadJsonAsync(WindowsLinkMessage.FileInfo, Json.WindowsFileInfo, token);
        else await Expect(WindowsFileError.Disconnected, async () => _ = await lane.ReadAsync(WindowsLinkMessage.FileInfo, token));
    }

    private static async Task<WindowsLinkPeer.FileClient> BeginPartial(WindowsLinkPeer peer, WindowsLink receiver, string id,
        string folder, CancellationToken token)
    {
        var client = await peer.OpenFileAsync(WindowsFileOperation.Push, null, null, token);
        try
        {
            await client.Lane.ExpectAckAsync(token);
            await client.Lane.WriteJsonAsync(WindowsLinkMessage.FilePlan, new WindowsFilePlan(1, 8192), Json.WindowsFilePlan, token);
            await client.Lane.ExpectAckAsync(token);
            await client.Lane.WriteJsonAsync(WindowsLinkMessage.FileItem, new WindowsFileItem("unfinished.bin", false, 8192), Json.WindowsFileItem, token);
            await client.Lane.WriteAsync(WindowsLinkMessage.FileChunk, new byte[4096], token);
            await Until(() => Active(receiver, id) && !NoStages(folder), token);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static void CreateJunction(string path, string target)
    {
        var command = new ProcessStartInfo("cmd.exe", $"/d /c mklink /j \"{path}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var process = Process.Start(command)!;
        process.WaitForExit();
        Require(process.ExitCode == 0 && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "junction fixture: " + process.StandardOutput.ReadToEnd());
    }

    private static bool NoStages(string path) => !Directory.EnumerateFiles(path, ".sonicroute-*.part", SearchOption.TopDirectoryOnly).Any();
    private static bool Active(WindowsLink link, string id) => link.Files.Transfers.Get(id)?.Phase is AndroidFilePhase.Waiting or AndroidFilePhase.Running;

    private static async Task<WindowsFilePage> Page(WindowsLinkPeer peer, string folder, CancellationToken token)
    {
        var browser = new WindowsRemoteBrowser(peer, folder);
        try { return await browser.ReadPageAsync().WaitAsync(token); }
        finally { await browser.CloseAsync(); }
    }

    private static async Task Push(WindowsLink link, WindowsLinkPeer peer, string[] paths, CancellationToken token)
    {
        Require(link.Files.StartPush(peer, paths, out var task), "push accepted");
        await task.WaitAsync(token);
        var state = link.Files.Transfers.Get(peer.Id);
        Require(state?.Phase == AndroidFilePhase.Saved, "push result: " + state);
    }

    private static async Task Pull(WindowsLink link, WindowsLinkPeer peer, string folder, WindowsFileEntry[] items, CancellationToken token)
    {
        Require(link.Files.StartPull(peer, folder, items, out var task), "pull accepted");
        await task.WaitAsync(token);
        var state = link.Files.Transfers.Get(peer.Id);
        Require(state?.Phase == AndroidFilePhase.Saved, "pull result: " + state);
    }

    private static async Task Expect(WindowsFileError code, Func<Task> action)
    {
        try { await action(); throw new InvalidOperationException("Expected error " + code); }
        catch (WindowsFileException error) when (error.Code == code) { }
    }

    private static async Task ExpectClosure(Func<Task> action)
    {
        try { await action(); throw new InvalidOperationException("Expected file connection closure"); }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
    }

    private static async Task Until(Func<bool> condition, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(condition.Method.Name);
            await Task.Delay(25, token);
        }
    }

    private static string Make(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
