#!/usr/bin/env python3
"""A private, self-hosted byte relay for SonicRoute Windows Link. Python 3.11+."""
import argparse
import asyncio
from collections import Counter
from contextlib import suppress
from dataclasses import dataclass, field
import hashlib
import hmac
import ipaddress
import os
from pathlib import Path
import secrets
import shutil
import socket
import ssl
import subprocess
import time
import unicodedata
import urllib.parse

HEADER = 101
DIAL, LISTEN, PROBE = 1, 2, 3
ACK = b"\x01"
LEASE_EXPIRED = b"\x02"
SECRET_DERIVATION_PREFIX = b"SonicRoute-WLR1-Secret\x00"
MIN_SECRET_LENGTH = 8
MAX_SECRET_LENGTH = 256
HEX_DIGITS = frozenset("0123456789ABCDEFabcdef")


def is_legacy_hex_secret(raw: str) -> bool:
    return len(raw) == 64 and all(c in HEX_DIGITS for c in raw)


def validate_secret_text(raw: str) -> str:
    text = raw.strip()
    if not (MIN_SECRET_LENGTH <= len(text) <= MAX_SECRET_LENGTH):
        raise ValueError(f"relay key must be {MIN_SECRET_LENGTH} to {MAX_SECRET_LENGTH} characters")
    if any(unicodedata.category(c) in ("Cc", "Cf") for c in text):
        raise ValueError("relay key must not contain control or format characters")
    return text


def derive_secret(raw: str) -> bytes:
    text = validate_secret_text(raw)
    if is_legacy_hex_secret(text):
        return bytes.fromhex(text)
    return hashlib.sha256(SECRET_DERIVATION_PREFIX + text.encode("utf-8")).digest()


def cert_sha256_hex(cert_path: Path) -> str:
    pem = cert_path.read_text(encoding="ascii")
    begin = "-----BEGIN CERTIFICATE-----"
    end = "-----END CERTIFICATE-----"
    start = pem.find(begin)
    finish = pem.find(end, start if start >= 0 else 0)
    if start < 0 or finish < 0:
        raise ValueError(f"no PEM certificate found in {cert_path}")
    first_cert = pem[start:finish + len(end)]
    der = ssl.PEM_cert_to_DER_cert(first_cert)
    return hashlib.sha256(der).hexdigest().upper()


def format_connection_uri(host: str, port: int, secret_text: str, cert_fp: str | None = None) -> str:
    host = host.strip()
    if host.startswith("[") and host.endswith("]"):
        formatted_host = host
    else:
        try:
            ip = ipaddress.ip_address(host)
            formatted_host = f"[{ip}]" if ip.version == 6 else str(ip)
        except ValueError:
            formatted_host = host
    fp_query = f"?fp={cert_fp.upper()}" if cert_fp else ""
    encoded_secret = urllib.parse.quote(validate_secret_text(secret_text), safe="-_.~")
    return f"sr-relay://{formatted_host}:{port}{fp_query}#{encoded_secret}"


def write_private_text(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    with suppress(OSError):
        os.chmod(path, 0o600)


def ensure_self_signed_cert(cert_path: Path, key_path: Path, public_host: str | None) -> None:
    if cert_path.exists() and key_path.exists():
        return
    openssl = shutil.which("openssl")
    if not openssl:
        raise RuntimeError(
            "openssl CLI is required to generate a self-signed certificate. "
            "Install OpenSSL or supply --cert and --key."
        )
    cert_path.parent.mkdir(parents=True, exist_ok=True)
    key_path.parent.mkdir(parents=True, exist_ok=True)
    cn = "SonicRoute Relay"
    san = "DNS:localhost"
    if public_host:
        host = public_host.strip().strip("[]")
        try:
            ip = ipaddress.ip_address(host)
            cn = str(ip)
            san = f"IP:{ip}"
        except ValueError:
            cn = host
            san = f"DNS:{host}"
    base = [
        openssl, "req", "-x509", "-nodes", "-days", "3650",
        "-subj", f"/CN={cn}", "-addext", f"subjectAltName={san}",
        "-keyout", str(key_path), "-out", str(cert_path),
    ]
    ec_cmd = [*base[:3], "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", *base[3:]]
    result = subprocess.run(ec_cmd, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    if result.returncode != 0:
        rsa_cmd = [*base[:3], "-newkey", "rsa:2048", *base[3:]]
        subprocess.run(rsa_cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    with suppress(OSError):
        os.chmod(key_path, 0o600)


class ReloadingTlsContext:
    """Lazily reloads cert/key when renewed on disk (checked at most once every 30s on new connections)."""

    def __init__(self, cert_path: Path, key_path: Path, check_interval: float = 30.0):
        self.cert_path = Path(cert_path)
        self.key_path = Path(key_path)
        self.check_interval = check_interval
        self._stamp = self._read_stamp()
        self._context = server_context(self.cert_path, self.key_path)
        self._last_check = time.monotonic()

    def _read_stamp(self):
        c = self.cert_path.stat()
        k = self.key_path.stat()
        return (c.st_mtime_ns, c.st_size, k.st_mtime_ns, k.st_size)

    def current(self) -> ssl.SSLContext:
        now = time.monotonic()
        if now - self._last_check < self.check_interval:
            return self._context
        self._last_check = now
        try:
            stamp = self._read_stamp()
            if stamp != self._stamp:
                self._context = server_context(self.cert_path, self.key_path)
                self._stamp = stamp
        except (OSError, ssl.SSLError):
            pass  # keep the previous valid context if files are mid-renewal
        return self._context


@dataclass(eq=False)
class Slot:
    reader: asyncio.StreamReader
    writer: asyncio.StreamWriter
    matched: asyncio.Event = field(default_factory=asyncio.Event)
    finished: asyncio.Event = field(default_factory=asyncio.Event)


class Relay:
    def __init__(self, secret, *, max_clients=128, per_ip=48, per_key=8,
                 wait_seconds=20, idle_seconds=900, bad_secret_delay=0.15):
        if len(secret) != 32:
            raise ValueError("expected a 32-byte relay secret")
        self.secret = secret
        self.max_clients, self.per_ip, self.per_key = max_clients, per_ip, per_key
        self.wait_seconds, self.idle_seconds = wait_seconds, idle_seconds
        self.bad_secret_delay = bad_secret_delay
        self.pending = {}
        self.clients = set()
        self.ips = Counter()

    async def bridge(self, a, b):
        loop = asyncio.get_running_loop()
        last = loop.time()

        async def pump(src, dst):
            nonlocal last
            while data := await src.reader.read(32768):
                dst.writer.write(data)
                await dst.writer.drain()
                last = loop.time()

        async def idle():
            while True:
                remaining = last + self.idle_seconds - loop.time()
                if remaining <= 0:
                    return
                await asyncio.sleep(remaining)

        tasks = []
        try:
            # Queue both acknowledgements *before* either pump can send inner TLS.
            for end in (a, b):
                end.writer.write(ACK)
            tasks = [asyncio.create_task(pump(a, b)), asyncio.create_task(pump(b, a)),
                     asyncio.create_task(idle())]
            await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
            for end in (a, b):
                end.writer.close()
                end.finished.set()

    async def exchange(self, reader, writer):
        hello = await asyncio.wait_for(reader.readexactly(HEADER), 5)
        role, own, target = hello[4], hello[5:37], hello[37:69]
        if hello[:4] != b"WLR1" or not hmac.compare_digest(self.secret, hello[69:]):
            if self.bad_secret_delay > 0:
                await asyncio.sleep(self.bad_secret_delay)
            return  # same behavior for all refusals: close; no peer directory
        if own == target or not any(own) or not any(target):
            return
        if role == PROBE:
            writer.write(ACK)
            await writer.drain()
            return
        if role not in (DIAL, LISTEN):
            return
        key = (role, own, target)
        opposite = (3 - role, target, own)
        slot = Slot(reader, writer)
        candidates = self.pending.get(opposite)
        while candidates:
            candidate = candidates.pop(0)
            if not candidates:
                del self.pending[opposite]
            if candidate.reader.at_eof() or candidate.writer.is_closing():
                continue
            candidate.matched.set()
            await self.bridge(candidate, slot)
            return

        queue = self.pending.setdefault(key, [])
        if len(queue) >= self.per_key:
            return
        queue.append(slot)
        try:
            try:
                await asyncio.wait_for(slot.matched.wait(), self.wait_seconds)
            except TimeoutError:
                # A simultaneous match wins over timer expiry; only remove an unmatched
                # slot before sending a renewal marker (never inject it into a matched TLS pipe).
                if not slot.matched.is_set():
                    if slot in queue:
                        queue.remove(slot)
                        if not queue and self.pending.get(key) is queue:
                            del self.pending[key]
                    if role == LISTEN:
                        writer.write(LEASE_EXPIRED)
                        await writer.drain()
                    return
            await slot.finished.wait()
        finally:
            if slot in queue:
                queue.remove(slot)
                if not queue and self.pending.get(key) is queue:
                    del self.pending[key]

    async def client(self, sock, context):
        loop = asyncio.get_running_loop()
        writer = None
        try:
            tls_ctx = context.current() if isinstance(context, ReloadingTlsContext) else context
            reader = asyncio.StreamReader(limit=65536)
            protocol = asyncio.StreamReaderProtocol(reader)
            transport, _ = await loop.connect_accepted_socket(
                lambda: protocol, sock, ssl=tls_ctx,
                ssl_handshake_timeout=5, ssl_shutdown_timeout=2)
            writer = asyncio.StreamWriter(transport, protocol, reader, loop)
            await self.exchange(reader, writer)
        except (OSError, TimeoutError, asyncio.IncompleteReadError):
            pass  # no token, fingerprints or application data in logs
        finally:
            if writer is None:
                sock.close()
            else:
                writer.close()
                with suppress(OSError, TimeoutError):
                    await asyncio.wait_for(writer.wait_closed(), 3)

    async def serve(self, listener, context):
        """Cap raw accepted sockets *before* allocating a TLS handshake."""
        loop = asyncio.get_running_loop()
        try:
            while True:
                sock, addr = await loop.sock_accept(listener)
                ip = addr[0]
                if len(self.clients) >= self.max_clients or self.ips[ip] >= self.per_ip:
                    sock.close()
                    continue
                self.ips[ip] += 1
                task = asyncio.create_task(self.client(sock, context))
                self.clients.add(task)

                def done(finished, ip=ip):
                    self.clients.discard(finished)
                    self.ips[ip] -= 1
                    if self.ips[ip] == 0:
                        del self.ips[ip]
                task.add_done_callback(done)
        finally:
            listener.close()
            tasks = list(self.clients)
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)


def make_listener(host, port):
    ip = ipaddress.ip_address(host)
    family = socket.AF_INET6 if ip.version == 6 else socket.AF_INET
    sock = socket.socket(family, socket.SOCK_STREAM)
    try:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind((str(ip), port))
        sock.listen(128)
        sock.setblocking(False)
        return sock
    except BaseException:
        sock.close()
        raise


def server_context(cert, key):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.load_cert_chain(cert, key)
    return context


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--init", action="store_true",
                        help="auto-create secret (and self-signed cert if --cert/--key omitted) in --data-dir and print sr-relay:// link")
    parser.add_argument("--data-dir", type=Path,
                        help="directory for auto-managed relay.secret, cert.pem and key.pem (default ./relay-data with --init)")
    parser.add_argument("--public-host",
                        help="public IP or domain for the printed sr-relay:// link and self-signed cert SAN")
    parser.add_argument("--bind", default=None, help="numeric bind address (default 0.0.0.0 with --init, else 127.0.0.1)")
    parser.add_argument("--port", type=int, default=41443)
    parser.add_argument("--cert", type=Path, help="PEM certificate chain for the relay host")
    parser.add_argument("--key", type=Path, help="PEM private key")
    parser.add_argument("--secret-file", type=Path,
                        help="file containing a relay passphrase (8-256 chars) or 64-digit hex key; or set SONICROUTE_RELAY_SECRET")
    parser.add_argument("--pin-cert", action="store_true",
                        help="include certificate SHA-256 fingerprint (?fp=...) in printed sr-relay:// link")
    parser.add_argument("--print-link", action="store_true",
                        help="print the ready-to-paste sr-relay:// connection string on startup")
    parser.add_argument("--show-link", action="store_true",
                        help="print the sr-relay:// connection string and exit without listening")
    args = parser.parse_args()

    if not 1 <= args.port <= 65535:
        parser.error("--port must be between 1 and 65535")

    data_dir = args.data_dir or (Path("relay-data") if args.init else None)
    if args.bind is None:
        args.bind = "0.0.0.0" if args.init else "127.0.0.1"

    secret_file = args.secret_file or (data_dir / "relay.secret" if data_dir else None)
    secret_text = None
    if secret_file is not None:
        if secret_file.exists():
            secret_text = secret_file.read_text(encoding="utf-8")
        elif args.init:
            secret_text = secrets.token_urlsafe(16)
            write_private_text(secret_file, secret_text + "\n")
        else:
            parser.error(f"secret file does not exist: {secret_file}")
    elif os.environ.get("SONICROUTE_RELAY_SECRET"):
        secret_text = os.environ["SONICROUTE_RELAY_SECRET"]
    else:
        parser.error("supply --secret-file, SONICROUTE_RELAY_SECRET, or --init")

    try:
        secret_text = validate_secret_text(secret_text)
        wire_secret = derive_secret(secret_text)
    except ValueError as err:
        parser.error(str(err))

    using_self_signed = False
    cert_path, key_path = args.cert, args.key
    if bool(cert_path) != bool(key_path):
        parser.error("--cert and --key must be provided together")
    if cert_path is None:
        if data_dir is not None:
            cert_path = data_dir / "cert.pem"
            key_path = data_dir / "key.pem"
            using_self_signed = True
            if args.init:
                try:
                    ensure_self_signed_cert(cert_path, key_path, args.public_host)
                except (RuntimeError, subprocess.CalledProcessError) as err:
                    parser.error(str(err))
            elif not (cert_path.exists() and key_path.exists()):
                parser.error(f"missing certificate files in {data_dir}; run once with --init or supply --cert/--key")
        else:
            parser.error("supply --cert and --key, or use --init for an auto-generated self-signed certificate")

    include_fp = using_self_signed or args.pin_cert
    cert_fp = cert_sha256_hex(cert_path) if include_fp else None
    if args.init or args.print_link or args.show_link:
        host_display = args.public_host or ("<YOUR-SERVER-IP-OR-DOMAIN>" if args.bind in ("0.0.0.0", "::") else args.bind)
        uri = format_connection_uri(host_display, args.port, secret_text, cert_fp)
        print(f"SonicRoute Windows Link relay connection string (paste in SonicRoute):\n  {uri}")
        if args.show_link:
            return

    relay = Relay(wire_secret)
    context = ReloadingTlsContext(cert_path, key_path)
    listener = make_listener(args.bind, args.port)
    if args.init or args.print_link:
        print(f"Listening on {args.bind}:{args.port} (TLS certificate {'pinned' if include_fp else 'system CA'})", flush=True)
    try:
        asyncio.run(relay.serve(listener, context))
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
