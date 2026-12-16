"""Unit tests for the WebSocket client, against a fake server on the other end of a real socket."""

import socket
import struct
import threading
import time
import unittest
from collections.abc import Callable

from lib import websocket


def _server_frame(opcode: int, payload: bytes, final: bool = True) -> bytes:
    # Server frames are never masked.
    first = (0x80 if final else 0) | opcode
    if len(payload) < 126:
        return struct.pack(">BB", first, len(payload)) + payload
    if len(payload) < 1 << 16:
        return struct.pack(">BBH", first, 126, len(payload)) + payload
    return struct.pack(">BBQ", first, 127, len(payload)) + payload


def _decode_client_frame(data: bytes) -> tuple[int, bytes, bool]:
    """(opcode, unmasked payload, was masked) of one client frame."""
    first, second = data[0], data[1]
    length = second & 0x7F
    offset = 2
    if length == 126:
        (length,) = struct.unpack(">H", data[2:4])
        offset = 4
    elif length == 127:
        (length,) = struct.unpack(">Q", data[2:10])
        offset = 10
    mask = data[offset:offset + 4]
    payload = data[offset + 4:offset + 4 + length]
    return first & 0x0F, bytes(byte ^ mask[i % 4] for i, byte in enumerate(payload)), bool(second & 0x80)


class Framing(unittest.TestCase):
    def test_client_frames_are_masked_and_roundtrip_at_every_length_encoding(self) -> None:
        for size in (5, 125, 126, 300, 65535, 65536, 70000):
            payload = bytes(i % 251 for i in range(size))
            opcode, decoded, masked = _decode_client_frame(websocket.encode_frame(websocket.OP_TEXT, payload, b"\x01\x02\x03\x04"))
            self.assertEqual((opcode, decoded, masked), (websocket.OP_TEXT, payload, True), size)


class Receiving(unittest.TestCase):
    def setUp(self) -> None:
        self.server, client = socket.socketpair()
        # A send the client never drains fails rather than hanging the run.
        self.server.settimeout(5)
        self.addCleanup(self.server.close)
        self.client = websocket.WebSocket(client)
        self.addCleanup(self.client.close)

    def _deadline(self) -> float:
        return time.monotonic() + 5

    def test_a_fragmented_message_reassembles(self) -> None:
        self.server.sendall(_server_frame(websocket.OP_TEXT, b"hel", final=False) + _server_frame(websocket.OP_CONTINUATION, "lo é".encode()))
        self.assertEqual(self.client.receive_text(self._deadline()), "hello é")

    def test_a_long_message_reads_whole(self) -> None:
        text = "x" * 70000
        # From a thread: the frame outgrows a socket buffer (macOS's AF_UNIX one is 8 KiB), so sendall returns only as the client reads.
        failures: list[OSError] = []

        def send() -> None:
            try:
                self.server.sendall(_server_frame(websocket.OP_TEXT, text.encode()))
            except OSError as error:
                failures.append(error)

        sender = threading.Thread(target=send)
        sender.start()
        self.assertEqual(self.client.receive_text(self._deadline()), text)
        sender.join()
        self.assertEqual(failures, [])

    def test_a_ping_mid_message_is_answered_with_a_pong_of_its_payload(self) -> None:
        self.server.sendall(_server_frame(websocket.OP_TEXT, b"a", final=False) + _server_frame(websocket.OP_PING, b"beat") + _server_frame(websocket.OP_CONTINUATION, b"b"))
        self.assertEqual(self.client.receive_text(self._deadline()), "ab")
        self.assertEqual(_decode_client_frame(self.server.recv(1024)), (websocket.OP_PONG, b"beat", True))

    def test_a_close_frame_raises(self) -> None:
        self.server.sendall(_server_frame(websocket.OP_CLOSE, struct.pack(">H", 1000)))
        with self.assertRaises(websocket.ConnectionClosed):
            self.client.receive_text(self._deadline())

    def test_a_dropped_connection_raises(self) -> None:
        self.server.close()
        with self.assertRaises(websocket.ConnectionClosed):
            self.client.receive_text(self._deadline())

    def test_a_silent_peer_times_out_and_the_connection_stays_usable(self) -> None:
        with self.assertRaises(TimeoutError):
            self.client.receive_text(time.monotonic() + 0.2)
        self.server.sendall(_server_frame(websocket.OP_TEXT, b"later"))
        self.assertEqual(self.client.receive_text(self._deadline()), "later")

    def test_a_timeout_mid_frame_breaks_the_connection(self) -> None:
        frame = _server_frame(websocket.OP_TEXT, b"x" * 300)
        self.server.sendall(frame[:10])
        with self.assertRaises(TimeoutError):
            self.client.receive_text(time.monotonic() + 0.2)
        self.server.sendall(frame[10:])
        with self.assertRaises(ConnectionError):
            self.client.receive_text(self._deadline())


class Handshake(unittest.TestCase):
    def _serve_once(self, answer: Callable[[str], str]) -> int:
        listener = socket.create_server(("127.0.0.1", 0))
        self.addCleanup(listener.close)

        def serve() -> None:
            connection, _ = listener.accept()
            with connection:
                request = b""
                while b"\r\n\r\n" not in request:
                    request += connection.recv(1024)
                key = next(line.split(":", 1)[1].strip() for line in request.decode().split("\r\n") if line.lower().startswith("sec-websocket-key:"))
                connection.sendall(answer(key).encode())
                connection.recv(1)

        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        self.addCleanup(thread.join, 5)
        return listener.getsockname()[1]

    def test_a_correct_accept_connects(self) -> None:
        port = self._serve_once(lambda key: f"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {websocket.accept_key(key)}\r\n\r\n")
        websocket.WebSocket.connect("127.0.0.1", port, "/session", 5).close()

    def test_a_wrong_accept_is_refused(self) -> None:
        port = self._serve_once(lambda key: "HTTP/1.1 101 Switching Protocols\r\nSec-WebSocket-Accept: nope\r\n\r\n")
        with self.assertRaises(ConnectionError):
            websocket.WebSocket.connect("127.0.0.1", port, "/session", 5)

    def test_a_refused_upgrade_names_the_status(self) -> None:
        port = self._serve_once(lambda key: "HTTP/1.1 404 Not Found\r\n\r\n")
        with self.assertRaisesRegex(ConnectionError, "404"):
            websocket.WebSocket.connect("127.0.0.1", port, "/session", 5)


if __name__ == "__main__":
    unittest.main()
