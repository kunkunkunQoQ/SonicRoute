# Windows Link private relay

Run this **optional** relay on a server reachable by both Windows PCs when the PCs cannot reach each other directly. Both PCs make outbound TCP connections; neither PC needs an inbound port-forward. This is relay forwarding, not direct peer-to-peer hole punching. Ordinary LAN use does not require a relay.

The relay only joins two reciprocal Windows Link connections with a shared deployment secret. It does not discover PCs, pair them, dial a requested IP/port, expose a SOCKS proxy, or terminate the inner Windows Link TLS session. Pair your own PCs and retain both original device identities. File operations still use Windows Link's regular checks and independent data connections.

## Set up a private server

Requirements: Python **3.11+** (no pip dependencies), a DNS name pointing to your server, a TLS certificate chain valid for that name, and its private key. Use a certificate trusted by both Windows installations. A private CA is possible if you administer both PCs and have already verified the CA out of band. Never disable certificate or hostname validation.

1. Provision a dedicated 32-byte random secret into a private file. On Unix:

   ```sh
   umask 077
   python3 -c 'import secrets; print(secrets.token_hex(32))' > relay.secret
   ```

   Transfer the resulting 64 hex digits to the two authorized PCs privately. Do not put them in Git, support logs, screenshots, public invitation links, or command-line arguments.
2. Start the server under an unprivileged service account with read access only to the required files:

   ```sh
   python3 relay.py --bind 0.0.0.0 --port 41443 \
     --cert /path/to/fullchain.pem --key /path/to/privkey.pem --secret-file /path/to/relay.secret
   ```

   The default bind is **127.0.0.1**. The explicit bind above exposes the relay on all IPv4 interfaces: select a specific server address instead where possible. The bind value is numeric and IPv6 is also supported. Only permit TCP to the chosen port on the relay host; no UDP discovery or Windows PC listener ports need to be published. If using a reverse proxy, use **TCP passthrough** to this TLS service, not an HTTP proxy.
3. On both Full PCs, open **Devices → Connect devices → Windows** and turn on Windows Link. Pair on the same LAN using **Find PCs** and confirm the matching eight digits on both PCs. LAN-only users can stop here.
4. On both PCs, open **Internet relay (optional)** and save the same relay address (for example, `relay.example.com:41443`) and 64-digit hex key. Do this once, not on every connection. Paired PCs reconnect automatically unless you disconnect manually. Their status shows **Direct (LAN)** or **Via relay** for the current connection. Windows Link prefers a direct route on the next connection when the PC is reachable on the LAN; it does not interrupt a healthy relay session to switch routes.

Changing or removing the relay settings restarts Windows Link and interrupts active links. Restart the relay service after certificate renewal or secret rotation; update both PCs if the secret changes. Stop the relay service and remove the server firewall rule to withdraw it.

## What the operator can see

The outer TLS connection authenticates the relay to each PC and protects the deployment secret in transit. Windows Link performs its separate mutually authenticated TLS handshake inside that pipe: the relay does **not** authenticate either Windows peer on behalf of the other. The operator can see PC source IPs, claimed public-key fingerprints, traffic size/timing and connection lifetime, but doesn't receive plaintext audio, files or pairing secrets. The client stores the relay token in its SonicRoute app-data file, `windows-link.json`; protect access to this file and do not distribute it or its backups. Treat the relay secret like a password: someone with it can consume relay capacity or interfere with rendezvous even though it does not authenticate them as a paired PC. Use separate deployments for unrelated trust groups.

## Protocol and limits

After validating the relay TLS certificate, each PC sends a 101-byte header with no delimiters: `WLR1`, role byte (1=dial, 2=listen), own fingerprint (32 bytes), target fingerprint (32 bytes), deployment secret (32 bytes). The relay pairs a dial only with a listen that supplies the reverse pair of IDs. Each receives a single byte `01` hex, followed by the normal Windows Link connection bytes. File and control streams use independent rendezvous; no multiplexing changes the payload. On rejection or dial timeout the relay closes the socket without disclosing whether a peer is online. A valid passive listener whose lease expires normally receives byte 02 hex before closure and immediately renews; other failures back off.

Defaults: 5 seconds for TLS and 5 seconds for the header, 20 seconds to meet a reciprocal connection, 15 minutes of **bidirectional inactivity** before closing an established pair, 128 sockets total, 48 per source IP and 8 waiting per directed role/peer pair. The total and per-IP socket bounds include handshakes. Relayed control sessions send an encrypted heartbeat every 30 seconds, including during file-only transfers. A genuinely inactive lane closes after 15 minutes. The service does not persist activity or content and prints no per-connection secrets. As with any publicly reachable listener, use normal OS and hosting-provider resource controls; application limits do not prevent network-level denial of service.

## Local checks

```sh
python3 -m unittest -v test_relay
```

Tests require the OpenSSL CLI solely to generate a temporary localhost certificate. They use real local TLS sockets, not a public server.

For C# transport tests on Linux with .NET 10, run `sh tools/windows-link-relay/transport-tests/run.sh` from the repository root.
