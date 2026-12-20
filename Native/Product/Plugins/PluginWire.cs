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
    internal const int LineLimit = 32768, LargeLimit = 1024 * 1024;
    private byte[] _buffer = new byte[LineLimit];
    private int _start, _end;
    private string? _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal readonly string Name;
    internal readonly PluginJob Job;

    internal PluginWire(string exe, Action<string>? log = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        Name = $"SonicRoute.Plugin.{identity.User!.Value}.{Guid.NewGuid():N}";
        _pipe = new(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { Job = new(exe, Name, _token!, log); }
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
        var hello = await ReadAsync(timeout.Token).ConfigureAwait(false);
        if (hello.Type != "hello" || hello.Api != 1 || hello.Token == null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(hello.Token)))
            throw new UnauthorizedAccessException();
    }

    internal async Task<PluginFrame> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            int newline = Array.IndexOf(_buffer, (byte)10, _start, _end - _start);
            if (newline >= 0)
            {
                var msg = JsonSerializer.Deserialize(_buffer.AsSpan(_start, newline - _start), PluginJson.Default.PluginFrame);
                if (newline - _start >= LineLimit && msg?.Type is not ("canvas.draw_list" or "ui.register_view")) throw new InvalidDataException();
                _start = newline + 1;
                return msg ?? throw new InvalidDataException();
            }
            if (_start != 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == LargeLimit) throw new InvalidDataException();
            if (_end == _buffer.Length) Array.Resize(ref _buffer, _end * 2);
            int count = await _pipe.ReadAsync(_buffer.AsMemory(_end), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            _end += count;
        }
    }

    internal static byte[] Encode(PluginFrame message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, PluginJson.Default.PluginFrame) + "\n");
        if (bytes.Length <= (message.Payload.HasValue || message.Type is "ui.event" or "configure" or "action" or "peer.message" ? LargeLimit : LineLimit)) return bytes;
        if (message.Type != "reply") throw new InvalidDataException();
        return Encode(new("reply", Id: message.Id is { Length: <= 512 } ? message.Id : null, Text: "error: overflow"));
    }

    internal ValueTask WriteAsync(PluginFrame message, CancellationToken token) =>
        _pipe.WriteAsync(Encode(message), token);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    public void Dispose() { Job.Dispose(); _pipe.Dispose(); }
}
