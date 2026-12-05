using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class AndroidDeviceDescriptor
{
    public string Serial { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty; // device | unauthorized | offline
    public string Transport { get; set; } = "Unknown"; // USB | WiFi
    public string Model { get; set; } = string.Empty;
    public string Product { get; set; } = string.Empty;
    public bool IsAuthorized => string.Equals(State, "device", StringComparison.OrdinalIgnoreCase);
}

public sealed class AndroidProbeSnapshot
{
    public bool AdbServerReachable { get; set; }
    public string? AdbServerVersion { get; set; }
    public List<AndroidDeviceDescriptor> Devices { get; set; } = new();
    public string Notes { get; set; } = "Non-destructive TCP probe of local ADB host 127.0.0.1:5037 only; never starts, stops, or restarts shared ADB.";
}

public sealed class ClockSyncEstimate
{
    public bool Valid { get; set; }
    public double OffsetMs { get; set; }       // Estimated (DeviceClockUtcMs - HostClockUtcMs)
    public double UncertaintyMs { get; set; }  // ± RTT/2 (+500ms if device clock lacks ms precision)
    public double MinRttMs { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Pure C# non-destructive ADB &amp; network transport probe.
/// Speaks ADB smart-socket protocol on 127.0.0.1:5037 without spawning adb.exe
/// and without ever restarting or killing any shared ADB server.
/// </summary>
public static class AndroidProbe
{
    private const string AdbHost = "127.0.0.1";
    private const int AdbPort = 5037;

    public static async Task<AndroidProbeSnapshot> ProbeAdbAsync(CancellationToken token = default)
    {
        var snap = new AndroidProbeSnapshot();
        try
        {
            var version = await QueryAdbHostAsync("host:version", 600, token).ConfigureAwait(false);
            if (version == null) return snap;
            snap.AdbServerReachable = true;
            snap.AdbServerVersion = int.TryParse(version, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int v)
                ? $"0x{version} (v{v})" : version;

            var rawDevices = await QueryAdbHostAsync("host:devices-l", 1200, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(rawDevices))
            {
                foreach (var line in rawDevices.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2) continue;
                    string serial = parts[0];
                    string state = parts[1];
                    string model = parts.FirstOrDefault(p => p.StartsWith("model:", StringComparison.OrdinalIgnoreCase))?[6..] ?? "";
                    string product = parts.FirstOrDefault(p => p.StartsWith("product:", StringComparison.OrdinalIgnoreCase))?[8..] ?? "";
                    bool isWifi = serial.Contains(':') || serial.Contains("_adb-tls", StringComparison.OrdinalIgnoreCase);
                    snap.Devices.Add(new AndroidDeviceDescriptor
                    {
                        Serial = serial,
                        State = state,
                        Transport = isWifi ? "WiFi" : "USB",
                        Model = model,
                        Product = product
                    });
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
        return snap;
    }

    public static async Task<(bool Ok, double RttMs, string Output)> ExecuteAdbShellAsync(string serial, string shellCmd, int timeoutMs, CancellationToken token)
    {
        var (ok, _, shellRttMs, output) = await ExecuteAdbShellCoreAsync(serial, shellCmd, timeoutMs, token).ConfigureAwait(false);
        return (ok, shellRttMs, output);
    }

    private static async Task<(bool Ok, double ShellStartUtcMs, double ShellRttMs, string Output)> ExecuteAdbShellCoreAsync(
        string serial,
        string shellCmd,
        int timeoutMs,
        CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeoutMs);
        using var tcp = new TcpClient { NoDelay = true };
        string sentinel = $"__SR_OK_{Guid.NewGuid().ToString("N")[..8]}__";

        try
        {
            await tcp.ConnectAsync(AdbHost, AdbPort, cts.Token).ConfigureAwait(false);
            using var stream = tcp.GetStream();

            await SendAdbFrameAsync(stream, $"host:transport:{serial}", cts.Token).ConfigureAwait(false);
            if (!await ReadAdbStatusAsync(stream, cts.Token).ConfigureAwait(false))
                return (false, 0, 0, "transport_failed");

            // Capture t1 AFTER host:transport and immediately before sending shell command.
            double t1UtcMs = (DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).TotalMilliseconds;
            var sw = Stopwatch.StartNew();

            string wrapped = $"({shellCmd}); __sr_ec=$?; echo \"\"; echo \"{sentinel}:$__sr_ec\"";
            await SendAdbFrameAsync(stream, $"shell:{wrapped}", cts.Token).ConfigureAwait(false);
            if (!await ReadAdbStatusAsync(stream, cts.Token).ConfigureAwait(false))
                return (false, 0, 0, "shell_failed");

            using var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buf, 0, read);
                if (ms.Length > 65536) break;
            }
            sw.Stop();

            string raw = Encoding.UTF8.GetString(ms.ToArray());
            int sentinelIdx = raw.LastIndexOf(sentinel + ":", StringComparison.Ordinal);
            if (sentinelIdx < 0)
                return (false, t1UtcMs, 0, "sentinel_missing");

            string afterSentinel = raw[(sentinelIdx + sentinel.Length + 1)..].Trim();
            string exitToken = afterSentinel.Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (!int.TryParse(exitToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out int exitCode) || exitCode != 0)
                return (false, t1UtcMs, sw.Elapsed.TotalMilliseconds, $"shell_exit_{exitToken}");

            string cleaned = raw[..sentinelIdx].Trim();
            return (true, t1UtcMs, sw.Elapsed.TotalMilliseconds, cleaned);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, 0, 0, ex.Message);
        }
    }

    /// <summary>
    /// NTP-style 4-timestamp clock offset estimation between host UTC and Android device UTC.
    /// Captures t1 strictly after host:transport, computes t4 = t1 + RTT, and adds ±500ms
    /// quantization uncertainty (+500ms centering) if device date lacks millisecond precision.
    /// </summary>
    public static async Task<ClockSyncEstimate> EstimateClockSyncAsync(string serial, int probes, CancellationToken token)
    {
        double bestUncertainty = double.MaxValue;
        double bestRtt = double.MaxValue;
        double bestOffset = 0;
        int valid = 0;

        int count = Math.Clamp(probes, 1, 10);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (ok, t1UtcMs, rttMs, output) = await ExecuteAdbShellCoreAsync(serial, "date +%s%3N", 2000, token).ConfigureAwait(false);
            if (!ok || rttMs <= 0) continue;

            double t4UtcMs = t1UtcMs + rttMs;
            double hostMid = (t1UtcMs + t4UtcMs) / 2.0;

            string digits = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (digits.EndsWith("3N", StringComparison.Ordinal))
            {
                // Device date ignores %3N and truncates to whole seconds [0, 1000)ms: center at +500ms with ±500ms extra bound.
                if (long.TryParse(digits[..^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long secs))
                {
                    double devMs = secs * 1000.0 + 500.0;
                    double uncertainty = rttMs / 2.0 + 500.0;
                    if (uncertainty < bestUncertainty || (Math.Abs(uncertainty - bestUncertainty) < 1e-6 && rttMs < bestRtt))
                    {
                        bestUncertainty = uncertainty;
                        bestRtt = rttMs;
                        bestOffset = devMs - hostMid;
                    }
                    valid++;
                }
            }
            else if (long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out long devMs))
            {
                double uncertainty = rttMs / 2.0;
                if (uncertainty < bestUncertainty || (Math.Abs(uncertainty - bestUncertainty) < 1e-6 && rttMs < bestRtt))
                {
                    bestUncertainty = uncertainty;
                    bestRtt = rttMs;
                    bestOffset = devMs - hostMid;
                }
                valid++;
            }
        }

        if (valid == 0) return new ClockSyncEstimate { Valid = false, Error = "Could not query device clock over ADB." };
        return new ClockSyncEstimate
        {
            Valid = true,
            OffsetMs = Math.Round(bestOffset, 2),
            UncertaintyMs = Math.Round(bestUncertainty, 2),
            MinRttMs = Math.Round(bestRtt, 2)
        };
    }

    public static async Task<(List<double> RttsMs, int Lost)> MeasureTcpConnectRttAsync(string host, int port, int count, int timeoutMs, CancellationToken token)
    {
        var rtts = new List<double>();
        int lost = 0;
        for (int i = 0; i < count && !token.IsCancellationRequested; i++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeoutMs);
            using var tcp = new TcpClient { NoDelay = true };
            var sw = Stopwatch.StartNew();
            try
            {
                await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                sw.Stop();
                rtts.Add(sw.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { lost++; }

            if (i + 1 < count)
                await Task.Delay(25, token).ConfigureAwait(false);
        }
        return (rtts, lost);
    }

    public static async Task<(List<double> RttsMs, int Lost)> MeasureIcmpPingAsync(string host, int count, int timeoutMs, CancellationToken token)
    {
        var rtts = new List<double>();
        int lost = 0;
        using var ping = new Ping();
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs));

        for (int i = 0; i < count && !token.IsCancellationRequested; i++)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var reply = await ping.SendPingAsync(host, timeout, null, null, token).ConfigureAwait(false);
                sw.Stop();
                if (reply.Status == IPStatus.Success)
                    rtts.Add(sw.Elapsed.TotalMilliseconds);
                else
                    lost++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { lost++; }

            if (i + 1 < count)
                await Task.Delay(40, token).ConfigureAwait(false);
        }
        return (rtts, lost);
    }

    private static async Task<string?> QueryAdbHostAsync(string command, int timeoutMs, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeoutMs);
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(AdbHost, AdbPort, cts.Token).ConfigureAwait(false);
        using var stream = tcp.GetStream();
        await SendAdbFrameAsync(stream, command, cts.Token).ConfigureAwait(false);
        if (!await ReadAdbStatusAsync(stream, cts.Token).ConfigureAwait(false)) return null;

        byte[] lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf, cts.Token).ConfigureAwait(false);
        int payloadLen = int.Parse(Encoding.ASCII.GetString(lenBuf), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (payloadLen <= 0 || payloadLen > 1_048_576) return "";
        byte[] payload = new byte[payloadLen];
        await stream.ReadExactlyAsync(payload, cts.Token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(payload);
    }

    private static async Task SendAdbFrameAsync(NetworkStream stream, string command, CancellationToken token)
    {
        byte[] body = Encoding.UTF8.GetBytes(command);
        byte[] frame = Encoding.ASCII.GetBytes($"{body.Length:x4}");
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<bool> ReadAdbStatusAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] status = new byte[4];
        await stream.ReadExactlyAsync(status, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(status) == "OKAY";
    }
}
