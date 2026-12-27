"""Chromium's driver on Android: wasmbrowser's PageOpener for the run's virtual device (lib/androidemulator.py), over the Chrome DevTools Protocol, which Android's Chromium offers on a socket adb forwards here. The page is served from this machine to the device's own localhost, which a browser trusts as it does https, as a threaded page needs.

The Chromium is its desktop-Android build (toolchains.CHROMIUM_ANDROID), drawing through software Vulkan, so this checks a page, its threads and its drawing on Android's Chromium, and not any phone's GPU or driver. A canvas shows in a picture of the device's screen (AndroidPage.screen_png)."""

import contextlib
import json
import time
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Generator

from lib import androidemulator
from lib import timing
from lib import wasmbrowser
from lib import websocket

_PACKAGE = "org.chromium.chrome"
_ACTIVITY = f"{_PACKAGE}/com.google.android.apps.chrome.Main"
_DEVTOOLS_SOCKET = "localabstract:chrome_devtools_remote"
# Where Chromium reads its flags from, once it is the device's debug app.
_FLAGS_FILE = "/data/local/tmp/chrome-command-line"
# WebGPU, which Android's Chromium offers no software adapter by itself, and the GPU watchdog off: on the emulator's software Vulkan it took a slow start for a hang and killed the GPU process in 3 of 64 loads, and with it the page's device (WAITING.md "Android: WebGPU only in Chromium's desktop build"). DrDc, a second thread that draws, off too: the emulator's Vulkan driver deadlocks between the two, and the page stops drawing for good (WAITING.md "Android emulator: Vulkan from two threads").
_FLAGS = ("--disable-fre", "--no-first-run", "--no-default-browser-check", "--enable-unsafe-webgpu", "--enable-features=Vulkan", "--disable-gpu-watchdog", "--disable-features=EnableDrDc")
_LOG_TAIL_LINES = 60


class _Socket:
    """A CdpTransport over the DevTools WebSocket."""

    def __init__(self, socket: websocket.WebSocket, device: androidemulator.Device) -> None:
        self._socket = socket
        self._device = device

    def send(self, message: str) -> None:
        try:
            self._socket.send_text(message)
        except OSError as error:
            raise self._died(error) from error

    def receive(self, deadline: float) -> str:
        try:
            return self._socket.receive_text(deadline)
        except (websocket.ConnectionClosed, ConnectionError) as error:
            raise self._died(error) from error

    def _died(self, error: Exception) -> RuntimeError:
        return RuntimeError(f"Chromium closed its DevTools connection: it, or the device, died ({error}); {self._device.condition()}")


class AndroidPage(wasmbrowser.Page):
    """A page loaded in the device's Chromium, live for the open_page block."""

    def __init__(self, client: wasmbrowser.CdpClient, session: str, device: androidemulator.Device, log_start: str) -> None:
        super().__init__(client, session)
        self._device = device
        self._log_start = log_start

    def screen_png(self) -> bytes:
        """The device's whole screen, the browser's own bars included, in its own pixels."""
        return self._device.screenshot_png()

    def diagnose(self, reason: str) -> None:
        _diagnose(self._device, self._log_start, reason)


def _diagnose(device: androidemulator.Device, log_start: str, reason: str) -> None:
    print(f"--- {reason}: {device.condition()}")
    try:
        log = device.logcat(log_start)
    except androidemulator.DeviceError as error:
        # The device may be what failed, and its log with it.
        print(f"--- no device log: {error}")
        return
    lines = [line for line in log.splitlines() if any(word in line for word in ("chromium", "cr_", "DEBUG", "ActivityManager", "lowmemorykiller", "vulkan"))]
    print(f"--- the device's log of its browser, crashes and memory, the last {_LOG_TAIL_LINES} lines:")
    print("\n".join(lines[-_LOG_TAIL_LINES:]))


def _devtools(port: int, startup: wasmbrowser.Startup) -> str:
    """The path of the browser's own DevTools WebSocket, once Chromium answers at the forwarded `port`."""
    while True:
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/version", timeout=startup.remaining()) as response:
                return urllib.parse.urlparse(str(json.load(response)["webSocketDebuggerUrl"])).path
        except (ConnectionError, urllib.error.URLError, json.JSONDecodeError):
            # Nothing listens on the device yet: adb takes the connection and drops it.
            startup.remaining()
            time.sleep(0.25)


def _blank_tab(client: wasmbrowser.CdpClient, startup: wasmbrowser.Startup) -> str:
    """The tab Chromium opened with, once it is there."""
    seen: list[str] = []
    while True:
        try:
            left = startup.remaining()
        except TimeoutError as error:
            raise TimeoutError(f"{error}; the tabs it has: {seen}") from error
        targets = client.command("Target.getTargets", timeout=left)["targetInfos"]
        assert isinstance(targets, list)
        seen = [f"{target['type']} {target['url']}" for target in targets]  # pyright: ignore[reportUnknownVariableType]
        for target in targets:  # pyright: ignore[reportUnknownVariableType]
            if target["type"] == "page" and target["url"] == "about:blank":
                return str(target["targetId"])  # pyright: ignore[reportUnknownArgumentType]
        time.sleep(0.25)


@contextlib.contextmanager
def open_page(apk: str, serve_dir: str, page: str, screen: wasmbrowser.Screen, device_scale: float | None, isolated: bool) -> Generator[AndroidPage, None, None]:
    """Android's PageOpener, inside androidemulator.for_run: takes a turn on the device, installs the Chromium at `apk` afresh there, so with no profile, and loads the page. The screen and its scale are the device's, so `screen` names no display and `device_scale` is None."""
    if screen.display is not None or device_scale is not None:
        raise RuntimeError("the Android device has a screen and a scale of its own")
    with androidemulator.turn() as device:
        with timing.span("android install"):
            device.install(apk)
        log_start = device.log_position()
        # Before its first start, which reads them. The file's first word stands for the program's name.
        device.shell(f"am set-debug-app --persistent {_PACKAGE} && echo '_ {' '.join(_FLAGS)}' > {_FLAGS_FILE}")
        startup = wasmbrowser.Startup("Android's Chromium")
        with wasmbrowser.serve(serve_dir, isolated) as origin, contextlib.ExitStack() as opened:
            try:
                with startup.phase("am start"):
                    device.reverse(urllib.parse.urlparse(origin).port or 0)
                    device.shell(f"am start -W -n {_ACTIVITY} -d about:blank", timeout=startup.remaining())
                with startup.phase("DevTools"):
                    port = device.forward(_DEVTOOLS_SOCKET)
                    socket = websocket.WebSocket.connect("127.0.0.1", port, _devtools(port, startup), startup.remaining())
                    opened.callback(socket.close)
                client = wasmbrowser.CdpClient(_Socket(socket, device))
                with startup.phase("the first tab"):
                    target = _blank_tab(client, startup)
                session = wasmbrowser.load(client, startup, target, f"{origin}/{page}", trace_exceptions=False)
            except (RuntimeError, OSError):
                _diagnose(device, log_start, "Chromium didn't start")
                raise
            print(startup.summary())
            yield AndroidPage(client, session, device, log_start)
