using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace SonicRoute.AndroidAudio;

public static partial class AndroidMdnsDiscovery
{
    private const int HotspotPort = 41077;

    private static bool PrivateV4(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    private static HashSet<(IPAddress, IPAddress)> HotspotGateways()
    {
        HashSet<(IPAddress, IPAddress)> result = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 || IsLikelyVirtualOrTunnel(nic)) continue;
                var properties = nic.GetIPProperties();
                foreach (var gateway in properties.GatewayAddresses.Select(g => g.Address).Where(PrivateV4))
                foreach (var unicast in properties.UnicastAddresses)
                    if (PrivateV4(unicast.Address) && !gateway.Equals(unicast.Address) &&
                        IsSameSubnet(unicast.Address, unicast.IPv4Mask, gateway)) result.Add((unicast.Address, gateway));
            }
        }
        catch (NetworkInformationException) { } // Interfaces can disappear during a handover.
        return result;
    }

    private static async Task QueryHotspotAsync(IPAddress local, IPAddress gateway,
        Func<AndroidMdnsService, IPAddress, bool> publish, CancellationToken token)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(local, 0));
            await socket.ConnectAsync(new IPEndPoint(gateway, HotspotPort), token).ConfigureAwait(false);
            string nonce = Guid.NewGuid().ToString("N");
            byte[] query = Encoding.ASCII.GetBytes("SRAP-H1?" + nonce + new string('.', 32));
            await socket.SendAsync(query, SocketFlags.None, token).ConfigureAwait(false);
            byte[] buffer = new byte[128];
            int count = await socket.ReceiveAsync(buffer, SocketFlags.None, token).ConfigureAwait(false);
            if (ParseHotspot(Encoding.ASCII.GetString(buffer, 0, count), nonce, gateway) is { } service)
                publish(service, gateway);
        }
        catch (SocketException) { } // No responder; normal DNS-SD remains available.
    }

    internal static AndroidMdnsService? ParseHotspot(string text, string nonce, IPAddress gateway)
    {
        var fields = text.Split(':');
        if (fields.Length != 4 || fields[0] != "SRAP-H1!" + nonce || fields[1].Length != 16 || !LowerHex(fields[1]) ||
            fields[3] is not ("0" or "1") || !ushort.TryParse(fields[2], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) || port == 0 || !PrivateV4(gateway)) return null;
        return new("sr-" + fields[1][..8], AppType, new IPEndPoint(gateway, port).ToString())
            { App = new(fields[1], fields[3] == "1") };
    }

    internal static AndroidMdnsService? ManualApp(string text) =>
        IPEndPoint.TryParse(text.Trim(), out var endpoint) && PrivateV4(endpoint.Address) && endpoint.Port > 0 &&
        endpoint.ToString() == text.Trim()
            ? new("SonicRoute", AppType, endpoint.ToString()) { App = new("manual", true) } : null;
}
