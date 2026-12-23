using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SonicRoute.AndroidAudio;

namespace SonicRoute.Native.Product;

// Windows resolves user-selected folders under the current process token. Incoming data uses
// relative handles and never follows links inside the directory tree made by the receiver.
internal static unsafe class WindowsFileTree
{
    internal const int MaxFolderPath = 32_760;
    private const uint Sync = 0x00100000, ReadAttributes = 0x80, Traverse = Sync | 0x20, List = Sync | 1, AddFile = Sync | 2;
    private const uint Open = 1, Create = 2, OpenReparsePoint = 0x00200000, Synchronous = 0x20;
    private const uint DirectoryFile = 1, RegularFile = 0x40;
    private const uint DirectoryAttribute = 0x10, ReparseAttribute = 0x400, DeviceAttribute = 0x40;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const int NameCollision = 183;

    internal static string LocalFolder(string? path)
    {
        if (path is not { Length: >= 3 and <= MaxFolderPath })
            throw new WindowsFileException(WindowsFileError.Path);
        string normal = Path.TrimEndingDirectorySeparator(path.Replace('/', '\\'));
        if (normal.StartsWith(@"\\", StringComparison.Ordinal))
            throw new WindowsFileException(WindowsFileError.Path);
        if (normal.Length < 3 || !char.IsAsciiLetter(normal[0]) || normal[1] != ':' || normal[2] != '\\')
            throw new WindowsFileException(WindowsFileError.Path);
        if (normal.Length > 3)
            foreach (string name in normal[3..].Split('\\')) RequireName(name);
        return char.ToUpperInvariant(normal[0]) + normal[1..];
    }

    internal static string SharedFolder(string? path)
    {
        string clean = LocalFolder(path);
        if (!LocalDrive(clean[..3])) throw new WindowsFileException(WindowsFileError.Access);
        return clean;
    }

    internal static bool LocalDrive(string root) => new DriveInfo(root).DriveType is
        DriveType.Fixed or DriveType.Removable or DriveType.Ram or DriveType.CDRom;

    // A share must not silently change to a junction after local approval.
    internal static string VerifyShare(SafeFileHandle handle, string path)
    {
        string final = FinalDiskPath(handle);
        if (!final.Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new WindowsFileException(WindowsFileError.Access);
        return final;
    }

    internal static bool IsPathWithin(string candidate, string root)
    {
        string normCandidate = Path.TrimEndingDirectorySeparator(candidate);
        string normRoot = Path.TrimEndingDirectorySeparator(root);
        if (normCandidate.Equals(normRoot, StringComparison.OrdinalIgnoreCase)) return true;
        return normCandidate.Length > normRoot.Length &&
            (normRoot.EndsWith('\\') || normCandidate[normRoot.Length] == '\\') &&
            normCandidate.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);
    }

    internal static string FinalDiskPath(SafeFileHandle handle)
    {
        var buffer = new char[MaxFolderPath + 32];
        int length;
        fixed (char* output = buffer) length = GetFinalPathNameByHandle(handle, output, buffer.Length, 0);
        if (length is <= 0 || length >= buffer.Length)
            throw new WindowsFileException(WindowsFileError.Path, inner: Error(Marshal.GetLastPInvokeError()));
        string raw = new(buffer, 0, length);
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith(@"\\UNC\", StringComparison.OrdinalIgnoreCase))
            throw new WindowsFileException(WindowsFileError.Access);
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal)) raw = raw[4..];
        if (raw.Length < 3 || !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || raw[2] != '\\')
            throw new WindowsFileException(WindowsFileError.Access);
        return Path.TrimEndingDirectorySeparator(char.ToUpperInvariant(raw[0]) + raw[1..]);
    }

    internal static void RequireName(string? name)
    {
        if (name == null || !IsName(name)) throw new WindowsFileException(WindowsFileError.Path);
    }

    private static bool IsName(string name)
    {
        if (!AndroidFileTransfer.IsSafeTransferName(name, windowsDisplayCharacters: true)) return false;
        for (int i = 0; i < name.Length; i++)
        {
            if (!char.IsSurrogate(name[i])) continue;
            if (!char.IsHighSurrogate(name[i]) || i + 1 == name.Length || !char.IsLowSurrogate(name[++i])) return false;
        }
        return true;
    }

    internal static string[] Parts(string? address)
    {
        if (address == "") return [];
        if (address is not { Length: > 0 and <= MaxFolderPath }) throw new WindowsFileException(WindowsFileError.Path);
        var parts = address.Split('/');
        foreach (var name in parts) RequireName(name);
        return parts;
    }

    internal static Folder OpenRoot(string? path, bool write = false, bool readIdentity = false, string? allowedRootFinalPath = null)
    {
        path = LocalFolder(path);
        uint access = write ? AddFile : List;
        if (readIdentity) access |= ReadAttributes;
        var root = OpenEntry(null, DevicePath(path, @"\??\"), access,
            ShareRead | ShareWrite, Open, Synchronous | DirectoryFile, followLinks: true);
        try
        {
            RequireDisk(root);
            if (allowedRootFinalPath != null && !IsPathWithin(FinalDiskPath(root), allowedRootFinalPath))
                throw new WindowsFileException(WindowsFileError.Access);
            return new Folder(path, [root], allowedRootFinalPath);
        }
        catch { root.Dispose(); throw; }
    }

    internal sealed class Folder(string path, List<SafeFileHandle> handles, string? allowedRootFinalPath = null) : IDisposable
    {
        internal string Path { get; } = path;
        internal string? AllowedRootFinalPath { get; } = allowedRootFinalPath;
        private readonly List<SafeFileHandle> _handles = handles;
        internal SafeFileHandle Handle => _handles[^1];

        internal (uint Volume, long Id) Identity
        {
            get
            {
                var value = ReadInfo(Handle);
                return (value.Volume, Join(value.IndexHigh, value.IndexLow));
            }
        }

        internal WindowsFileEntry AsDirectory(string name) => Entry(name, ReadInfo(Handle));

        internal string TraversalIdentity()
        {
            try
            {
                var identity = Identity;
                if (identity.Id != 0) return $"{identity.Volume:X8}:{identity.Id:X16}";
            }
            catch (Win32Exception error) when (error.NativeErrorCode is 1 or 5 or 50 or 87)
            {
                WindowsFileDiagnostics.Record("DirectoryIdentity", error, Path);
            }
            var buffer = new char[MaxFolderPath + 32];
            int length;
            fixed (char* output = buffer) length = GetFinalPathNameByHandle(Handle, output, buffer.Length, 10);
            if (length is > 0 && length < buffer.Length) return new string(buffer, 0, length);
            throw new WindowsFileException(WindowsFileError.Path, inner: Error(Marshal.GetLastPInvokeError()));
        }

        internal Folder Descend(string relative, bool write = false)
        {
            string[] names = Parts(relative);
            var next = new Folder(System.IO.Path.Combine(Path, relative.Replace('/', '\\')), [], AllowedRootFinalPath);
            try
            {
                for (int i = 0; i < names.Length; i++)
                {
                    var parent = i == 0 ? Handle : next.Handle;
                    uint access = (i < names.Length - 1 ? Traverse : write ? AddFile : List) | ReadAttributes;
                    var child = OpenEntry(parent, names[i], access,
                        ShareRead | ShareWrite, Open, Synchronous | DirectoryFile, followLinks: !write);
                    try
                    {
                        RequireDisk(child);
                        if (write && (ReadInfo(child).Attributes & ReparseAttribute) != 0)
                            throw new WindowsFileException(WindowsFileError.Path);
                        if (!write && AllowedRootFinalPath != null && !IsPathWithin(FinalDiskPath(child), AllowedRootFinalPath))
                            throw new WindowsFileException(WindowsFileError.Access);
                        next._handles.Add(child);
                    }
                    catch { child.Dispose(); throw; }
                }
                return next;
            }
            catch (Exception error) { next.Dispose(); WindowsFileDiagnostics.Path(error, next.Path); throw; }
        }

        internal WindowsFileEntry Stat(string name)
        {
            try
            {
                using var child = OpenEntry(Handle, name, Sync | ReadAttributes, ShareRead | ShareWrite | ShareDelete,
                    Open, Synchronous, followLinks: true);
                if (AllowedRootFinalPath != null && !IsPathWithin(FinalDiskPath(child), AllowedRootFinalPath))
                    throw new WindowsFileException(WindowsFileError.Access);
                return Entry(name, ReadInfo(child));
            }
            catch (Exception error) { WindowsFileDiagnostics.Path(error, System.IO.Path.Combine(Path, name)); throw; }
        }

        internal FileStream ReadFile(WindowsFileEntry expected)
        {
            try
            {
                var file = OpenEntry(Handle, expected.Name, 0x80100000, ShareRead, Open, RegularFile, followLinks: true);
                try
                {
                    if (AllowedRootFinalPath != null && !IsPathWithin(FinalDiskPath(file), AllowedRootFinalPath))
                        throw new WindowsFileException(WindowsFileError.Access);
                    if (Entry(expected.Name, ReadInfo(file)) != expected)
                        throw new WindowsFileException(WindowsFileError.Changed);
                    return new FileStream(file, FileAccess.Read, 1, isAsync: true);
                }
                catch { file.Dispose(); throw; }
            }
            catch (Exception error) { WindowsFileDiagnostics.Path(error, System.IO.Path.Combine(Path, expected.Name)); throw; }
        }

        internal void RequireSpace(long bytes)
        {
            if (!GetDiskFreeSpaceEx(DevicePath(System.IO.Path.EndsInDirectorySeparator(Path) ? Path : Path + "\\", @"\\?\"),
                out ulong available, out _, out _))
                throw Error(Marshal.GetLastPInvokeError());
            if ((ulong)bytes > available) throw new WindowsFileException(WindowsFileError.Space);
        }

        internal string CreateDirectory(string name, CancellationToken token)
        {
            for (int attempt = 0; attempt < 1000; attempt++)
            {
                token.ThrowIfCancellationRequested();
                string candidate = AndroidFileTransfer.NumberedName(name, attempt);
                try
                {
                    using var created = OpenEntry(Handle, candidate, Traverse, ShareRead | ShareWrite, Create,
                        Synchronous | DirectoryFile);
                    return candidate;
                }
                catch (Win32Exception error) when (error.NativeErrorCode == NameCollision) { }
            }
            throw new WindowsFileException(WindowsFileError.Limit);
        }

        internal SafeFileHandle Stage()
        {
            var file = OpenEntry(Handle, $".sonicroute-{Guid.NewGuid():N}.part", 0x40110000, 0, Create, RegularFile);
            try { DeleteOnClose(file, true); return file; }
            catch { file.Dispose(); throw; }
        }

        internal string Commit(SafeFileHandle file, string name, CancellationToken token)
        {
            int nameOffset = IntPtr.Size * 2 + sizeof(int);
            int structureSize = nameOffset + 4;
            Span<byte> info = stackalloc byte[structureSize + 255 * sizeof(char)];
            info.Clear();
            DeleteOnClose(file, false);
            try
            {
                for (int attempt = 0; attempt < 1000; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    string candidate = AndroidFileTransfer.NumberedName(name, attempt);
                    int nameBytes = candidate.Length * sizeof(char);
                    MemoryMarshal.Write(info[IntPtr.Size..], Handle.DangerousGetHandle());
                    MemoryMarshal.Write(info[(IntPtr.Size * 2)..], nameBytes);
                    MemoryMarshal.AsBytes(candidate.AsSpan()).CopyTo(info[nameOffset..]);
                    int result;
                    fixed (byte* buffer = info)
                        result = NtSetInformationFile(file, out _, buffer,
                            structureSize + nameBytes, 10); // FileRenameInformation
                    GC.KeepAlive(_handles);
                    if (result >= 0) return candidate;
                    int error = (int)RtlNtStatusToDosError(result);
                    if (error is not (80 or NameCollision)) throw Error(error);
                }
                throw new WindowsFileException(WindowsFileError.Limit);
            }
            catch { DeleteOnClose(file, true); throw; }
        }

        public void Dispose()
        {
            for (int i = _handles.Count - 1; i >= 0; --i) _handles[i].Dispose();
        }
    }

    internal sealed class Entries(Folder directory, bool strict = false, Guid request = default) : IDisposable
    {
        private static readonly EnumerationOptions Options = new() { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 16 * 1024 };
        private readonly IEnumerator<ListedEntry> _entries = new FileSystemEnumerable<ListedEntry>(directory.Path,
            Describe, Options).GetEnumerator();

        private readonly record struct ListedEntry(string Name, FileAttributes Attributes, long Length, long Modified, Exception? Error = null);

        private static ListedEntry Describe(ref FileSystemEntry file)
        {
            string name = file.FileName.ToString();
            long length = file.IsDirectory ? 0 : file.Length;
            try { return new(name, file.Attributes, length, file.LastWriteTimeUtc.ToFileTime()); }
            catch (ArgumentOutOfRangeException failure) { return new(name, file.Attributes, length, 0, failure); }
        }

        internal WindowsFileEntry? Next(CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!_entries.MoveNext()) return null;
                var item = _entries.Current;
                if (item.Error != null)
                    WindowsFileDiagnostics.Record("DirectoryMetadata", item.Error, System.IO.Path.Combine(directory.Path, item.Name), request);
                try
                {
                    if ((item.Attributes & FileAttributes.Device) != 0 || !IsName(item.Name))
                        throw new WindowsFileException(WindowsFileError.Path);
                    return directory.Stat(item.Name);
                }
                catch (Exception error) when (!strict && error is Win32Exception or IOException)
                {
                    // Skip entries whose link target escapes the authorized root rather than failing the whole directory listing.
                    if (error is WindowsFileException { Code: WindowsFileError.Access } && directory.AllowedRootFinalPath != null)
                        continue;
                    WindowsFileDiagnostics.Record("DirectoryEntry", error, System.IO.Path.Combine(directory.Path, item.Name), request);
                    if ((item.Attributes & FileAttributes.ReparsePoint) == 0 && WindowsFileException.From(error) is WindowsFileError.Access or WindowsFileError.Locked)
                        return new(item.Name, (item.Attributes & FileAttributes.Directory) != 0, Math.Max(0, item.Length), item.Modified, 0);
                }
            }
        }

        public void Dispose() => _entries.Dispose();
    }

    private static string DevicePath(string path, string prefix) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ? prefix + @"UNC\" + path[2..] : prefix + path;

    private static WindowsFileEntry Entry(string name, FileInfoNative value)
    {
        bool directory = (value.Attributes & DirectoryAttribute) != 0;
        return new(name, directory, directory ? 0 : Join(value.SizeHigh, value.SizeLow),
            Join(value.Modified.High, value.Modified.Low), Join(value.IndexHigh, value.IndexLow), value.Volume);
    }

    private static long Join(uint high, uint low) => ((long)high << 32) | low;

    private static void DeleteOnClose(SafeFileHandle file, bool delete)
    {
        byte flag = delete ? (byte)1 : (byte)0;
        if (!SetFileInformationByHandle(file, 4, &flag, sizeof(byte))) throw Error(Marshal.GetLastPInvokeError());
    }

    private static FileInfoNative ReadInfo(SafeFileHandle file)
    {
        RequireDisk(file);
        if (!GetFileInformationByHandle(file, out var info)) throw Error(Marshal.GetLastPInvokeError());
        if ((info.Attributes & DeviceAttribute) != 0) throw new WindowsFileException(WindowsFileError.Path);
        return info;
    }

    private static void RequireDisk(SafeFileHandle file)
    {
        if (GetFileType(file) != 1) throw new WindowsFileException(WindowsFileError.Path);
    }

    private static SafeFileHandle OpenEntry(SafeFileHandle? parent, string name, uint access, uint share, uint disposition,
        uint flags, bool followLinks = false)
    {
        fixed (char* chars = name)
        {
            ushort size = checked((ushort)(name.Length * sizeof(char)));
            var text = new UnicodeString { Length = size, MaxLength = size, Buffer = chars };
            var attributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), Root = parent?.DangerousGetHandle() ?? 0, Name = &text, Flags = 0x40
            };
            int result = NtCreateFile(out nint raw, access, &attributes, out _, 0, 0x80, share, disposition,
                followLinks ? flags : flags | OpenReparsePoint, 0, 0);
            // The directory is owned by this operation until the call returns.
            GC.KeepAlive(parent);
            if (result >= 0) return new SafeFileHandle(raw, ownsHandle: true);
            throw Error((int)RtlNtStatusToDosError(result));
        }
    }

    private static Win32Exception Error(int error) => new(error is 80 ? NameCollision : error);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { internal ushort Length, MaxLength; internal char* Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes { internal int Length; internal nint Root; internal UnicodeString* Name; internal uint Flags; internal nint Descriptor, Qos; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { internal nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoNative
    {
        internal uint Attributes;
        internal FileTime Created, Accessed, Modified;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out nint file, uint access, ObjectAttributes* attributes, out IoStatus status,
        nint allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, void* info, int size, int infoClass);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, void* info, int size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern int GetFinalPathNameByHandle(SafeFileHandle handle, char* path, int size, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong total, out ulong free);
}
