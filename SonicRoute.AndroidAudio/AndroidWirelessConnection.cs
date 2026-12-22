using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SonicRoute.AndroidAudio;

public sealed record AndroidMdnsService(string Name, string Type, string Address)
{
    internal SrapAdvertisement? App { get; init; }
}
public sealed record AndroidPairingResult(string Address, string? Guid);
public sealed record AndroidConnectionResult(AndroidDevice Device, IReadOnlyList<AndroidDevice> Devices)
{
    // A numeric endpoint bound to this live service-name transport.
    internal string? WirelessAddress { get; init; }
}
public sealed record AndroidQrPairing(string ServiceName, string Password)
{
    public string Payload => $"WIFI:T:ADB;S:{ServiceName};P:{Password};;";
    public static AndroidQrPairing Create() => new("studio-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(12)));
}

/// <summary>All work is scoped to a user operation. No global ADB restarts or perpetual discovery.</summary>
public sealed class AndroidWirelessConnection
{
    private readonly AdbClient? _adb;
    internal const string ConnectType = "_adb-tls-connect._tcp";
    internal const string PairingType = AndroidMdnsDiscovery.PairingType;
    private const int MaxAddressesPerDevice = 4;
    private static readonly TimeSpan EndpointProbeTimeout = TimeSpan.FromMilliseconds(550);
    private readonly Func<CancellationToken, string[], Task<string>> _run;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeProvider _timeProvider;
    private readonly Func<CancellationToken, Task<IReadOnlyList<AndroidDevice>>>? _devices;
    private readonly Func<string, string?, string?, string?, TimeSpan, CancellationToken, Task<AndroidMdnsService?>>? _discover;
    private readonly Func<CancellationToken, Task<IReadOnlyList<AndroidMdnsService>>>? _browseConnections;
    private readonly Func<string, CancellationToken, Task<bool>>? _probeConnectPort;
    private readonly Func<string, CancellationToken, Task<bool>>? _probeReachable;
    public AndroidWirelessConnection(AdbClient adb) : this((token, args) => adb.RunAsync(token, args))
    {
        _adb = adb;
        _devices = token => adb.DevicesAsync(token, deduplicate: false);
        _discover = AndroidMdnsDiscovery.FindAsync;
        _browseConnections = AndroidMdnsDiscovery.DiscoverConnectionsAsync;
        _probeConnectPort = ProbeIsAdbConnectPortAsync;
        _probeReachable = IsEndpointReachableAsync;
    }
    public AndroidWirelessConnection(Func<CancellationToken, string[], Task<string>> run,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<string, string?, string?, string?, TimeSpan, CancellationToken, Task<AndroidMdnsService?>>? discover = null,
        TimeProvider? timeProvider = null)
    { _run = run; _delay = delay ?? Task.Delay; _discover = discover; _timeProvider = timeProvider ?? TimeProvider.System; }
    private async Task<AndroidMdnsService?> DiscoverAsync(string type, string? name, string? host, string? guid,
        TimeSpan duration, CancellationToken token)
    {
        if (_discover == null) return null;
        try { return await _discover(type, name, host, guid, duration, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException or NetworkInformationException)
        { return null; } // Optional network discovery must never disable ADB's own discovery/connection.
    }
    private async Task<IReadOnlyList<AndroidMdnsService>> DiscoverConnectionEndpointsAsync(string? host, string? guid,
        AndroidDevice? saved, CancellationToken token)
    {
        if (AndroidDeviceIdentity.StableKey(saved) != null && _browseConnections != null)
        {
            try { return await _browseConnections(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException or NetworkInformationException) { return []; }
        }

        var service = await DiscoverAsync(ConnectType, null, host, guid, TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
        return service == null ? [] : [service];
    }
    private Task<string> RunAsync(CancellationToken token, params string[] args)
    { token.ThrowIfCancellationRequested(); return _run(token, args); }
    private async Task<IReadOnlyList<AndroidDevice>> DevicesAsync(CancellationToken token) => _devices != null
        ? await _devices(token).ConfigureAwait(false) : AdbClient.ParseDevices(await RunAsync(token, "devices", "-l").ConfigureAwait(false));
    public static string ValidateAddress(string address) => NormalizeEndpoint(address)
        ?? throw AndroidError.WithCode(new ArgumentException("请输入手机显示的 IP:端口，例如 192.168.1.100:37099。"), AndroidErrorCode.InvalidAddress);

    internal static string? NormalizeEndpoint(string address)
    {
        address = address.Trim().Replace('：', ':');
        int colon = address.LastIndexOf(':');
        if (colon < 1) return null;
        var portText = address.AsSpan(colon + 1).Trim();
        if (portText.Length is < 1 or > 5 || portText.ContainsAnyExceptInRange('0', '9')
            || !ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0) return null;
        string host = address[..colon].TrimEnd();
        bool bracketed = host.StartsWith('[');
        if (bracketed && host.EndsWith(']')) host = host[1..^1];
        if (host.Length == 0 || host.Any(c => c is '[' or ']' or '/' || char.IsWhiteSpace(c) || char.IsControl(c))) return null;
        int percent = host.IndexOf('%');
        if (percent >= 0)
        {
            var zone = host.AsSpan(percent + 1);
            if (zone.IsEmpty || zone.ContainsAnyExceptInRange('0', '9') ||
                !uint.TryParse(zone, NumberStyles.None, CultureInfo.InvariantCulture, out var scope) || scope == 0) return null;
        }
        if (!IPAddress.TryParse(host, out var ip)) return null;
        // IPAddress also accepts integer, short, octal and hexadecimal IPv4 notation.
        if (ip.AddressFamily == AddressFamily.InterNetwork && (bracketed || host != ip.ToString())) return null;
        if (percent >= 0 && !ip.IsIPv6LinkLocal) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6Multicast
            || ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes()[0] >= 224) return null;
        return new IPEndPoint(ip, port).ToString();
    }

    internal static string? NormalizePairingCode(string code)
    {
        Span<char> digits = stackalloc char[6];
        int count = 0;
        foreach (char c in code.Trim())
        {
            if (c is ' ' or '\t' or '\u00a0' or '\u3000' or '-' or '－' or '‑')
            {
                if (count is 0 or 6) return null;
                continue;
            }
            if (count == 6 || !char.IsAsciiDigit(c)) return null;
            digits[count++] = c;
        }
        return count == 6 ? new string(digits) : null;
    }

    internal static string Host(string address) => address[..address.LastIndexOf(':')];
    private static string ServiceName(string name, string type)
    {
        name = name.TrimEnd('.');
        if (name.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
        return name.EndsWith("." + type, StringComparison.OrdinalIgnoreCase) ? name[..^(type.Length + 1)] : name;
    }
    private static string? AddressOfService(AndroidDevice device, IEnumerable<AndroidMdnsService> services)
    {
        if (!device.IsWifi || !device.Serial.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase)) return null;
        var name = ServiceName(device.Serial, ConnectType);
        var endpoints = services.Where(s => s.Type == ConnectType && name.Equals(ServiceName(s.Name, ConnectType), StringComparison.OrdinalIgnoreCase))
            .Select(s => NormalizeEndpoint(s.Address)).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return endpoints.Length == 1 ? endpoints[0] : null;
    }

    internal static AndroidMdnsService[] MergeServices(IReadOnlyList<AndroidMdnsService> fresh, IReadOnlyList<AndroidMdnsService> cached)
    {
        // Prefer current DNS-SD answers over older daemon records for the same device or port.
        var endpoints = fresh.Select(s => s.Address).ToHashSet(StringComparer.Ordinal);
        var instances = fresh.Select(s => (s.Type, s.Name.ToUpperInvariant())).ToHashSet();
        var hosts = fresh.Select(s => (s.Type, Host(s.Address))).ToHashSet();
        return fresh.Concat(cached.Where(old => !endpoints.Contains(old.Address)
                && !instances.Contains((old.Type, old.Name.ToUpperInvariant())) && !hosts.Contains((old.Type, Host(old.Address)))))
            .Distinct().GroupBy(s => s.Address)
            .Where(group => group.All(s => s.Type == group.First().Type)).SelectMany(group => group).ToArray();
    }

    private static bool SameServiceTransport(string left, string right) =>
        left.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase) && right.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase)
        && ServiceName(left, ConnectType).Equals(ServiceName(right, ConnectType), StringComparison.OrdinalIgnoreCase);

    internal async Task<IReadOnlyList<AndroidMdnsService>> ReadConnectionServicesAsync(CancellationToken token, bool externalOnly = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            return externalOnly && _adb != null ? await _adb.ExternalServicesAsync(budget.Token).ConfigureAwait(false)
                : ParseServices(await RunAsync(budget.Token, "mdns", "services").ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or SocketException or NotSupportedException or InvalidDataException or ObjectDisposedException)
        { token.ThrowIfCancellationRequested(); return []; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
    }
    public static IReadOnlyList<AndroidMdnsService> ParseServices(string text)
    {
        var services = new List<AndroidMdnsService>();
        foreach (string line in text.Split('\n'))
        {
            var fields = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3) continue;
            string type = fields[^2].TrimEnd('.').ToLowerInvariant();
            if (type.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) type = type[..^6];
            if (type is not ("_adb-tls-pairing._tcp" or ConnectType)) continue;
            string name = ServiceName(string.Join(' ', fields[..^2]), type);
            if (name.Length is 0 or > 63 || name.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase)
                || name.Contains("." + PairingType, StringComparison.OrdinalIgnoreCase)) continue;
            if (NormalizeEndpoint(fields[^1]) is { } address) services.Add(new(name, type, address));
        }
        return services;
    }
    internal static async Task<IReadOnlyList<AndroidSavedConnection>> VerifySavedConnectionsAsync(
        IReadOnlyList<AndroidSavedConnection> candidates, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (candidates.Count == 0) return [];

        var groups = candidates.GroupBy(c => AndroidDeviceIdentity.Key(c.Device), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Take(MaxAddressesPerDevice).ToArray()).ToArray();
        var reachable = await ProbeEndpointsAsync(groups.SelectMany(g => g).Select(c => c.Address), token).ConfigureAwait(false);
        return groups.Select(g => g.FirstOrDefault(c => reachable.Contains(c.Address))).OfType<AndroidSavedConnection>()
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Address, StringComparer.Ordinal).ToArray();
    }

    private static async Task<HashSet<string>> ProbeEndpointsAsync(IEnumerable<string> candidates, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var addresses = candidates.Distinct(StringComparer.Ordinal).ToArray();
        if (addresses.Length == 0) return new(StringComparer.Ordinal);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(EndpointProbeTimeout);
        var results = await Task.WhenAll(addresses.Select(address => IsEndpointReachableAsync(address, budget.Token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return addresses.Where((_, i) => results[i]).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<bool> IsEndpointReachableAsync(string address, CancellationToken token)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0) return false;
        try
        {
            // TCP only. The explicit connection still authenticates and checks the device identity.
            using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }

    internal static bool IsPairingCodeService(AndroidMdnsService service) =>
        service.Type.Equals(PairingType, StringComparison.OrdinalIgnoreCase)
        && !service.Name.StartsWith("studio-", StringComparison.OrdinalIgnoreCase)
        && !service.Name.StartsWith("ADB_WIFI_", StringComparison.OrdinalIgnoreCase);

    internal static string? PairingServiceHardwareId(AndroidMdnsService service)
    {
        if (!service.Name.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)) return null;
        int dash = service.Name.LastIndexOf('-');
        return dash > 4 ? service.Name[4..dash] : null;
    }

    internal static async Task<IReadOnlyList<AndroidMdnsService>> VerifyPairingServicesAsync(
        IReadOnlyList<AndroidMdnsService> services, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var filtered = new List<AndroidMdnsService>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in services)
        {
            if (!IsPairingCodeService(service)) continue;
            if (NormalizeEndpoint(service.Address) is not { } normalized || !seen.Add(normalized)) continue;
            filtered.Add(service with { Address = normalized });
        }
        if (filtered.Count == 0) return [];
        var reachable = await ProbeEndpointsAsync(filtered.Select(s => s.Address), token).ConfigureAwait(false);
        return filtered.Where(s => reachable.Contains(s.Address))
            .OrderBy(s => s.Address.StartsWith('['))
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static async Task<bool> ProbeIsAdbConnectPortAsync(string address, CancellationToken token)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(EndpointProbeTimeout);
        using var tcp = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        using var abort = budget.Token.Register(static state => { try { ((TcpClient)state!).Dispose(); } catch { } }, tcp);
        try
        {
            await tcp.ConnectAsync(endpoint, budget.Token).ConfigureAwait(false);
            var stream = tcp.GetStream();
            byte[] banner = "host::\0"u8.ToArray();
            byte[] packet = new byte[AdbPacketHeader.WireSize + banner.Length];
            AdbPacketHeader.Create(AdbCommands.Cnxn, AdbMuxConnection.VersionSkipChecksum, AdbMuxConnection.LocalMaxPayload, banner, computeChecksum: true)
                .WriteTo(packet.AsSpan(0, AdbPacketHeader.WireSize));
            banner.CopyTo(packet.AsSpan(AdbPacketHeader.WireSize));
            await stream.WriteAsync(packet, budget.Token).ConfigureAwait(false);
            await stream.FlushAsync(budget.Token).ConfigureAwait(false);

            byte[] reply = new byte[AdbPacketHeader.WireSize];
            int offset = 0;
            while (offset < reply.Length)
            {
                int read = await stream.ReadAsync(reply.AsMemory(offset), budget.Token).ConfigureAwait(false);
                if (read <= 0) return false;
                offset += read;
            }
            return AdbPacketHeader.TryParse(reply, out var header)
                && header.Command is AdbCommands.Stls or AdbCommands.Auth or AdbCommands.Cnxn;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> AdvertisesOtherRoleAsync(string address, string expectedType, CancellationToken token)
    {
        if (_adb == null) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(850));
        try
        {
            var native = AndroidMdnsDiscovery.DiscoverAllAsync(TimeSpan.FromMilliseconds(550), budget.Token);
            var cached = ReadConnectionServicesAsync(budget.Token, externalOnly: true);
            var fresh = (await native.ConfigureAwait(false)).Where(s => s.Address == address).ToArray();
            if (fresh.Length > 0) budget.Cancel();
            IReadOnlyList<AndroidMdnsService> previous;
            try { previous = await cached.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { previous = []; }
            return (fresh.Length > 0 ? fresh : previous).Any(s => s.Address == address && s.Type != expectedType);
        }
        catch (Exception ex) when (ex is IOException or SocketException or NetworkInformationException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        finally { budget.Cancel(); }
    }

    public Task<AndroidPairingResult> PairCodeAsync(string address, string code, CancellationToken token) =>
        PairCodeAsync(address, code, token, knownConnectAddresses: null, skipConnectGuard: false);

    internal async Task<AndroidPairingResult> PairCodeAsync(string address, string code, CancellationToken token,
        IReadOnlySet<string>? knownConnectAddresses, bool skipConnectGuard)
    {
        code = NormalizePairingCode(code) ?? throw AndroidError.WithCode(new ArgumentException("请输入手机显示的 6 位配对码。"), AndroidErrorCode.InvalidPairCode);
        return await PairWithDeadlineAsync(ValidateAddress(address), code, token, knownConnectAddresses, skipConnectGuard).ConfigureAwait(false);
    }

    private async Task<AndroidPairingResult> PairWithDeadlineAsync(string address, string code, CancellationToken token,
        IReadOnlySet<string>? knownConnectAddresses, bool skipConnectGuard)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            if (knownConnectAddresses?.Contains(address) == true ||
                !skipConnectGuard && await AdvertisesOtherRoleAsync(address, PairingType, deadline.Token).ConfigureAwait(false))
                throw AndroidError.WithCode(new IOException("这是连接端口，请用配对弹窗里的地址。"), AndroidErrorCode.PairAddressIsConnectPort);
            return await PairAsync(address, code, deadline.Token, checkConnectPortOnFailure: !skipConnectGuard).ConfigureAwait(false);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested
            && ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException("Pairing cancelled.", ex, token);
            throw AndroidError.WithCode(new TimeoutException("配对超时，请重新打开手机上的配对码窗口后重试。", ex), AndroidErrorCode.PairTimedOut);
        }
    }

    private static IOException ClassifyPairFailure(string? message, Exception? inner)
    {
        string text = message ?? inner?.Message ?? "";
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        AndroidErrorCode code;
        if (Has("wrong password") || Has("wrong pairing code") || Has("incorrect password") || Has("incorrect pairing code")
            || Has("invalid pairing code") || Has("wrong code"))
            code = AndroidErrorCode.PairWrongPassword;
        else if (inner is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut }
            || Has("timed out") || Has("timeout") || Has("10060"))
            code = AndroidErrorCode.PairTimedOut;
        else if (inner is InvalidDataException or NotSupportedException || Has("protocol") || Has("unsupported")
            || Has("unknown host service") || Has("unknown command") || Has("version mismatch"))
            code = AndroidErrorCode.PairProtocolMismatch;
        else if (inner is EndOfStreamException || Has("cancel") || Has("closed") || Has("expired")
            || Has("connection reset") || Has("connection was dropped") || Has("10054"))
            code = AndroidErrorCode.PairWindowClosed;
        else if (inner is SocketException || LooksLikeConnectUnreachable(text) || Has("failed to connect")
            || Has("unable to start pairing client") || Has("not ready") || Has("unreachable"))
            code = AndroidErrorCode.PairClientStartFailed;
        else code = AndroidErrorCode.PairFailed;
        var error = AndroidError.WithCode(new IOException(code.ToString(), inner), code);
        return Has("unable to start pairing client") ? AndroidError.WithPairHandshakeClosed(error) : error;
    }

    private static readonly Regex PairSuccess = new(
        @"\ASuccessfully\s+paired(?:[ \t]+(?:to|with)[ \t]+(?<endpoint>\S+))?(?:[ \t]+\[guid=(?<id>[a-zA-Z0-9_.:-]{1,128})\])?\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private async Task<AndroidPairingResult> PairAsync(string address, string password, CancellationToken token, bool checkConnectPortOnFailure = false)
    {
        Exception failure;
        try
        {
            string result = (await RunAsync(token, "pair", address, password).ConfigureAwait(false)).Trim();
            token.ThrowIfCancellationRequested();
            var match = PairSuccess.Match(result);
            if (match.Success && (!match.Groups["endpoint"].Success || NormalizeEndpoint(match.Groups["endpoint"].Value) == address))
                return new(address, match.Groups["id"].Success ? match.Groups["id"].Value : null);
            failure = ClassifyPairFailure(result, null);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is IOException or SocketException or InvalidDataException or NotSupportedException or TimeoutException)
        {
            failure = AndroidError.TryGetCode(ex, out _) ? ex : ClassifyPairFailure(null, ex);
        }
        if (checkConnectPortOnFailure && _probeConnectPort != null && AndroidError.IsPairHandshakeClosed(failure)
            && await _probeConnectPort(address, token).ConfigureAwait(false))
            throw AndroidError.WithCode(new IOException("这是连接端口，请用配对弹窗里的地址。", failure), AndroidErrorCode.PairAddressIsConnectPort);
        token.ThrowIfCancellationRequested();
        throw failure;
    }

    public Task<AndroidPairingResult> PairQrAsync(AndroidQrPairing qr, CancellationToken token) => PairQrAsync(qr, null, token);

    internal async Task<AndroidPairingResult> PairQrAsync(AndroidQrPairing qr, Action<string>? starting, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2), _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var discoveryLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var discovery = DiscoverAsync(PairingType, qr.ServiceName, null, null, TimeSpan.FromMinutes(2), discoveryLifetime.Token);
        bool Matches(AndroidMdnsService s) => s.Type == PairingType && MatchesPairingName(s.Name, qr.ServiceName)
            && NormalizeEndpoint(s.Address) != null;
        AndroidMdnsService? service = null;
        try
        {
            while (service == null)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var cached = ReadConnectionServicesAsync(discoveryLifetime.Token, externalOnly: true);
                if (!discovery.IsCompleted) await Task.WhenAny(discovery, cached).ConfigureAwait(false);
                if (discovery.IsCompletedSuccessfully && discovery.Result is { } fresh && Matches(fresh))
                {
                    service = fresh;
                    discoveryLifetime.Cancel();
                    try { await cached.ConfigureAwait(false); } catch (OperationCanceledException) { }
                    break;
                }
                var records = await cached.ConfigureAwait(false);
                service = records.FirstOrDefault(s => Matches(s) && !records.Any(other =>
                    other.Type == ConnectType && other.Address == s.Address));
                if (service != null) break;
                var delay = _delay(TimeSpan.FromSeconds(2), deadline.Token);
                if (!discovery.IsCompleted) await Task.WhenAny(delay, discovery).ConfigureAwait(false);
                else if (await discovery.ConfigureAwait(false) is not { } found || !Matches(found)) await delay.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (deadline.IsCancellationRequested
            && ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException("Pairing cancelled.", ex, token);
            throw AndroidError.WithCode(new TimeoutException("二维码已过期，点击重新生成；也可以使用配对码连接。", ex), AndroidErrorCode.QrExpired);
        }
        finally { discoveryLifetime.Cancel(); try { await discovery.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        token.ThrowIfCancellationRequested();
        string address = ValidateAddress(service.Address);
        starting?.Invoke(address);
        return await PairWithDeadlineAsync(address, qr.Password, token, null, skipConnectGuard: true).ConfigureAwait(false);
    }
    public static bool MatchesPairingName(string actual, string expected) => actual.Equals(expected, StringComparison.OrdinalIgnoreCase)
        || actual.StartsWith(expected + " (", StringComparison.OrdinalIgnoreCase) && actual.EndsWith(')')
            && int.TryParse(actual.AsSpan(expected.Length + 2, actual.Length - expected.Length - 3), out int suffix) && suffix >= 2;
    private static bool LooksLikeExternalTlsRejection(string text) =>
        text.Contains("failed to authenticate", StringComparison.OrdinalIgnoreCase)
        || text.Contains("bad certificate", StringComparison.OrdinalIgnoreCase)
        || text.Contains("certificate_unknown", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unknown_ca", StringComparison.OrdinalIgnoreCase)
        || text.Contains("tls handshake", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeConnectUnreachable(string text) =>
        text.Contains("cannot connect", StringComparison.OrdinalIgnoreCase)
        || text.Contains("unable to connect", StringComparison.OrdinalIgnoreCase)
        || text.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
        || text.Contains("no route to host", StringComparison.OrdinalIgnoreCase)
        || text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
        || text.Contains("10061", StringComparison.Ordinal)
        || text.Contains("10060", StringComparison.Ordinal);

    private async Task SendConnectAsync(string address, CancellationToken token)
    {
        string result;
        try
        {
            result = await RunAsync(token, "connect", address).ConfigureAwait(false);
        }
        catch (AdbTlsAuthenticationException) { throw; }
        catch (System.Security.Authentication.AuthenticationException ex)
        {
            throw new AdbTlsAuthenticationException("ADB TLS client authentication was rejected by the phone.", isExplicitAlert: true, ex);
        }
        catch (SocketException ex) when (!token.IsCancellationRequested)
        {
            throw AndroidError.WithCode(new IOException("Unable to reach the ADB connect endpoint.", ex), AndroidErrorCode.WifiEndpointUnreachable);
        }
        catch (IOException ex) when (!token.IsCancellationRequested && !AndroidError.TryGetCode(ex, out _) && LooksLikeExternalTlsRejection(ex.Message))
        {
            throw new AdbTlsAuthenticationException(ex.Message, isExplicitAlert: true, ex);
        }
        token.ThrowIfCancellationRequested();
        string reply = result.Trim();
        if (reply.StartsWith("already ", StringComparison.OrdinalIgnoreCase)) reply = reply[8..];
        if (!reply.StartsWith("connected to ", StringComparison.OrdinalIgnoreCase) || NormalizeEndpoint(reply[13..]) != address)
        {
            if (LooksLikeExternalTlsRejection(result))
                throw new AdbTlsAuthenticationException(result, isExplicitAlert: true);
            if (LooksLikeConnectUnreachable(result))
                throw AndroidError.WithCode(new IOException(result), AndroidErrorCode.WifiEndpointUnreachable);
            throw AndroidError.WithCode(new IOException("连接未完成，请填写无线调试首页的连接地址，配对端口不能用于连接。"), AndroidErrorCode.ConnectFailed);
        }
    }

    public Task<AndroidConnectionResult> ConnectAsync(string address, CancellationToken token) =>
        ConnectAsync(address, token, knownPairingAddresses: null);

    internal async Task<AndroidConnectionResult> ConnectAsync(string address, CancellationToken token, IReadOnlySet<string>? knownPairingAddresses)
    {
        address = ValidateAddress(address);
        if (knownPairingAddresses?.Contains(address) == true ||
            await AdvertisesOtherRoleAsync(address, ConnectType, token).ConfigureAwait(false))
            throw AndroidError.WithCode(new IOException("这是配对端口，请改填无线调试首页的连接地址。"), AndroidErrorCode.ConnectAddressIsPairingPort);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            try { await SendConnectAsync(address, deadline.Token).ConfigureAwait(false); }
            catch (InvalidDataException ex) when (!token.IsCancellationRequested)
            {
                throw AndroidError.WithCode(new IOException("这是配对端口，请改填无线调试首页的连接地址。", ex), AndroidErrorCode.ConnectAddressIsPairingPort);
            }
            catch (IOException ex) when (!token.IsCancellationRequested && !AndroidError.TryGetCode(ex, out _))
            {
                throw AndroidError.WithCode(new IOException("ADB handshake failed.", ex), AndroidErrorCode.WifiHandshakeFailed);
            }
            return await WaitForDeviceAsync(Host(address), address, null, null, deadline.Token, connectedToAddress: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw AndroidError.WithCode(new IOException("连接尚未就绪，请确认手机已授权，并检查无线调试首页的当前连接地址。"), AndroidErrorCode.ConnectNotReady); }
    }
    internal static string? NormalizePairedAddress(AndroidPairingResult pairing, string input)
    {
        string host = Host(pairing.Address);
        input = input.Trim();
        if (input.All(char.IsAsciiDigit)) input = host + ":" + input;
        string? endpoint = NormalizeEndpoint(input);
        return endpoint != null && Host(endpoint) == host && endpoint != pairing.Address ? endpoint : null;
    }

    internal static void CheckPairedIdentity(AndroidPairingResult pairing, AndroidDevice device)
    {
        if (device.HardwareId is { Length: > 0 } hardware && pairing.Guid is { } id &&
            id.StartsWith("adb-", StringComparison.OrdinalIgnoreCase) &&
            !MatchesGuid(id + "." + ConnectType, "adb-" + hardware))
            throw AndroidError.WithCode(new IOException("Paired device identity mismatch."), AndroidErrorCode.WifiIdentityConflict);
    }

    internal static string? PairedEndpointHint(AndroidPairingResult pairing, IReadOnlyList<AndroidPhoneProfile> profiles,
        IReadOnlyList<AndroidMdnsService> recent)
    {
        if (string.IsNullOrEmpty(pairing.Guid)) return null;
        bool SameHost(string address) => address != pairing.Address && Host(address) == Host(pairing.Address);
        var advertised = recent.Where(s => s.Type == ConnectType && MatchesGuid(s.Name + "." + ConnectType, pairing.Guid))
            .Select(s => NormalizeEndpoint(s.Address)).OfType<string>().Where(SameHost).Distinct().Take(2).ToArray();
        if (advertised.Length > 0) return advertised.Length == 1 ? advertised[0] : null;
        var saved = profiles.Where(p => p.ConnectionPolicy != AndroidConnectionPolicy.AppOnly &&
                p.LastDevice is { IsApp: false, HardwareId: { Length: > 0 } id } &&
                MatchesGuid(pairing.Guid + "." + ConnectType, "adb-" + id))
            .Select(p => p.LastWirelessAddress == null ? null : NormalizeEndpoint(p.LastWirelessAddress))
            .OfType<string>().Where(SameHost).Take(2).ToArray();
        return saved.Length == 1 ? saved[0] : null;
    }

    public Task<AndroidConnectionResult> FinishPairingAsync(AndroidPairingResult pairing, CancellationToken token) =>
        FinishPairingAsync(pairing, token, null);

    internal async Task<AndroidConnectionResult> FinishPairingAsync(AndroidPairingResult pairing, CancellationToken token,
        string? verifiedHint)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var discoveryLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        string excluded = ValidateAddress(pairing.Address);
        string host = Host(excluded);
        var discovery = DiscoverConnectionEndpointsAsync(host, pairing.Guid, null, discoveryLifetime.Token);
        var attempts = new Dictionary<string, (int Round, int Dials)>(StringComparer.Ordinal);
        var connected = new HashSet<string>(StringComparer.Ordinal);
        var services = Array.Empty<AndroidMdnsService>();
        bool checkedHint = false;
        bool Expected(AndroidMdnsService s) => s.Type == ConnectType && NormalizeEndpoint(s.Address) is { } address
            && address != excluded && (pairing.Guid is { } guid ? MatchesGuid(s.Name + "." + ConnectType, guid) : Host(address) == host);

        AndroidDevice? Ready(IReadOnlyList<AndroidDevice> devices)
        {
            foreach (var device in devices)
            {
                if (device.State != "device" || !device.IsWifi || device.IsApp) continue;
                string? endpoint = NormalizeEndpoint(device.Serial);
                if (endpoint == excluded) continue;
                if (MatchesGuid(device.Serial, pairing.Guid)
                    || endpoint != null && connected.Contains(endpoint)
                    || services.Any(s => SameServiceTransport(device.Serial, s.Name + "." + ConnectType))) return device;
            }
            return null;
        }

        try
        {
            for (int round = 0; ; ++round)
            {
                var stop = deadline.Token;
                stop.ThrowIfCancellationRequested();
                IReadOnlyList<AndroidDevice> devices;
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    read.CancelAfter(TimeSpan.FromSeconds(4));
                    try { devices = await DevicesAsync(read.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException ||
                        read.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
                    { stop.ThrowIfCancellationRequested(); devices = []; }
                }

                var ready = Ready(devices);
                if (ready == null || round == 0)
                {
                    using var query = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var cached = ReadConnectionServicesAsync(query.Token, externalOnly: true);
                    if (!discovery.IsCompleted) await Task.WhenAny(discovery, cached).ConfigureAwait(false);
                    var native = discovery.IsCompletedSuccessfully ? await discovery.ConfigureAwait(false) : [];
                    if (native.Any(Expected)) query.Cancel();
                    IReadOnlyList<AndroidMdnsService> backend;
                    try { backend = await cached.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { backend = []; }
                    services = MergeServices(native, backend).Where(Expected).ToArray();
                    // Without a GUID, a shared IP or relay cannot disambiguate different phones.
                    if (pairing.Guid == null && services.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
                        services = [];
                    ready = Ready(devices);
                }
                stop.ThrowIfCancellationRequested();
                if (ready != null)
                {
                    var result = await EnrichReadyResultAsync(new(ready, devices)
                        { WirelessAddress = AddressOfService(ready, services) }, retryMissingIdentity: true, stop).ConfigureAwait(false);
                    stop.ThrowIfCancellationRequested();
                    CheckPairedIdentity(pairing, result.Device);
                    if (result.Device.State == "device" && (result.Device.ConnectionTarget == null || result.Device.HardwareId != null))
                        return result;
                    await _delay(TimeSpan.FromMilliseconds(750), stop).ConfigureAwait(false);
                    continue;
                }

                // No advertisement after a short grace period. Only reuse a matching
                // connection endpoint if it still speaks ADB. Never probe a port range.
                if (services.Length != 0) checkedHint = true;
                if (!checkedHint && round >= 2 && verifiedHint != null && verifiedHint != excluded &&
                    _probeConnectPort != null && pairing.Guid != null)
                {
                    checkedHint = true;
                    if (await _probeConnectPort(verifiedHint, stop).ConfigureAwait(false))
                        services = [new(pairing.Guid, ConnectType, verifiedHint)];
                    stop.ThrowIfCancellationRequested();
                }
                bool sent = false;
                foreach (var service in services.OrderBy(s => Host(s.Address) != host).DistinctBy(s => s.Address).Take(MaxAddressesPerDevice))
                {
                    if (connected.Contains(service.Address) || attempts.TryGetValue(service.Address, out var last)
                        && (round - last.Round < 2 || last.Dials >= 3)) continue;
                    attempts[service.Address] = (round, last.Dials + 1);
                    using var dial = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    dial.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        await SendConnectAsync(service.Address, dial.Token).ConfigureAwait(false);
                        connected.Add(service.Address);
                        sent = true;
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException ||
                        dial.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
                    { stop.ThrowIfCancellationRequested(); }
                }
                if (sent) continue; // Observe the newly published transport before waiting or dialing again.
                if (discovery.IsCompleted && round % 2 == 1 && _discover != null)
                    discovery = DiscoverConnectionEndpointsAsync(host, pairing.Guid, null, discoveryLifetime.Token);
                var delay = _delay(RetryDelay(round), stop);
                if (discovery.IsCompleted || await Task.WhenAny(delay, discovery).ConfigureAwait(false) == delay)
                    await delay.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (deadline.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            throw AndroidError.WithCode(new IOException("配对已成功，但设备尚未连接。", ex), AndroidErrorCode.PairedButNotConnected);
        }
        finally { discoveryLifetime.Cancel(); try { await discovery.ConfigureAwait(false); } catch (OperationCanceledException) { } }
    }

    public Task<AndroidConnectionResult> ReconnectAsync(AndroidDevice device, CancellationToken token) => ReconnectAsync(device, null, token);

    internal async Task<AndroidConnectionResult> ReconnectAsync(AndroidDevice device, string? discoveredAddress, CancellationToken token,
        IReadOnlyList<AndroidDevice>? initialDevices = null, bool retryMissingIdentity = true, WirelessReconnectAttempt? attempt = null)
    {
        if (!device.IsWifi) throw AndroidError.WithCode(new InvalidOperationException("请连接 USB 并在手机确认调试授权，然后刷新设备。"), AndroidErrorCode.UsbReconnectHint);
        bool hasSavedIdentity = AndroidDeviceIdentity.StableKey(device) != null;
        string? address = null, guid = null;
        try { address = ValidateAddress(device.Serial); }
        catch (ArgumentException)
        {
            string name = ServiceName(device.Serial, ConnectType);
            if (device.Serial.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase) && name.StartsWith("adb-", StringComparison.OrdinalIgnoreCase))
            {
                int dash = name.LastIndexOf('-');
                guid = dash > 3 ? name[..dash] : name;
            }
            else if (!hasSavedIdentity && discoveredAddress == null)
                throw AndroidError.WithCode(new IOException("保存的无线地址已失效，请填写无线调试首页的当前连接地址。"), AndroidErrorCode.SavedWifiAddressExpired);
        }
        if (discoveredAddress != null) address = ValidateAddress(discoveredAddress);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20), _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        string? host = address == null ? null : Host(address);
        try
        {
            var currentDevices = initialDevices ?? await ReadReconnectDevicesAsync(deadline.Token).ConfigureAwait(false);
            if (hasSavedIdentity)
                return await ReconnectSavedDeviceAsync(device, address, guid, currentDevices, retryMissingIdentity,
                    attempt ?? new(), deadline.Token).ConfigureAwait(false);

            var ready = FindMatchingReadyDevice(currentDevices, host, address, guid, device);
            if (ready != null) return await EnrichReadyResultAsync(new(ready, currentDevices), retryMissingIdentity, deadline.Token).ConfigureAwait(false);

            bool connected = false;
            if (address != null)
            {
                using var connectProbe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                connectProbe.CancelAfter(TimeSpan.FromSeconds(3));
                try { await SendConnectAsync(address, connectProbe.Token).ConfigureAwait(false); connected = true; }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException) { /* look up the current TLS endpoint below */ }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            }

            if (!connected)
            {
                using var discoveryLifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var discovery = DiscoverConnectionEndpointsAsync(host, guid, device, discoveryLifetime.Token);
                try
                {
                    return await EnrichReadyResultAsync(await WaitForDeviceAsync(host, address, guid, device.Serial, deadline.Token, discovery).ConfigureAwait(false), retryMissingIdentity, deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    discoveryLifetime.Cancel();
                    try { await discovery.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }

            return await EnrichReadyResultAsync(await WaitForDeviceAsync(host, address, guid, device.Serial, deadline.Token, connectedToAddress: true).ConfigureAwait(false), retryMissingIdentity, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw AndroidError.WithCode(new IOException("设备未连接，请开启手机无线调试，或填写首页的当前连接地址。"),
            hasSavedIdentity ? AndroidErrorCode.WifiTransportTimeout : AndroidErrorCode.DeviceNotConnectedWifiHint); }
    }

    // Reading a missing fingerprint on a known hardware ID preserves the key used by active streams.
    private static bool ShouldRetryIdentity(AndroidDevice device, bool allowKeyChange) =>
        string.IsNullOrWhiteSpace(device.HardwareId) ? allowKeyChange : device.IdentityFingerprint == null;

    // Retry on demand. Regular scans retain the per-transport cache, including failures.
    internal async Task<AndroidConnectionResult> EnrichReadyResultAsync(AndroidConnectionResult result, bool retryMissingIdentity, CancellationToken token)
    {
        if (_adb == null) return result;
        var ready = result.Device;
        if (ShouldRetryIdentity(ready, retryMissingIdentity))
            ready = await _adb.RefreshMissingIdentityAsync(ready, token).ConfigureAwait(false);

        bool NeedsAliasProof(AndroidDevice other) => other.State == "device" && other.IsWifi != ready.IsWifi
            && ShouldRetryIdentity(other, retryMissingIdentity) && AndroidDeviceIdentity.SamePhysicalDevice(ready, other);
        if (ready == result.Device && !result.Devices.Any(NeedsAliasProof)) return result;
        var devices = await Task.WhenAll(result.Devices.Select(d => NeedsAliasProof(d)
            ? _adb.RefreshMissingIdentityAsync(d, token) : Task.FromResult(d == result.Device ? ready : d))).ConfigureAwait(false);
        return result with { Device = ready, Devices = devices };
    }

    private async Task<IReadOnlyList<AndroidDevice>> ReadReconnectDevicesAsync(CancellationToken token)
    {
        try { return await DevicesAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException) { token.ThrowIfCancellationRequested(); return []; }
    }

    private async Task<AndroidConnectionResult> ReconnectSavedDeviceAsync(AndroidDevice saved, string? savedAddress, string? guid,
        IReadOnlyList<AndroidDevice> initialDevices, bool retryMissingIdentity, WirelessReconnectAttempt progress, CancellationToken token)
    {
        string identity = AndroidDeviceIdentity.StableKey(saved)!;
        bool hasHardwareId = !string.IsNullOrWhiteSpace(saved.HardwareId);
        var checkedAddresses = new HashSet<string>(StringComparer.Ordinal);
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        static (string, string?) Instance(AndroidDevice d) => (d.Serial, d.ConnectionTarget ?? d.TransportId);
        var refreshed = new HashSet<(string, string?)>();
        var unavailable = new HashSet<(string, string?)>();
        var advertised = new HashSet<AndroidMdnsService>();
        var sentConnections = new HashSet<string>(StringComparer.Ordinal);
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool conflicting = false, unauthorized = false, confirmedTlsRejected = false;
        string? unverifiedTlsAddress = null;
        bool unverifiedTlsExplicit = false;

        bool Matches(AndroidDevice device) => device.IsWifi && device.State == "device"
            && !AndroidDeviceIdentity.ConflictingEvidence(saved, device)
            && (saved.IdentityFingerprint == null || saved.IdentityFingerprint == device.IdentityFingerprint) && (hasHardwareId
            ? string.Equals(device.HardwareId, saved.HardwareId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(AndroidDeviceIdentity.StableKey(device), identity, StringComparison.OrdinalIgnoreCase));

        async Task CheckAddressesAsync(IEnumerable<string> addresses) =>
            reachable.UnionWith(await ProbeEndpointsAsync(addresses.Where(checkedAddresses.Add), token).ConfigureAwait(false));

        async Task<AndroidConnectionResult?> ReuseAsync(IReadOnlyList<AndroidDevice> devices)
        {
            var queriedHardware = new HashSet<(string, string?)>();
            if (_adb != null)
            {
                Task<AndroidDevice> VerifyAsync(AndroidDevice candidate)
                {
                    bool missingHardware = string.IsNullOrWhiteSpace(candidate.HardwareId);
                    bool needsProof = hasHardwareId && candidate.IsWifi && missingHardware
                        || AndroidDeviceIdentity.SamePhysicalDevice(saved, candidate) && ShouldRetryIdentity(candidate, retryMissingIdentity);
                    if (candidate.State != "device" || !needsProof || !refreshed.Add(Instance(candidate)))
                        return Task.FromResult(candidate);
                    if (missingHardware) queriedHardware.Add(Instance(candidate));
                    return _adb.RefreshMissingIdentityAsync(candidate, token);
                }
                devices = await Task.WhenAll(devices.Select(VerifyAsync)).ConfigureAwait(false);
            }
            foreach (var d in devices)
            {
                if (!d.IsWifi || !(d.Serial == savedAddress || sentConnections.Contains(d.Serial) ||
                    advertised.Any(s => s.Address == d.Serial || SameServiceTransport(s.Name + "." + ConnectType, d.Serial)))) continue;
                if (d.State == "unauthorized") { unauthorized = true; rejected.Add(d.Serial); }
                if (d.State == "device" && AndroidDeviceIdentity.ConflictingEvidence(saved, d))
                { conflicting = true; rejected.Add(d.Serial); }
            }
            var matching = devices.Where(d => Matches(d) && !unavailable.Contains(Instance(d)))
                .OrderByDescending(d => d.Serial == saved.Serial)
                .Take(MaxAddressesPerDevice).ToArray();
            if (_adb == null)
                await CheckAddressesAsync(matching.Select(d => NormalizeEndpoint(d.Serial)).OfType<string>()).ConfigureAwait(false);
            AndroidDevice? picked = null;
            foreach (var live in matching)
            {
                bool usable;
                if (_adb != null)
                    usable = queriedHardware.Contains(Instance(live)) && live.HardwareId != null
                        || await ConfirmLiveTransportAsync(live, token).ConfigureAwait(false);
                else
                    usable = NormalizeEndpoint(live.Serial) is not { } endpoint || reachable.Contains(endpoint);
                if (usable) { picked ??= live; }
                else unavailable.Add(Instance(live));
            }
            if (picked == null) return null;
            var result = new AndroidConnectionResult(picked, devices.Where(d => !unavailable.Contains(Instance(d))).ToArray());
            if (NormalizeEndpoint(picked.Serial) != null) return result;
            if (AddressOfService(picked, advertised) is { } serviceAddress) return result with { WirelessAddress = serviceAddress };
            foreach (string address in sentConnections)
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                probe.CancelAfter(EndpointProbeTimeout);
                try
                {
                    string canonical = (await RunAsync(probe.Token, "-s", address, "get-serialno").ConfigureAwait(false)).Trim();
                    if (SameServiceTransport(canonical, picked.Serial)) return result with { WirelessAddress = address };
                }
                catch (Exception ex) when (ex is IOException or SocketException or NotSupportedException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            return result;
        }

        async Task<(bool Confirmed, bool ConnectedNow)> VerifyTlsRejectionAsync(string address, bool explicitAlert)
        {
            Func<string, CancellationToken, Task<bool>> probe = _probeReachable ?? IsEndpointReachableAsync;
            if (explicitAlert)
            {
                bool stillOpen = await probe(address, token).ConfigureAwait(false);
                return (stillOpen, false);
            }
            // TLS 1.3 post-handshake rejection may arrive as EOF/reset. Re-dial once after a short delay
            // to rule out the user turning off Wireless Debugging or a momentary Wi-Fi drop.
            await _delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
            if (!await probe(address, token).ConfigureAwait(false)) return (false, false);
            using var verifyBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
            verifyBudget.CancelAfter(TimeSpan.FromSeconds(2));
            ++progress.Dials;
            try
            {
                await SendConnectAsync(address, verifyBudget.Token).ConfigureAwait(false);
                sentConnections.Add(address);
                return (false, true);
            }
            catch (AdbTlsAuthenticationException)
            {
                bool stillOpen = await probe(address, token).ConfigureAwait(false);
                return (stillOpen, false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException) { return (false, false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (false, false); }
        }

        async Task<AndroidConnectionResult?> TryAddressesAsync(IEnumerable<string> candidates)
        {
            int remaining = MaxAddressesPerDevice - attempted.Count;
            var addresses = candidates.Select(NormalizeEndpoint).OfType<string>()
                .Where(a => !sentConnections.Contains(a) && !rejected.Contains(a))
                .Where(attempted.Add).Take(remaining).ToArray();
            if (addresses.Length == 0) return null;
            seen.UnionWith(addresses);
            progress.Candidates = seen.Count;
            progress.Stage = "probe";
            await CheckAddressesAsync(addresses).ConfigureAwait(false);
            foreach (string address in addresses.Where(reachable.Contains))
            {
                token.ThrowIfCancellationRequested();
                if (rejected.Contains(address)) continue;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromSeconds(2));
                progress.Stage = "connect";
                ++progress.Dials;
                try { await SendConnectAsync(address, budget.Token).ConfigureAwait(false); sentConnections.Add(address); }
                catch (AdbTlsAuthenticationException tlsEx)
                {
                    bool identityMatched = advertised.Any(s => string.Equals(NormalizeEndpoint(s.Address), address, StringComparison.Ordinal));
                    if (identityMatched)
                    {
                        var (confirmed, connectedNow) = await VerifyTlsRejectionAsync(address, tlsEx.IsExplicitAlert).ConfigureAwait(false);
                        if (connectedNow)
                        {
                            progress.Stage = "verify";
                            var recovered = await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
                            if (recovered != null) return recovered;
                            continue;
                        }
                        rejected.Add(address);
                        if (confirmed)
                        {
                            confirmedTlsRejected = true;
                            return null;
                        }
                        continue;
                    }
                    rejected.Add(address);
                    unverifiedTlsAddress = address;
                    unverifiedTlsExplicit = tlsEx.IsExplicitAlert;
                    continue;
                }
                catch (InvalidDataException) { rejected.Add(address); continue; } // A former ADB port may now serve a different protocol.
                catch (System.Security.Authentication.AuthenticationException) { rejected.Add(address); continue; }
                catch (Exception ex) when (ex is IOException or SocketException) { continue; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
                progress.Stage = "verify";
                var ready = await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
                if (ready != null) return ready;
            }
            return null;
        }

        IEnumerable<string> Remember(IReadOnlyList<AndroidMdnsService> services)
        {
            var matches = services.Where(s => AndroidDeviceIdentity.MatchesWirelessService(saved, s)).ToArray();
            advertised.UnionWith(matches);
            return matches.Select(s => s.Address);
        }

        if (await ReuseAsync(initialDevices).ConfigureAwait(false) is { } live)
        {
            if (live.Device.Serial.Contains("." + ConnectType, StringComparison.OrdinalIgnoreCase))
                return live with { WirelessAddress = AddressOfService(live.Device, await ReadConnectionServicesAsync(token).ConfigureAwait(false)) };
            return live;
        }
        // Only negative, transient evidence expires between rounds. A successful connect is never redialed.
        for (int round = 0; round < 3; ++round)
        {
            if (round > 0)
            {
                await _delay(TimeSpan.FromMilliseconds(round == 1 ? 350 : 1000), token).ConfigureAwait(false);
                attempted.Clear();
                checkedAddresses.Clear();
                reachable.Clear();
                unavailable.Clear();
                refreshed.Clear();
                if (await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false) is { } ready) return ready;
            }
            if (progress.LatestAddress is { } hint && await TryAddressesAsync([hint]).ConfigureAwait(false) is { } hinted) return hinted;
            // Keep room for newly advertised addresses even if several stale aliases were seen.
            if (round > 0 && await TryAddressesAsync(advertised.Select(s => s.Address).TakeLast(1)).ConfigureAwait(false) is { } retry) return retry;
            if (savedAddress != null && await TryAddressesAsync([savedAddress]).ConfigureAwait(false) is { } direct) return direct;

            progress.Stage = "discover";
            var native = await DiscoverConnectionEndpointsAsync(savedAddress == null ? null : Host(savedAddress), guid, saved, token).ConfigureAwait(false);
            var nativeAddresses = Remember(native);
            // An existing ADB host can establish the transport while discovery is in flight.
            if (await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false) is { } discovered) return discovered;
            if (progress.LatestAddress is { } current && await TryAddressesAsync([current]).ConfigureAwait(false) is { } incoming) return incoming;
            if (await TryAddressesAsync(nativeAddresses).ConfigureAwait(false) is { } fromMdns) return fromMdns;

            var backend = await ReadConnectionServicesAsync(token).ConfigureAwait(false);
            if (await TryAddressesAsync(Remember(backend)).ConfigureAwait(false) is { } fromBackend) return fromBackend;
            if (progress.LatestAddress is { } recent && await TryAddressesAsync([recent]).ConfigureAwait(false) is { } notified) return notified;
            if (conflicting || unauthorized || confirmedTlsRejected) break;
            // A saved IP:port may now belong to another phone. Only a matching
            // advertisement can attribute its TLS rejection to this profile.
            bool unverifiedConfirmedByMdns = unverifiedTlsAddress != null
                && advertised.Any(s => string.Equals(NormalizeEndpoint(s.Address), unverifiedTlsAddress, StringComparison.Ordinal));
            if (unverifiedConfirmedByMdns && sentConnections.Count == 0)
            {
                var (confirmed, connectedNow) = await VerifyTlsRejectionAsync(unverifiedTlsAddress!, unverifiedTlsExplicit).ConfigureAwait(false);
                if (connectedNow && await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false) is { } recovered)
                    return recovered;
                if (confirmed)
                {
                    confirmedTlsRejected = true;
                    break;
                }
            }
        }

        if (conflicting) throw AndroidError.WithCode(new IOException("Saved phone identity mismatch."), AndroidErrorCode.WifiIdentityConflict);
        if (unauthorized) throw AndroidError.WithCode(new IOException("ADB authorization required."), AndroidErrorCode.AuthorizeAdbFirst);
        if (confirmedTlsRejected)
            throw AndroidError.WithTrustConfirmed(AndroidError.WithCode(new IOException("Phone rejected ADB TLS key."), AndroidErrorCode.WifiTlsRejected));
        if (sentConnections.Count != 0)
        {
            progress.Stage = "await-device";
            for (int retry = 0; !token.IsCancellationRequested; ++retry)
            {
                await _delay(RetryDelay(retry), token).ConfigureAwait(false);
                if (progress.LatestAddress is { } hint && await TryAddressesAsync([hint]).ConfigureAwait(false) is { } result) return result;
                if (await ReuseAsync(await ReadReconnectDevicesAsync(token).ConfigureAwait(false)).ConfigureAwait(false) is { } ready) return ready;
                if (conflicting || unauthorized) throw AndroidError.WithCode(new IOException("Device verification failed."),
                    conflicting ? AndroidErrorCode.WifiIdentityConflict : AndroidErrorCode.AuthorizeAdbFirst);
            }
        }
        token.ThrowIfCancellationRequested();
        throw AndroidError.WithCode(new IOException("Saved wireless connection failed."), progress.Dials > 0 ? AndroidErrorCode.WifiHandshakeFailed
            : advertised.Count == 0 && progress.LatestAddress == null ? AndroidErrorCode.WifiServiceMissing : AndroidErrorCode.WifiEndpointUnreachable);
    }

    private async Task<bool> ConfirmLiveTransportAsync(AndroidDevice device, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(EndpointProbeTimeout);
        try
        {
            string serial = (await RunAsync(budget.Token, "-s", device.CommandTarget, "shell", "getprop", "ro.serialno").ConfigureAwait(false)).Trim();
            // Matches already verified the current Android user and fingerprint. ro.serialno has no user suffix.
            return serial.Length != 0 && AndroidDeviceIdentity.StableKey(device with { HardwareId = serial }) == AndroidDeviceIdentity.StableKey(device);
        }
        catch (Exception ex) when (ex is IOException or SocketException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }
    internal static bool MatchesGuid(string serial, string? guid)
    {
        if (guid == null) return false;
        string name = ServiceName(serial, ConnectType);
        if (name == serial || !serial.TrimEnd('.').EndsWith("." + ConnectType, StringComparison.OrdinalIgnoreCase)
            && !serial.TrimEnd('.').EndsWith("." + ConnectType + ".local", StringComparison.OrdinalIgnoreCase)) return false;
        if (!guid.StartsWith("adb-", StringComparison.OrdinalIgnoreCase)) guid = "adb-" + guid;
        return MatchesPairingName(name, guid) || name.StartsWith(guid + "-", StringComparison.OrdinalIgnoreCase);
    }
    private static AndroidDevice? FindMatchingReadyDevice(IReadOnlyList<AndroidDevice> devices, string? host, string? address,
        string? guid, AndroidDevice saved)
    {
        if (guid != null)
            return devices.FirstOrDefault(d => d.State == "device" && d.IsWifi && MatchesGuid(d.Serial, guid));
        foreach (var d in devices)
        {
            if (d.State != "device" || !d.IsWifi) continue;
            if (string.Equals(d.Serial.TrimEnd('.'), saved.Serial.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                return d;
            if (address != null && string.Equals(d.Serial.TrimEnd('.'), address, StringComparison.OrdinalIgnoreCase))
                return d;
            if (MatchesGuid(d.Serial, guid))
                return d;
            if (address == null && host != null)
            {
                try { if (Host(ValidateAddress(d.Serial)) == host) return d; }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
    private static TimeSpan RetryDelay(int attempt) => attempt switch
    {
        < 2 => TimeSpan.FromMilliseconds(150),
        < 5 => TimeSpan.FromMilliseconds(350),
        _ => TimeSpan.FromMilliseconds(750),
    };
    private async Task<AndroidConnectionResult> WaitForDeviceAsync(string? host, string? address, string? guid, string? serial, CancellationToken token,
        Task<IReadOnlyList<AndroidMdnsService>>? discovery = null, bool connectedToAddress = false)
    {
        var serials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (serial != null) serials.Add(serial.TrimEnd('.'));
        if (address != null) serials.Add(address);
        var endpoints = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var advertised = new HashSet<AndroidMdnsService>();
        string? canonicalService = null, canonicalAddress = null;
        AndroidConnectionResult Connected(AndroidDevice d, IReadOnlyList<AndroidDevice> devices) => new(d, devices)
        {
            WirelessAddress = canonicalService != null && SameServiceTransport(canonicalService, d.Serial)
                ? canonicalAddress : AddressOfService(d, advertised)
        };
        IOException? lastError = null;
        bool Matches(AndroidDevice d)
        {
            if (d.State != "device" || !d.IsWifi) return false;
            if (serials.Contains(d.Serial.TrimEnd('.')) || MatchesGuid(d.Serial, guid)
                || serials.Any(s => SameServiceTransport(s, d.Serial))) return true;
            try { return guid == null && address == null && host != null && Host(ValidateAddress(d.Serial)) == host; }
            catch (ArgumentException) { return false; }
        }
        bool MatchesService(AndroidMdnsService service) => service.Type == ConnectType
            && (connectedToAddress ? NormalizeEndpoint(service.Address) == address
                : guid != null ? MatchesGuid(service.Name + "." + ConnectType, guid) : host != null && Host(service.Address) == host);
        for (int attempt = 0; !token.IsCancellationRequested; ++attempt)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<AndroidDevice> devices;
            try { devices = await DevicesAsync(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException)
            { lastError = ex as IOException ?? new IOException(ex.Message, ex); devices = []; }
            var native = discovery?.IsCompletedSuccessfully == true ? await discovery.ConfigureAwait(false) : [];
            advertised.UnionWith(native);
            var ready = devices.FirstOrDefault(Matches);
            if (ready != null && (NormalizeEndpoint(ready.Serial) != null || attempt > 0))
                return Connected(ready, devices);
            if (attempt % 2 == 0)
            {
                try
                {
                    var backend = await ReadConnectionServicesAsync(token).ConfigureAwait(false);
                    advertised.UnionWith(backend);
                    var services = backend.Concat(native).Where(MatchesService).Distinct().ToArray();
                    foreach (var service in services) serials.Add(service.Name + "." + ConnectType);
                    ready = devices.FirstOrDefault(Matches);
                    if (ready != null && (!connectedToAddress || AddressOfService(ready, advertised) != null))
                        return Connected(ready, devices);
                    foreach (var service in services.DistinctBy(s => s.Address, StringComparer.Ordinal))
                    {
                        if (ready != null || connectedToAddress) break;
                        if (endpoints.TryGetValue(service.Address, out int previous) && attempt - previous < 4) continue;
                        endpoints[service.Address] = attempt;
                        try { await SendConnectAsync(service.Address, token).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
                        { lastError = ex as IOException ?? new IOException(ex.Message, ex); continue; }
                        address = service.Address;
                        serials.Add(service.Address);
                    }
                }
                catch (IOException ex) { lastError = ex; }
                if (address != null)
                {
                    try
                    {
                        string canonical = (await RunAsync(token, "-s", address, "get-serialno").ConfigureAwait(false)).Trim();
                        canonicalService = canonical;
                        canonicalAddress = address;
                        serials.Add(canonical.TrimEnd('.'));
                        ready = devices.FirstOrDefault(Matches);
                        if (ready != null) return Connected(ready, devices);
                    }
                    catch (Exception ex) when (ex is IOException or SocketException or NotSupportedException)
                    { lastError = ex as IOException ?? new IOException(ex.Message, ex); }
                }
                if (ready != null) return Connected(ready, devices);
            }
            if (!token.IsCancellationRequested)
            {
                var delay = _delay(RetryDelay(attempt), token);
                if (discovery is { IsCompleted: false })
                {
                    if (await Task.WhenAny(delay, discovery).ConfigureAwait(false) == delay)
                        await delay.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                else
                {
                    await delay.ConfigureAwait(false);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        throw AndroidError.WithCode(new IOException("设备尚未就绪，请在手机确认调试授权；已配对时可填写无线调试首页的连接地址，无需重新配对。", lastError), AndroidErrorCode.DeviceNotReadyConfirmAuth);
    }

    public static string PairingFingerprint(string publicKey)
    {
        string encoded = publicKey.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            ?? throw AndroidError.WithCode(new InvalidDataException("缺少电脑的 ADB 公钥。"), AndroidErrorCode.MissingAdbPublicKey);
        byte[] key;
        try { key = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw AndroidError.WithCode(new InvalidDataException("电脑的 ADB 公钥格式不正确。"), AndroidErrorCode.InvalidAdbPublicKey); }
        if (key.Length is < 64 or > 8192) throw AndroidError.WithCode(new InvalidDataException("电脑的 ADB 公钥格式不正确。"), AndroidErrorCode.InvalidAdbPublicKey);
        // Android's paired-device identifier is MD5 of its binary public key; this is not an authentication hash.
        return string.Join(':', MD5.HashData(key).Select(b => b.ToString("X2")));
    }
    public async Task UnpairAsync(AndroidDevice device, CancellationToken token, Func<Task>? beforeUnpair = null)
    {
        var adb = _adb ?? throw new InvalidOperationException("Unpairing requires the bundled ADB runtime.");
        if (device.State != "device") throw AndroidError.WithCode(new IOException("手机未连接，请先重连，或在手机无线调试中移除此电脑。"), AndroidErrorCode.UnpairPhoneOffline);
        // The caller's cleanup callback may own UI resources; retain its context until it runs.
        var (boundAdb, fingerprint) = await adb.BindPairingIdentityAsync(token, device);
        await adb.PrepareRuntimeAsync("audio", token);
        adb.ValidateCatalog();
        token.ThrowIfCancellationRequested();
        if (beforeUnpair != null) await beforeUnpair();
        token.ThrowIfCancellationRequested();
        adb = boundAdb;
        string remote = "/data/local/tmp/sonicroute-pairing-" + Guid.NewGuid().ToString("N") + ".jar";
        try
        {
            await adb.RunAsync(token, "-s", device.CommandTarget, "push", adb.CatalogFile, remote).ConfigureAwait(false);
            string result;
            try { result = await adb.RunAsync(token, "-s", device.CommandTarget, "shell", "CLASSPATH=" + remote, "app_process", "/",
                "org.sonicroute.android.PairingControl", fingerprint, remote).ConfigureAwait(false); }
            catch (IOException ex) when (ex.Message.Contains("SR_UNPAIR_REQUESTED", StringComparison.Ordinal)) { return; }
            if (!result.Contains("SR_UNPAIR_REQUESTED", StringComparison.Ordinal) && !result.Contains("SR_UNPAIR_NOT_PAIRED", StringComparison.Ordinal))
                throw AndroidError.WithCode(new IOException("手机未确认取消配对，请在无线调试中移除此电脑。"), AndroidErrorCode.UnpairNotConfirmed);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await adb.RunAsync(cleanup.Token, "-s", device.CommandTarget, "shell", "rm", "-f", remote).ConfigureAwait(false); }
            catch (IOException) { } catch (OperationCanceledException) { }
        }
    }

    public async Task DisconnectAsync(AndroidDevice device, CancellationToken token)
    {
        if (!device.IsWifi) throw AndroidError.WithCode(new InvalidOperationException("USB 连接请拔出数据线；已停止此手机的接收。"), AndroidErrorCode.UsbDisconnectHint);
        if (_adb != null && device.ConnectionTarget != null && AdbTransportTarget.TryParse(device.ConnectionTarget, out bool direct, out _))
        {
            // Shared ADB only provides address-wide disconnect. The host already
            // revoked this app's sessions; only release a transport we own.
            if (direct) await RunAsync(token, "disconnect", device.CommandTarget).ConfigureAwait(false);
            return;
        }
        await RunAsync(token, "disconnect", device.Serial).ConfigureAwait(false);
    }
}
