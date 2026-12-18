using System.ComponentModel;
using System.Net.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal enum WindowsFileOperation
{
    Info = 0,
    Browse = 1,
    // Ordinal 2 (legacy remote ChangeReceive) is permanently removed; peers sending 2 receive Unsupported.
    Push = 3,
    Pull = 4
}
internal enum WindowsFileError : byte
{
    Transfer = 1, Folder, Path, Changed, Busy, Space, Locked, Access,
    Limit, Invalid, Disconnected, Cancelled, Unsupported, Timeout
}

internal sealed class WindowsFileException(WindowsFileError code, bool remote = false, Exception? inner = null) : IOException(code.ToString(), inner)
{
    internal WindowsFileError Code { get; } = code;
    internal bool Remote { get; } = remote;

    internal static WindowsFileError From(Exception failure) => failure switch
    {
        WindowsFileException error => error.Code,
        TimeoutException => WindowsFileError.Timeout,
        OperationCanceledException => WindowsFileError.Cancelled,
        EndOfStreamException or System.Net.Sockets.SocketException => WindowsFileError.Disconnected,
        UnauthorizedAccessException => WindowsFileError.Access,
        DirectoryNotFoundException => WindowsFileError.Folder,
        InvalidDataException or JsonException => WindowsFileError.Invalid,
        Win32Exception { NativeErrorCode: 2 or 3 } => WindowsFileError.Changed,
        Win32Exception { NativeErrorCode: 5 } => WindowsFileError.Access,
        Win32Exception { NativeErrorCode: 32 or 33 } => WindowsFileError.Locked,
        Win32Exception { NativeErrorCode: 39 or 112 or 1295 or 1816 } => WindowsFileError.Space,
        Win32Exception { NativeErrorCode: 21 or 53 or 55 or 67 or 123 or 161 or 267 or 1005 } => WindowsFileError.Folder,
        Win32Exception { NativeErrorCode: 65 or 86 or 1326 } => WindowsFileError.Access,
        Win32Exception { NativeErrorCode: 1920 or 1921 or 4390 or 4393 } => WindowsFileError.Path,
        IOException io when (io.HResult & 0xffff) is 39 or 112 or 1295 or 1816 => WindowsFileError.Space,
        IOException io when (io.HResult & 0xffff) is 21 or 53 or 55 or 67 or 123 or 161 or 267 or 1005 => WindowsFileError.Folder,
        IOException io when (io.HResult & 0xffff) is 32 or 33 => WindowsFileError.Locked,
        _ => WindowsFileError.Transfer
    };
}

internal static class WindowsFileDiagnostics
{
    private const string PathKey = "WindowsLink.FilePath";

    internal static void Path(Exception error, string path)
    {
        if (!error.Data.Contains(PathKey)) error.Data[PathKey] = path;
    }

    internal static void Record(string stage, Exception error, string? path = null, Guid request = default)
    {
        var cause = error.InnerException is { } original && error is WindowsFileException ? original : error;
        string address = cause.Data[PathKey] as string ?? error.Data[PathKey] as string ?? path ?? "";
        string details = $"request={request:N} exception={cause.GetType().Name} HRESULT=0x{cause.HResult:X8} " +
            $"protocol={WindowsFileException.From(error)}";
        if (cause is Win32Exception native) details += $" win32={native.NativeErrorCode}";
        details += $" path={JsonSerializer.Serialize(address, WindowsFileJson.Default.String)}";
        ExceptionDiagnostics.Record("WindowsLink.Files." + stage, new IOException(details, error));
    }
}

internal sealed record WindowsFileRequest(Guid Session, long Sequence, WindowsFileOperation Operation,
    string? Folder = null, WindowsFileEntry[]? Items = null);
internal sealed record WindowsFileEntry(string Name, bool Directory, long Length, long Modified, long FileId,
    uint Volume = 0, string? Location = null);
internal sealed record WindowsFilePage(WindowsFileEntry[] Entries, bool More);
internal sealed record WindowsFilePlan(int Count, long Length);
internal sealed record WindowsFileInfo(string ReceiveFolder, bool FileSharingEnabled = true);
internal sealed record WindowsFileItem(string Path, bool Directory, long Length);

[JsonSerializable(typeof(WindowsFileRequest))]
[JsonSerializable(typeof(WindowsFilePage))]
[JsonSerializable(typeof(WindowsFileEntry))]
[JsonSerializable(typeof(WindowsFilePlan))]
[JsonSerializable(typeof(WindowsFileInfo))]
[JsonSerializable(typeof(WindowsFileItem))]
[JsonSerializable(typeof(string))]
internal sealed partial class WindowsFileJson : JsonSerializerContext;

internal sealed class WindowsFileLane(SslStream stream, CancellationToken lifetime, Guid id = default) : IDisposable
{
    internal const int Version = 2, ChunkSize = 64 * 1024, PageSize = 32;
    internal const int MaxRequest = 256 * 1024;
    internal static readonly SslApplicationProtocol Protocol = new("sonicroute-file/2");

    private readonly WindowsLinkReader _reader = new();
    private readonly CancellationTokenSource _deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    internal Guid Id { get; private set; } = id;

    internal async ValueTask<ReadOnlyMemory<byte>> ReadAsync(WindowsLinkMessage expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (expected != WindowsLinkMessage.FilePlan) _deadline.CancelAfter(TimeSpan.FromSeconds(90));
        using var cancel = token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _deadline);
        try
        {
            var (kind, frame, data) = await _reader.ReadAsync(stream, _deadline.Token).ConfigureAwait(false);
            if (Id == Guid.Empty && kind == WindowsLinkMessage.FileRequest) Id = frame;
            if (frame != Id) throw new WindowsFileException(WindowsFileError.Invalid);
            if (kind == WindowsLinkMessage.FileError)
                throw new WindowsFileException(data.Span[0] is >= 1 and <= (byte)WindowsFileError.Timeout
                    ? (WindowsFileError)data.Span[0] : WindowsFileError.Unsupported, remote: true);
            if (kind != expected) throw new WindowsFileException(WindowsFileError.Invalid);
            return data;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("Windows Link file message timed out: " + expected, error);
        }
        finally { _deadline.CancelAfter(Timeout.Infinite); }
    }

    internal async ValueTask<T> ReadJsonAsync<T>(WindowsLinkMessage expected, JsonTypeInfo<T> type, CancellationToken token)
    {
        var data = await ReadAsync(expected, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize(data.Span, type) ?? throw new WindowsFileException(WindowsFileError.Invalid);
    }

    internal async ValueTask WriteAsync(WindowsLinkMessage kind, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var cancel = token.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _deadline);
        try { await WindowsLinkProtocol.WriteAsync(stream, kind, Id, data, _deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && !lifetime.IsCancellationRequested)
        {
            throw new TimeoutException("Windows Link file message timed out: " + kind, error);
        }
        finally { _deadline.CancelAfter(Timeout.Infinite); }
    }

    internal ValueTask WriteJsonAsync<T>(WindowsLinkMessage message, T data, JsonTypeInfo<T> type, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, type);
        if (bytes.Length > (message is WindowsLinkMessage.FileRequest or WindowsLinkMessage.FileItem ? MaxRequest : ChunkSize))
            throw new WindowsFileException(WindowsFileError.Limit);
        return WriteAsync(message, bytes, token);
    }

    internal ValueTask AckAsync(CancellationToken token) => WriteAsync(WindowsLinkMessage.FileAck, default, token);
    internal async ValueTask ExpectAckAsync(CancellationToken token) =>
        _ = await ReadAsync(WindowsLinkMessage.FileAck, token).ConfigureAwait(false);

    internal async ValueTask ReportErrorAsync(Exception failure)
    {
        if (Id == Guid.Empty || _deadline.IsCancellationRequested) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        try { await WriteAsync(WindowsLinkMessage.FileError, new[] { (byte)WindowsFileException.From(failure) }, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException)
        {
            WindowsFileDiagnostics.Record("SendError." + WindowsFileException.From(failure), error, request: Id);
        }
    }

    public void Dispose() => _deadline.Dispose();
}
