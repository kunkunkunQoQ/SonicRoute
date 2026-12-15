# Windows Link private relay

Run this **optional** relay on a server reachable by both Windows PCs when the PCs cannot reach each other directly. Both PCs make outbound TCP connections; neither PC needs an inbound port-forward. This is relay forwarding, not direct peer-to-peer hole punching. Ordinary LAN use does not require a relay.

The relay only joins two reciprocal Windows Link connections with a shared deployment secret. It does not discover PCs, pair them, dial a requested IP/port, expose a SOCKS proxy, or terminate the inner Windows Link TLS session. Pair your own PCs and retain both original device identities. File operations still use Windows Link's regular checks and independent data connections.

## Quick start (no domain or CA certificate required)

Requirements: Python **3.11+** (no pip dependencies) and the `openssl` CLI for auto-generating a self-signed TLS certificate.

1. Start the relay on your server (replace `203.0.113.10` with your server's public IP or hostname):

   ```sh
   python3 relay.py --init --public-host 203.0.113.10
   ```

   On first run, `--init` creates `./relay-data/` containing a random 22-character secret (`relay.secret`) and a 10-year self-signed EC P-256 certificate (`cert.pem`, `key.pem`), binds `0.0.0.0:41443`, and prints a single-line connection string:

   ```text
   sr-relay://203.0.113.10:41443?fp=<64-hex-cert-sha256>#<secret>
   ```

   Permit inbound TCP on port `41443` (or your chosen `--port`). Use `--show-link --data-dir ./relay-data --public-host 203.0.113.10` later if you need to print the connection string again.

2. Pair both Full PCs once on the same LAN (**Devices → Connect devices → Windows → Find PCs**).
3. On **one** PC, open **Name & relay**, click **Paste link** (or paste the `sr-relay://...` string straight into the address box), optionally click **Test** to verify reachability, certificate pin and key, then click **Save relay**.
4. Click **Sync to connected PCs** to push the relay configuration over the existing encrypted LAN link to your other PC (confirm once on the other PC) — or paste the same `sr-relay://...` link there directly.

> When a connection string carries `?fp=<sha256>`, Windows Link strictly pins that exact 256-bit leaf certificate fingerprint instead of relying on a public CA, so raw IP addresses work safely without buying a domain.

## Custom domain & CA certificate (optional)

If you already have a DNS name and a CA-trusted certificate (such as Let's Encrypt):

1. Save either a passphrase (8–256 characters) or a 64-digit hex key into a private file (or pass `SONICROUTE_RELAY_SECRET` via environment variable):

   ```sh
   umask 077
   printf '%s\n' 'my-home-relay-passphrase' > relay.secret
   ```

2. Start the server under an unprivileged service account:

   ```sh
   python3 relay.py --bind 0.0.0.0 --port 41443 \
     --cert /path/to/fullchain.pem --key /path/to/privkey.pem \
     --secret-file /path/to/relay.secret --public-host relay.example.com --print-link
   ```

   `relay.py` automatically reloads `--cert` and `--key` when renewed on disk (checked lazily on new connections at most once every 30 seconds), so certificate renewal does not require a restart.

3. In SonicRoute you can paste the printed `sr-relay://relay.example.com:41443#<secret>` link, or manually enter `relay.example.com` (default port `41443` may be omitted) and your passphrase/key.

Changing or removing relay settings hot-reloads only the relay transport without interrupting active direct LAN sessions.

## What the operator can see

The outer TLS connection authenticates the relay to each PC (via system CA or pinned `?fp=` SHA-256 certificate fingerprint) and protects the deployment secret in transit. Windows Link performs its separate mutually authenticated TLS handshake inside that pipe: the relay does **not** authenticate either Windows peer on behalf of the other. The operator can see PC source IPs, claimed public-key fingerprints, traffic size/timing and connection lifetime, but doesn't receive plaintext audio, files or pairing secrets. The client stores the relay token in its SonicRoute app-data file, `windows-link.json`; protect access to this file and do not distribute it or its backups. Treat the relay secret like a password: someone with it can consume relay capacity or interfere with rendezvous even though it does not authenticate them as a paired PC.

## Protocol and limits

After validating the relay TLS certificate, each PC sends a 101-byte header with no delimiters: `WLR1`, role byte (`1`=dial, `2`=listen, `3`=probe), own fingerprint (32 bytes), target fingerprint (32 bytes), wire secret (32 bytes). A legacy 64-digit hex secret is decoded directly to 32 bytes; any other 8–256 character passphrase is derived deterministically as `SHA-256("SonicRoute-WLR1-Secret\0" || UTF-8(passphrase))`.

For `role=3` (probe), a valid secret receives `01` hex immediately and closes so the client can verify reachability, TLS trust/pin, and key validity in one round trip. For `role=1/2`, the relay pairs a dial only with a listen that supplies the reverse pair of IDs, sends `01` hex to both, and forwards bytes transparently. File and control streams use independent rendezvous. On rejection or dial timeout the relay closes the socket without disclosing whether a peer is online. A valid passive listener whose lease expires normally receives byte `02` hex before closure and immediately renews; other failures back off.

Defaults: 5 seconds for TLS and 5 seconds for the header, 20 seconds to meet a reciprocal connection, 15 minutes of **bidirectional inactivity** before closing an established pair, 128 sockets total, 48 per source IP and 8 waiting per directed role/peer pair. Relayed control sessions send an encrypted heartbeat every 30 seconds, including during file-only transfers. A genuinely inactive lane closes after 15 minutes.

## Local checks

```sh
python3 -m unittest -v test_relay
```

Tests require the OpenSSL CLI solely to generate temporary localhost certificates. They use real local TLS sockets, not a public server.

For C# transport tests on Linux with .NET 10, run `sh tools/windows-link-relay/transport-tests/run.sh` from the repository root.
