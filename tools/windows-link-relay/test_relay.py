"""Local loopback only; run with python3 -m unittest -v test_relay."""
import asyncio
import contextlib
import hashlib
import os
from pathlib import Path
import shutil
import ssl
import subprocess
import tempfile
import unittest

from relay import (
    ACK, DIAL, LISTEN, LEASE_EXPIRED, PROBE,
    Relay, ReloadingTlsContext,
    cert_sha256_hex, derive_secret, ensure_self_signed_cert, format_connection_uri,
    make_listener, server_context,
)


class HelperTests(unittest.TestCase):
    def test_derive_secret_legacy_hex_and_passphrase(self):
        legacy = "0123456789abcdef" * 4
        self.assertEqual(derive_secret(legacy), bytes.fromhex(legacy))
        self.assertEqual(derive_secret("  " + legacy.upper() + "\n"), bytes.fromhex(legacy))

        phrase = "my-home-relay-2026"
        expected = hashlib.sha256(b"SonicRoute-WLR1-Secret\x00" + phrase.encode("utf-8")).digest()
        self.assertEqual(derive_secret(phrase), expected)

        for bad in ["", "short", "1234567", "bad\nsecret", "bad\x00secret"]:
            with self.assertRaises(ValueError):
                derive_secret(bad)

    def test_format_connection_uri(self):
        self.assertEqual(
            format_connection_uri("relay.example.com", 41443, "my-secret-pass"),
            "sr-relay://relay.example.com:41443#my-secret-pass",
        )
        fp = "ab" * 32
        self.assertEqual(
            format_connection_uri("203.0.113.10", 41443, "key with space", fp),
            f"sr-relay://203.0.113.10:41443?fp={fp.upper()}#key%20with%20space",
        )
        self.assertEqual(
            format_connection_uri("2001:db8::1", 443, "short-pass", fp),
            f"sr-relay://[2001:db8::1]:443?fp={fp.upper()}#short-pass",
        )


@unittest.skipUnless(shutil.which("openssl"), "openssl CLI required to generate ephemeral test certificate")
class RelayTests(unittest.IsolatedAsyncioTestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cert, key = (Path(cls.tmp.name) / name for name in ("cert.pem", "key.pem"))
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
                        "-keyout", str(key), "-out", str(cert)], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        cls.cert_path, cls.key_path = cert, key
        cls.server_tls = server_context(cert, key)
        cls.client_tls = ssl.create_default_context(cafile=str(cert))

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    async def asyncSetUp(self):
        self.key, self.a, self.b = (os.urandom(32) for _ in range(3))
        self.relay = Relay(self.key, per_key=2, wait_seconds=0.7, idle_seconds=1, bad_secret_delay=0.05)
        listener = make_listener("127.0.0.1", 0)
        self.port = listener.getsockname()[1]
        self.task = asyncio.create_task(self.relay.serve(listener, self.server_tls))
        self.writers = []

    async def asyncTearDown(self):
        for writer in self.writers:
            writer.close()
        await asyncio.gather(*(w.wait_closed() for w in self.writers), return_exceptions=True)
        self.task.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await self.task

    async def join(self, role, own, target, secret=None):
        reader, writer = await asyncio.open_connection("127.0.0.1", self.port, ssl=self.client_tls,
                                                       server_hostname="localhost")
        self.writers.append(writer)
        writer.write(b"WLR1" + bytes([role]) + own + target + (self.key if secret is None else secret))
        await writer.drain()
        return reader, writer

    async def test_roundtrip_two_lanes_and_eof(self):
        pairs = []
        for first_role, own, target in [(DIAL, self.a, self.b), (LISTEN, self.b, self.a)]:
            r1, w1 = await self.join(first_role, own, target)
            r2, w2 = await self.join(3 - first_role, target, own)
            self.assertEqual([ACK, ACK], await asyncio.gather(r1.readexactly(1), r2.readexactly(1)))
            pairs.append((r1, w1, r2, w2))
        for r1, w1, r2, w2 in pairs:
            payload = os.urandom(100_001)
            w1.write(payload)
            w2.write(payload[::-1])
            self.assertEqual(await r2.readexactly(len(payload)), payload)
            self.assertEqual(await r1.readexactly(len(payload)), payload[::-1])
            w1.close()
            self.assertEqual(await asyncio.wait_for(r2.read(1), 3), b"")

    async def test_control_heartbeat_keeps_independent_file_lane_alive(self):
        control = [await self.join(DIAL, self.a, self.b), await self.join(LISTEN, self.b, self.a)]
        files = [await self.join(DIAL, self.a, self.b), await self.join(LISTEN, self.b, self.a)]
        for pair in (control, files):
            self.assertEqual([ACK, ACK], await asyncio.gather(*(r.readexactly(1) for r, _ in pair)))
        # Opaque heartbeat bytes stand in for the encrypted control frame. Transfer
        # continues for longer than the configured per-lane idle deadline.
        for _ in range(6):
            for pair, data in ((control, b"heartbeat"), (files, b"file" * 1024)):
                pair[0][1].write(data)
                self.assertEqual(await asyncio.wait_for(pair[1][0].readexactly(len(data)), 0.8), data)
            await asyncio.sleep(0.25)
        # Both still open after >1s, then close independently after true inactivity.
        for pair in (control, files):
            self.assertEqual(await asyncio.wait_for(pair[1][0].read(1), 2), b"")

    async def test_probe_accepts_valid_and_rejects_invalid_secret(self):
        ok_reader, _ = await self.join(PROBE, self.a, self.b)
        self.assertEqual(await asyncio.wait_for(ok_reader.readexactly(1), 3), ACK)
        self.assertEqual(await asyncio.wait_for(ok_reader.read(1), 3), b"")

        bad_reader, _ = await self.join(PROBE, self.a, self.b, os.urandom(32))
        self.assertEqual(await asyncio.wait_for(bad_reader.read(1), 3), b"")

    async def test_refusals(self):
        for role, own, target, key in [
                (DIAL, self.a, self.b, os.urandom(32)), (0, self.a, self.b, self.key),
                (LISTEN, self.a, self.a, self.key), (DIAL, self.a, bytes(32), self.key)]:
            reader, _ = await self.join(role, own, target, key)
            self.assertEqual(await asyncio.wait_for(reader.read(1), 3), b"")

    async def test_reciprocity_and_pending_cap(self):
        waiting = [await self.join(DIAL, self.a, self.b) for _ in range(2)]
        rejected, _ = await self.join(DIAL, self.a, self.b)
        self.assertEqual(await asyncio.wait_for(rejected.read(1), 0.5), b"")
        wrong, _ = await self.join(LISTEN, self.b, os.urandom(32))
        for reader in [waiting[0][0], waiting[1][0]]:
            self.assertEqual(await asyncio.wait_for(reader.read(1), 3), b"")
        self.assertEqual(await asyncio.wait_for(wrong.readexactly(1), 3), LEASE_EXPIRED)
        self.assertEqual(await asyncio.wait_for(wrong.read(1), 3), b"")
        self.assertFalse(self.relay.pending)

    async def test_self_signed_cert_fingerprint_and_reloading_context(self):
        with tempfile.TemporaryDirectory() as tmp:
            cert = Path(tmp) / "cert.pem"
            key = Path(tmp) / "key.pem"
            ensure_self_signed_cert(cert, key, "127.0.0.1")
            fp = cert_sha256_hex(cert)
            self.assertEqual(len(fp), 64)
            reloading = ReloadingTlsContext(cert, key, check_interval=0.0)
            self.assertIsInstance(reloading.current(), ssl.SSLContext)


if __name__ == "__main__":
    unittest.main()
