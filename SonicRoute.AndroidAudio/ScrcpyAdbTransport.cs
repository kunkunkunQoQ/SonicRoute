using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace SonicRoute.AndroidAudio;

/// <summary>Owns only one server PID, unique socket and direct localabstract ADB stream. Never runs scrcpy.exe.</summary>
public sealed class ScrcpyAdbTransport : IAudioTransport
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private readonly AdbClient _adb;
    private readonly Action<string> _log;
    private readonly Func<AndroidDevice, AndroidStreamSettings>? _streaming;
    private readonly string _scid = Random.Shared.Next(1, int.MaxValue).ToString("x8");
    private readonly CancellationTokenSource _logLifetime = new();
    private string? _serial;
    private int _serverPid;
    private IAdbShellSession? _server;
    private Stream? _socketStream;
    private AndroidDevice? _device;
    private int _captureError;
    internal event Action<bool>? CaptureSilencingChanged;
    private readonly TaskCompletionSource<AndroidErrorCode?> _captureErrorSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _logs;
    private bool _disposed;
    public ScrcpyAdbTransport(AdbClient adb, Action<string>? log = null, Func<AndroidDevice, AndroidStreamSettings>? streaming = null)
    { _adb = adb; _log = log ?? (_ => { }); _streaming = streaming; }

    public Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token) =>
        ConnectAsync(device, app, keepPhoneAudio, token, null);

    internal async Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token,
        AndroidOutputSwitchTiming? timing)
    {
        _device = device;
        _serial = device.CommandTarget;
        var streaming = (_streaming?.Invoke(device) ?? new()).Normalize();
        await _adb.PrepareRuntimeAsync("audio", token).ConfigureAwait(false);
        _adb.ValidateCatalog();
        string sdkText = await _adb.RunAsync(token, "-s", _serial, "shell", "getprop", "ro.build.version.sdk").ConfigureAwait(false);
        if (int.TryParse(sdkText.Trim(), out int sdk) && sdk < 30)
            throw AndroidError.WithCode(new NotSupportedException("应用音频捕获要求 Android 11 或更高版本。"), AndroidErrorCode.Android11Required);
        if (sdk is >= 30 and <= 99)
            AndroidCompatibilityLog.Record(device, "platform", "api_" + sdk.ToString(CultureInfo.InvariantCulture));
        if (!app.IsDeviceAudio && !app.IsDeviceMic)
        {
            int uid = await _adb.ResolveUidAsync(device, app.Package, app.Uid, token).ConfigureAwait(false);
            if (uid != app.Uid) throw AndroidError.WithCode(new IOException("应用 UID 已改变，请刷新列表后重新拖入。"), AndroidErrorCode.AppUidChanged);
        }
        string remote;
        using (timing?.Measure("capture_jar"))
            remote = await _adb.EnsureCatalogJarAsync(_serial, token).ConfigureAwait(false);
        string socketName = "sonicroute_" + _scid;
        string command = BuildServerShellCommand(remote, _scid, app, keepPhoneAudio, streaming, device.AndroidUserId);
        using (timing?.Measure("capture_shell"))
            _server = await _adb.OpenShellAsync(_serial, command, redirectInput: false, token).ConfigureAwait(false);
        _logs = Task.WhenAll(ReadLogAsync(_server.OutputStream), ReadLogAsync(_server.ErrorStream));
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(TimeSpan.FromSeconds(12));
        using var socketPhase = timing?.Measure("capture_socket");
        while (true)
        {
            connect.Token.ThrowIfCancellationRequested();
            Stream? stream = null;
            try
            {
                stream = await _adb.OpenLocalAbstractAsync(_serial, socketName, connect.Token).ConfigureAwait(false);
                byte[] dummy = new byte[1];
                await stream.ReadExactlyAsync(dummy, connect.Token).ConfigureAwait(false);
                if (dummy[0] != 0) throw new InvalidDataException("Invalid scrcpy handshake.");
                _socketStream = stream;
                return stream;
            }
            catch (Exception ex) when (ex is SocketException or EndOfStreamException or IOException)
            {
                if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
                if (_server.HasExited) throw AndroidError.WithCode(new IOException("手机音频服务已退出；请查看日志。"), AndroidErrorCode.AudioServiceExited);
                await Task.Delay(100, connect.Token).ConfigureAwait(false); // startup only; no idle retries
            }
            catch
            {
                if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    internal AndroidErrorCode? CaptureError => Volatile.Read(ref _captureError) switch
    {
        1 => AndroidErrorCode.AudioCapturePermissionDenied,
        2 => AndroidErrorCode.AudioCaptureSilenced,
        3 => AndroidErrorCode.AudioCaptureUnavailable,
        _ => null
    };

    internal async Task<AndroidErrorCode?> WaitCaptureErrorAsync(CancellationToken token)
    {
        if (CaptureError is { } immediate) return immediate;
        var logs = _logs;
        var deadline = Task.Delay(250, token);
        Task completed = logs == null
            ? await Task.WhenAny(_captureErrorSignal.Task, deadline).ConfigureAwait(false)
            : await Task.WhenAny(_captureErrorSignal.Task, logs, deadline).ConfigureAwait(false);
        if (completed == deadline && token.IsCancellationRequested) token.ThrowIfCancellationRequested();
        return CaptureError;
    }

    internal static string BuildServerShellCommand(
        string remoteJarPath,
        string scid,
        AndroidApp app,
        bool keepPhoneAudio,
        AndroidStreamSettings streaming, int? androidUserId = null)
    {
        streaming = streaming.Normalize();
        bool rawPcm = ScrcpyAudioProtocol.IsRawPcmDecoder(streaming.AudioDecoder);
        // DeviceMic captures the phone microphone (direct AudioRecord); device/app capture keeps
        // the playback-capture sources. Phone-mic streams prefer raw PCM for minimum latency.
        string source = app.IsDeviceMic ? "mic" : app.IsDeviceAudio && !keepPhoneAudio ? "output" : "playback";
        if (app.IsDeviceMic) rawPcm = true;
        string codecOptions = rawPcm
            ? $"audio_codec=raw audio_source={source} " + CaptureOptions(app, keepPhoneAudio)
            : $"audio_codec=opus audio_source={source} " + CaptureOptions(app, keepPhoneAudio) + " " + streaming.AudioOptions();
        return "echo SR_PID:$$; " + AndroidDevice.HelperUserEnvironment(androidUserId) + "CLASSPATH=" + remoteJarPath + " exec app_process / org.sonicroute.android.SonicRouteServer 3.3.4 "
            + $"scid={scid} socket_prefix=sonicroute log_level=info video=false audio=true control=false "
            + codecOptions + " "
            + "tunnel_forward=true send_device_meta=false send_dummy_byte=true cleanup=false";
    }

    internal static string CaptureOptions(AndroidApp app, bool keepPhoneAudio)
    {
        if (!app.IsDeviceAudio && !app.IsDeviceMic) AdbClient.ValidatePackage(app.Package);
        // Mic capture is whole-device and never duplicates playback; skip the UID filter entirely.
        if (app.IsDeviceMic) return "audio_dup=false audio_mix_mode=uid";
        string target = app.IsDeviceAudio ? "" : " audio_target_packages="
            + (app.Uid > 0 ? app.Uid.ToString(CultureInfo.InvariantCulture) : app.Package);
        return $"audio_dup={keepPhoneAudio.ToString().ToLowerInvariant()}{target} audio_mix_mode=uid";
    }

    private async Task ReadLogAsync(Stream source)
    {
        try
        {
            using var reader = new StreamReader(source, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true);
            while (await reader.ReadLineAsync(_logLifetime.Token).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("SR_PID:") && int.TryParse(line[7..].Trim(), out int pid)) Volatile.Write(ref _serverPid, pid);
                else
                {
                    if (_device is { } device) AndroidCompatibilityLog.RecordHelper(device, line);
                    if (AndroidCompatibilityLog.ReadHelperEvent(line) is ("audio", var audioEvent))
                    {
                        if (audioEvent == "permission_denied")
                        {
                            Volatile.Write(ref _captureError, 1);
                            _captureErrorSignal.TrySetResult(AndroidErrorCode.AudioCapturePermissionDenied);
                        }
                        else if (audioEvent == "capture_silenced")
                        {
                            Volatile.Write(ref _captureError, 2);
                            _captureErrorSignal.TrySetResult(AndroidErrorCode.AudioCaptureSilenced);
                            CaptureSilencingChanged?.Invoke(true);
                        }
                        else if (audioEvent == "capture_resumed")
                        {
                            Interlocked.CompareExchange(ref _captureError, 0, 2);
                            CaptureSilencingChanged?.Invoke(false);
                        }
                        else if (audioEvent == "capture_unavailable")
                        {
                            Volatile.Write(ref _captureError, 3);
                            _captureErrorSignal.TrySetResult(AndroidErrorCode.AudioCaptureUnavailable);
                        }
                    }
                    _log(line.Length > 2048 ? line[..2048] : line);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        if (_socketStream != null) { try { await _socketStream.DisposeAsync().ConfigureAwait(false); } catch { } _socketStream = null; } // EOF causes encoder stop and AudioPolicy release
        if (_server != null)
        {
            // This audio-only server does not read a control socket. Its encoder may
            // retain the write-only ADB tunnel after local EOF; request owned shutdown
            // now instead of paying the full exit timeout on every capture-mode switch.
            bool requested = false;
            if (!_server.HasExited) requested = await RequestOwnedServerExitAsync(cleanup.Token).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await _server.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!requested) await RequestOwnedServerExitAsync(cleanup.Token).ConfigureAwait(false);
                try { if (!_server.HasExited) _server.Kill(); } catch (InvalidOperationException) { }
            }
            _logLifetime.Cancel();
            if (_logs != null) { try { await _logs.ConfigureAwait(false); } catch (ObjectDisposedException) { } }
            await _server.DisposeAsync().ConfigureAwait(false); _server = null;
        }
        _logLifetime.Dispose();
    }

    private Task<bool> RequestOwnedServerExitAsync(CancellationToken token)
    {
        int pid = Volatile.Read(ref _serverPid);
        if (pid <= 0 || _serial == null) return Task.FromResult(false);
        return _adb.TerminateRemoteProcessAsync(
            _serial,
            pid.ToString(CultureInfo.InvariantCulture),
            command => (command.Contains("org.sonicroute.android.SonicRouteServer", StringComparison.Ordinal)
                || command.Contains("com.genymobile.scrcpy.Server", StringComparison.Ordinal))
                && command.Contains("scid=" + _scid, StringComparison.Ordinal),
            msg => _log("Owned server cleanup: " + msg),
            token);
    }
}
