"""A minimal RFC 6455 WebSocket client, enough for a browser's automation protocol on localhost: text messages each way, fragmented messages reassembled, pings answered, a close reported. No extensions (compression is never offered, so never negotiated) and no TLS. Stdlib only: the tools add no package for one socket."""

import base64
import hashlib
import os
import socket
import struct
import time

_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

OP_CONTINUATION = 0x0
OP_TEXT = 0x1
OP_BINARY = 0x2
OP_CLOSE = 0x8
OP_PING = 0x9
OP_PONG = 0xA


class ConnectionClosed(Exception):
    """The peer closed the connection, by a close frame or by dropping the socket."""


def encode_frame(opcode: int, payload: bytes, mask: bytes) -> bytes:
    """One final, client-to-server frame: always masked, as RFC 6455 requires of a client."""
    assert len(mask) == 4
    length = len(payload)
    if length < 126:
        header = struct.pack(">BB", 0x80 | opcode, 0x80 | length)
    elif length < 1 << 16:
        header = struct.pack(">BBH", 0x80 | opcode, 0x80 | 126, length)
    else:
        header = struct.pack(">BBQ", 0x80 | opcode, 0x80 | 127, length)
    return header + mask + bytes(byte ^ mask[i % 4] for i, byte in enumerate(payload))


def accept_key(key: str) -> str:
    """The Sec-WebSocket-Accept a server must answer `key` with."""
    return base64.b64encode(hashlib.sha1((key + _GUID).encode()).digest()).decode()


class WebSocket:
    """A connected client. Receiving takes a deadline (time.monotonic()), so a wedged-but-alive peer fails the read rather than blocking it forever."""

    def __init__(self, sock: socket.socket) -> None:
        self._socket = sock
        self._buffer = b""
        self._consumed = False
        # Set when a read timed out partway through a frame: the bytes it consumed are gone, so what follows would parse as garbage.
        self._broken = False

    @staticmethod
    def connect(host: str, port: int, path: str, timeout: float) -> "WebSocket":
        sock = socket.create_connection((host, port), timeout=timeout)
        try:
            key = base64.b64encode(os.urandom(16)).decode()
            sock.sendall(f"GET {path} HTTP/1.1\r\nHost: {host}:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n".encode())
            client = WebSocket(sock)
            head = client._read_until(b"\r\n\r\n", time.monotonic() + timeout).decode("latin-1")
            status, *fields = head.split("\r\n")
            if " 101 " not in status + " ":
                raise ConnectionError(f"ws://{host}:{port}{path} refused the upgrade: {status}")
            headers = {name.strip().lower(): value.strip() for name, _, value in (field.partition(":") for field in fields if field)}
            if headers.get("sec-websocket-accept") != accept_key(key):
                raise ConnectionError(f"ws://{host}:{port}{path} answered the upgrade with the wrong Sec-WebSocket-Accept")
            return client
        except BaseException:
            sock.close()
            raise

    def send_text(self, text: str) -> None:
        self._socket.sendall(encode_frame(OP_TEXT, text.encode("utf-8"), os.urandom(4)))

    def receive_text(self, deadline: float) -> str:
        """The next whole text message; answers pings on the way. Raises TimeoutError past the deadline and ConnectionClosed when the peer closes. A timeout partway through a frame leaves the connection unusable: every later call raises ConnectionError."""
        if self._broken:
            raise ConnectionError("this WebSocket timed out partway through a frame and lost its place in the stream")
        try:
            return self._receive_text(deadline)
        except TimeoutError:
            self._broken = self._broken or self._consumed
            raise

    def _receive_text(self, deadline: float) -> str:
        self._consumed = False
        message = b""
        while True:
            first, second = self._read(2, deadline)
            opcode = first & 0x0F
            length = second & 0x7F
            if length == 126:
                (length,) = struct.unpack(">H", self._read(2, deadline))
            elif length == 127:
                (length,) = struct.unpack(">Q", self._read(8, deadline))
            mask = self._read(4, deadline) if second & 0x80 else b""
            payload = self._read(length, deadline)
            if mask:
                payload = bytes(byte ^ mask[i % 4] for i, byte in enumerate(payload))
            if opcode == OP_PING:
                self._socket.sendall(encode_frame(OP_PONG, payload, os.urandom(4)))
                continue
            if opcode == OP_PONG:
                continue
            if opcode == OP_CLOSE:
                raise ConnectionClosed(f"the peer closed the WebSocket ({struct.unpack('>H', payload[:2])[0] if len(payload) >= 2 else 'no code'})")
            if opcode == OP_BINARY:
                raise ConnectionError("received a binary WebSocket message; this client speaks text only")
            message += payload
            if first & 0x80:
                return message.decode("utf-8")

    def close(self) -> None:
        self._socket.close()

    def _read(self, count: int, deadline: float) -> bytes:
        while len(self._buffer) < count:
            self._fill(deadline)
        taken, self._buffer = self._buffer[:count], self._buffer[count:]
        self._consumed = True
        return taken

    def _read_until(self, terminator: bytes, deadline: float) -> bytes:
        while terminator not in self._buffer:
            self._fill(deadline)
        taken, _, self._buffer = self._buffer.partition(terminator)
        return taken

    def _fill(self, deadline: float) -> None:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("WebSocket read timed out")
        self._socket.settimeout(remaining)
        try:
            chunk = self._socket.recv(65536)
        except socket.timeout as error:
            raise TimeoutError("WebSocket read timed out") from error
        if not chunk:
            raise ConnectionClosed("the peer dropped the WebSocket connection")
        self._buffer += chunk
