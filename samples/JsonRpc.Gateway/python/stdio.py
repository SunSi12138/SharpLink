"""Run both full-duplex stdio modes against the gateway command supplied in argv."""
import json
import os
import subprocess
import sys
from contextlib import closing

from receipts import check_receipts, check_review
from rpc import RpcClient, RpcError, decode_message

LIMIT = 1024 * 1024


class Stdio:
    def __init__(self, process, framed):
        self.reader = process.stdout
        self.writer = process.stdin
        self.framed = framed

    @staticmethod
    def encode_json(value):
        return json.dumps(value, ensure_ascii=False, allow_nan=False).encode("utf-8")

    def send(self, message):
        data = self.encode_json(message)
        if self.framed:
            self.writer.write(f"Content-Length: {len(data)}\r\n\r\n".encode("ascii"))
        self.writer.write(data if self.framed else data + b"\n")
        self.writer.flush()

    def receive(self):
        if self.framed:
            header = self.reader.readline(8193)
            if not header.startswith(b"Content-Length: ") or self.reader.readline(3) != b"\r\n":
                raise ValueError("Expected a server Content-Length header")
            length = int(header.split(b":")[1])
            if not 0 < length <= LIMIT:
                raise ValueError("Invalid content length")
            data = self.reader.read(length)
            if len(data) != length:
                raise EOFError("Truncated body")
        else:
            data = self.reader.readline(LIMIT + 1)
            if not data.endswith(b"\n"):
                raise EOFError("Expected a complete NDJSON message")
        return decode_message(data)


def check_interleaved_duplex(peer):
    def check_active(count):
        if len(peer.streams) != count or len(peer.pending) != count:
            raise RuntimeError(f"Expected {count} active streams, got {len(peer.streams)} streams and "
                               f"{len(peer.pending)} pending calls")

    method = "IMath.Subtract"
    first = peer.stream(method, {}, {"x": [12, 23], "y": [2, 3]})
    second = peer.stream(method, {}, {"y": [3, 2, 1], "x": [10, 8, 6]})
    if next(first) != 10 or next(second) != 7:
        raise RuntimeError("Unexpected first differences")
    check_active(2)
    if list(first) != [20]:
        raise RuntimeError("Unexpected first stream tail")
    check_active(1)
    # Reuse the completed call's slot while the second consumer withholds credit.
    third = peer.stream(method, {}, {"x": [5, 8, 11], "y": [8, 12, 16]})
    if next(third) != -3:
        raise RuntimeError("Unexpected replacement stream")
    check_active(2)
    second.close()  # Wait for cancellation before checking the surviving stream.
    check_active(1)
    if list(third) != [-4, -5]:
        raise RuntimeError("Cancellation disrupted the replacement stream")
    check_active(0)


def exercise(peer):
    check_receipts(peer.call)
    check_review(peer)
    check_interleaved_duplex(peer)
    peer.on("Client.Discount", lambda p: p["subtotal"] // 2)
    if peer.call("IQuotes.DiscountAsync", [750]) != 375:
        raise RuntimeError("Unexpected callback result")
    with closing(peer.stream("IQuotes.WatchAsync", [110, 5])) as prices:
        if next(prices) != 110 or next(prices) != 111:
            raise RuntimeError("Unexpected stream data")
        if peer.call("IQuotes.TotalAsync", [6, 7]) != 42:
            raise RuntimeError("Unary during streaming failed")
    pending = peer.start("IQuotes.WaitAsync", [])
    peer.on("Client.Ready", lambda _: None, after_reply=pending.cancel)
    try:
        pending.result()
        raise RuntimeError("Expected cancellation")
    except RpcError as error:
        if error.code != -32001:
            raise


def run(command, framed):
    mode = "--stdio-content-length" if framed else "--stdio"
    env = dict(os.environ, SHARPLINK_STDIO_TOKEN=os.environ["SHARPLINK_SAMPLE_TOKEN"])
    with subprocess.Popen([*command, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env) as server:
        try:
            exercise(RpcClient(Stdio(server, framed)))
            server.stdin.close()
            if server.wait(timeout=10) or server.stdout.read(1):
                raise RuntimeError("Gateway did not shut down cleanly")
        finally:
            if server.poll() is None:
                server.kill()
    print("Python", mode, "passed (Int64/UInt64 receipts, DTO callback and stream, credit, cancellation)")


if __name__ == "__main__":
    run(sys.argv[1:], framed=False)
    run(sys.argv[1:], framed=True)
