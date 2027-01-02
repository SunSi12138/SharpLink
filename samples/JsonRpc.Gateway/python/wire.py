"""Small blocking loopback transport for this example. One reader per WebSocket."""
import base64
import hashlib
import http.client
import json
import os
import secrets
import socket
import struct
from contextlib import contextmanager

from rpc import decode_message, encode_json

HOST = "127.0.0.1"
PORT = int(os.getenv("SHARPLINK_SAMPLE_PORT", "5088"))
LIMIT = 1024 * 1024
TIMEOUT = 8
GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


def require(ok, detail):
    if not ok:
        raise RuntimeError(detail)


def post(message, status=200, authenticated=True):
    headers = {"Content-Type": "application/json"}
    if authenticated:
        headers["Authorization"] = "Bearer " + os.environ["SHARPLINK_SAMPLE_TOKEN"]
    connection = http.client.HTTPConnection(HOST, PORT, timeout=TIMEOUT)
    try:
        connection.request("POST", "/rpc", json.dumps(message).encode(), headers)
        response = connection.getresponse()
        data = response.read(LIMIT + 1)
        require(response.status == status, f"Unexpected HTTP status {response.status}")
        require(len(data) <= LIMIT, "Oversized HTTP response")
        return json.loads(data) if data else None
    finally:
        connection.close()


class Peer:
    def __init__(self, sock, reader):
        self.sock = sock
        self.reader = reader

    def _frame(self, opcode, body):
        size = len(body)
        require(size <= LIMIT, "Oversized outgoing frame")
        if size < 126:
            length = bytes([0x80 | size])
        elif size <= 65535:
            length = struct.pack("!BH", 0xfe, size)
        else:
            length = struct.pack("!BQ", 0xff, size)
        mask = secrets.token_bytes(4)
        masked = bytes(value ^ mask[i % 4] for i, value in enumerate(body))
        self.sock.sendall(bytes([0x80 | opcode]) + length + mask + masked)

    def send(self, message):
        self._frame(1, encode_json(message))

    def _read(self, count):
        data = self.reader.read(count)
        require(len(data) == count, "Unexpected end of WebSocket")
        return data

    def receive(self, closing=False):
        payload = bytearray()
        started = False
        while True:
            flags, size = self._read(2)
            final, opcode = flags & 0x80, flags & 15
            require(not (flags & 0x70 or size & 0x80), "Unexpected server frame flags")
            if size >= 126:
                size = int.from_bytes(self._read(2 if size == 126 else 8), "big")
            if opcode >= 8:
                require(final and size <= 125, "Bad control frame")
                control = self._read(size)
                if opcode == 8:
                    require(closing and control[:2] in (b"", b"\x03\xe8"), "Unexpected close")
                    return
                require(opcode in (9, 10), "Unexpected control opcode")
                if opcode == 9:
                    self._frame(10, control)
                continue
            require(opcode == (0 if started else 1), "Expected a text message")
            require(len(payload) + size <= LIMIT, "Oversized WebSocket message")
            payload.extend(self._read(size))
            started = True
            if final:
                message = decode_message(payload)
                frames = message if isinstance(message, list) else [message]
                require(frames and all(isinstance(frame, dict) and frame.get("jsonrpc") == "2.0"
                                       for frame in frames), message)
                if not closing:
                    return message
                # A notification may already be in flight after the last result.
                require(all(isinstance(frame.get("method"), str) and "id" not in frame for frame in frames),
                        "Expected a notification or WebSocket close")
                payload.clear()
                started = False


@contextmanager
def websocket(path="/rpc/ws"):
    require(path in ("/rpc/ws", "/rpc/peer"), "Unknown sample endpoint")
    key = base64.b64encode(secrets.token_bytes(16)).decode()
    token = os.environ["SHARPLINK_SAMPLE_TOKEN"]
    require("\r" not in token and "\n" not in token, "Use a single-line token")
    with socket.create_connection((HOST, PORT), TIMEOUT) as sock, sock.makefile("rb") as reader:
        sock.sendall((
            f"GET {path} HTTP/1.1\r\nHost: {HOST}:{PORT}\r\n"
            "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n"
            f"Sec-WebSocket-Key: {key}\r\nAuthorization: Bearer {token}\r\n\r\n"
        ).encode("ascii"))
        status = reader.readline(4096)
        require(status.startswith(b"HTTP/1.1 101 "), f"WebSocket upgrade failed {status!r}")
        headers = http.client.parse_headers(reader)
        expected = base64.b64encode(hashlib.sha1((key + GUID).encode()).digest()).decode()
        require(headers.get("Sec-WebSocket-Accept") == expected, "WebSocket handshake mismatch")
        peer = Peer(sock, reader)
        yield peer
        peer._frame(8, struct.pack("!H", 1000))
        peer.receive(closing=True)
