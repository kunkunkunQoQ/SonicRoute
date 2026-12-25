using System.Buffers;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginWire : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private NamedPipeServerStream? _writePipe;
    internal const int LineLimit = 32768, LargeLimit = 10 * 1024 * 1024;
    private byte[] _buffer = new byte[LineLimit];
    private int _start, _end;
    private string? _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal readonly string Name;
    internal readonly PluginJob Job;

    internal PluginWire(PluginLaunch launch, Action<string>? log = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        Name = $"SonicRoute.Plugin.{identity.User!.Value}.{Guid.NewGuid():N}";
        _pipe = new(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { Job = new(launch, Name, _token!, log); }
        catch { _pipe.Dispose(); throw; }
    }

    internal async Task AuthenticateAsync(CancellationToken token)
    {
        string secret = Interlocked.Exchange(ref _token, null) ?? throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(5000);
        await _pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out uint pid) || pid != Job.Pid)
            throw new UnauthorizedAccessException();
        var hello = await ReadAsync(timeout.Token, LineLimit).ConfigureAwait(false);
        if (hello.Type != "hello" || hello.Api != 1 || hello.Token == null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(hello.Token)))
            throw new UnauthorizedAccessException();
        if (hello.Verb == "split")
        {
            string rxName = Name + ".rx";
            var rx = new NamedPipeServerStream(rxName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await _pipe.WriteAsync(Encode(new("split", Map: rxName)), timeout.Token).ConfigureAwait(false);
                await rx.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(rx.SafePipeHandle, out uint rxPid) || rxPid != Job.Pid)
                    throw new UnauthorizedAccessException();
                _writePipe = rx;
            }
            catch { rx.Dispose(); throw; }
        }
    }

    private static bool LargeFrame(string type) => type is "canvas.draw_list" or "ui.register_view" or "ui.set_view"
        or "ui.patch_state" or "dsp.automate" or "peer.publish" or "peer.send" or "peer.call" or "trigger"
        or "result" or "log" or "control" or "choices" or "events.subscribe";

    internal async Task<PluginFrame> ReadAsync(CancellationToken token, int limit = LargeLimit)
    {
        int scan = _start;
        while (true)
        {
            int newline = Array.IndexOf(_buffer, (byte)10, scan, _end - scan);
            if (newline >= 0)
            {
                var msg = JsonSerializer.Deserialize(_buffer.AsSpan(_start, newline - _start), PluginJson.Default.PluginFrame);
                if (newline - _start >= LineLimit && (msg == null || !LargeFrame(msg.Type))) throw new InvalidDataException();
                _start = newline + 1;
                if (_buffer.Length > 1024 * 1024 && _end - _start < LineLimit)
                {
                    var small = new byte[LineLimit];
                    Buffer.BlockCopy(_buffer, _start, small, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                    _buffer = small;
                }
                return msg ?? throw new InvalidDataException();
            }
            if (_start != 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end >= limit) throw new InvalidDataException();
            if (_end == _buffer.Length) Array.Resize(ref _buffer, Math.Min(limit, _end * 2));
            scan = _end;
            int count = await _pipe.ReadAsync(_buffer.AsMemory(_end), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            _end += count;
        }
    }

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? _encodeWriter;

    internal static byte[] Encode(PluginFrame message)
    {
        var writer = _encodeWriter;
        if (writer == null || writer.Capacity > 65536)
            _encodeWriter = writer = new ArrayBufferWriter<byte>(4096);
        else
            writer.ResetWrittenCount();
        using (var json = new Utf8JsonWriter(writer))
            JsonSerializer.Serialize(json, message, PluginJson.Default.PluginFrame);
        writer.GetSpan(1)[0] = (byte)'\n';
        writer.Advance(1);
        int len = writer.WrittenCount;
        int limit = message.Payload.HasValue || LargeFrame(message.Type) || message.Type is "ui.event" or "configure" or "action" or "peer.message"
            ? LargeLimit : LineLimit;
        if (len <= limit)
        {
            byte[] result = writer.WrittenSpan.ToArray();
            if (writer.Capacity > 65536) _encodeWriter = null;
            return result;
        }
        if (writer.Capacity > 65536) _encodeWriter = null;
        if (message.Type != "reply") throw new InvalidDataException();
        return Encode(new("reply", Id: message.Id is { Length: <= 512 } ? message.Id : null, Text: "error: overflow"));
    }

    internal ValueTask WriteAsync(PluginFrame message, CancellationToken token) =>
        WriteBytesAsync(Encode(message), token);
    internal ValueTask WriteBytesAsync(byte[] data, CancellationToken token) => (_writePipe ?? _pipe).WriteAsync(data, token);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    public void Dispose() { Job.Dispose(); _writePipe?.Dispose(); _pipe.Dispose(); }
}
