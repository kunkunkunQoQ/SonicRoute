#!/usr/bin/env python3
"""A private, self-hosted byte relay for SonicRoute Windows Link. Python 3.11+."""
import argparse
import asyncio
from collections import Counter
from contextlib import suppress
from dataclasses import dataclass, field
import hmac
import ipaddress
from pathlib import Path
import socket
import ssl

HEADER = 101
DIAL, LISTEN = 1, 2
ACK = b"\x01"
LEASE_EXPIRED = b"\x02"


@dataclass(eq=False)
class Slot:
    reader: asyncio.StreamReader
    writer: asyncio.StreamWriter
    matched: asyncio.Event = field(default_factory=asyncio.Event)
    finished: asyncio.Event = field(default_factory=asyncio.Event)


class Relay:
    def __init__(self, secret, *, max_clients=128, per_ip=48, per_key=8,
                 wait_seconds=20, idle_seconds=900):
        if len(secret) != 32:
            raise ValueError("expected a 32-byte relay secret")
        self.secret = secret
        self.max_clients, self.per_ip, self.per_key = max_clients, per_ip, per_key
        self.wait_seconds, self.idle_seconds = wait_seconds, idle_seconds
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
        if (not hmac.compare_digest(self.secret, hello[69:]) or hello[:4] != b"WLR1"
                or role not in (DIAL, LISTEN) or own == target or not any(own) or not any(target)):
            return  # same behavior for all refusals: close; no peer directory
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
            reader = asyncio.StreamReader(limit=65536)
            protocol = asyncio.StreamReaderProtocol(reader)
            transport, _ = await loop.connect_accepted_socket(
                lambda: protocol, sock, ssl=context,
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
    parser.add_argument("--bind", default="127.0.0.1", help="numeric address; default loopback")
    parser.add_argument("--port", type=int, default=41443)
    parser.add_argument("--cert", required=True, help="PEM certificate chain for the relay host")
    parser.add_argument("--key", required=True, help="PEM private key")
    parser.add_argument("--secret-file", required=True, type=Path, help="file with 64 hexadecimal digits")
    args = parser.parse_args()
    raw = args.secret_file.read_text(encoding="ascii").strip()
    if len(raw) != 64 or any(c not in "0123456789ABCDEFabcdef" for c in raw):
        parser.error("secret file must contain exactly 64 hex digits")
    if not 1 <= args.port <= 65535:
        parser.error("--port must be between 1 and 65535")
    relay = Relay(bytes.fromhex(raw))
    context = server_context(args.cert, args.key)
    listener = make_listener(args.bind, args.port)
    try:
        asyncio.run(relay.serve(listener, context))
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
