"""SonicRoute v1 split-pipe client. Python 3 on Windows, no dependencies."""
import json
import mmap
import os
import struct
import threading


class AudioReader:
    """One reader per sink. Read interleaved 48 kHz stereo float bytes."""
    def __init__(self, frame):
        self.data = mmap.mmap(-1, 192 + 8192 * 8, tagname=frame["map"])
        if struct.unpack_from("<II", self.data) != (0x31525253, 8192):
            self.close()
            raise ValueError("invalid ring")

    def read(self, frames=480):
        start = struct.unpack_from("<q", self.data, 128)[0]
        end = struct.unpack_from("<q", self.data, 64)[0]
        if start < 0 or not 0 <= end - start <= 8192:
            raise ValueError("invalid cursor")
        count = min(max(0, frames), end - start)
        index = start % 8192
        first = min(8192 - index, count)
        audio = self.data[192+index*8:192+(index+first)*8] + self.data[192:192+(count-first)*8]
        struct.pack_into("<q", self.data, 128, start + count)
        return audio

    def close(self):
        self.data.close()


def run(nodes, receive):
    name = r"\\.\pipe" + "\\" + os.environ["SR_PLUGIN_PIPE"]
    closing = threading.Event()
    lock = threading.Lock()
    with open(name, "r+b", buffering=0) as tx:
        def send(message):
            encoded = (json.dumps(message, ensure_ascii=False, allow_nan=False) + "\n").encode()
            if len(encoded) > 10 * 1024 * 1024:
                raise ValueError("frame too large")
            with lock:
                if tx.write(encoded) != len(encoded):
                    raise OSError("short pipe write")

        def pulse():
            while not closing.wait(4):
                try:
                    send({"type": "heartbeat"})
                except OSError:
                    return

        send({"type": "hello", "api": 1, "token": os.environ["SR_PLUGIN_TOKEN"], "verb": "split"})
        if json.loads(tx.readline(32768))["type"] != "split":
            raise ValueError("missing split acknowledgement")
        with open(name + ".rx", "rb") as rx:
            config = json.loads(rx.readline())
            if config["type"] != "configure":
                raise ValueError("expected configure")
            send({"type": "register", "nodes": list(nodes), "verb": "host.describe"})
            heartbeat = threading.Thread(target=pulse, daemon=True)
            heartbeat.start()
            try:
                receive(config, send)
                for line in rx:
                    frame = json.loads(line)
                    if frame["type"] == "shutdown":
                        break
                    if frame["type"] != "pong":
                        receive(frame, send)
            finally:
                closing.set()
                heartbeat.join(timeout=1)
