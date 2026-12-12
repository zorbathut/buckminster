"""An X11 session to run a desktop host or a headed browser in, for the drivers that need a display (windowsmoke, websmoke, projectsmoke, the headed browser cells): an Xvfb of its own, the environment a desktop host renders on lavapipe in, the system prerequisites, reading a child's output as it arrives, stopping children, and asking a window to close. Linux/X11 only; find_lavapipe_icd is pinned by xsession_test.py."""

import contextlib
import ctypes
import ctypes.util
import glob
import os
import platform
import select
import shutil
import subprocess
import threading
import time
from collections.abc import Callable, Generator
from typing import IO

from lib import provision

_XVFB_TIMEOUT = 10.0

_ICD_DIRS = ["/usr/share/vulkan/icd.d", "/usr/local/share/vulkan/icd.d", "/etc/vulkan/icd.d"]


def find_lavapipe_icd(directories: list[str]) -> str | None:
    """This machine's lavapipe ICD manifest from `directories`: the one named for its architecture (Debian's `lvp_icd.x86_64.json`), else an unsuffixed one (Arch's `lvp_icd.json`). Another architecture's manifest alone is None, never a guess."""
    found = sorted(path for directory in directories for path in glob.glob(os.path.join(directory, "lvp_icd*.json")))
    for name in (f"lvp_icd.{platform.machine()}.json", "lvp_icd.json"):
        for path in found:
            if os.path.basename(path) == name:
                return path
    return None


def _on_path(tool: str) -> Callable[[], bool]:
    return lambda: shutil.which(tool) is not None


# What the drivers need from the system, which test-all offers to install before it starts (tools/lib/provision.py, toolchains.Need.WINDOWED_SMOKE) and each driver re-checks for its own share (missing).
XVFB = provision.Prerequisite(name="Xvfb", purpose="the smokes' display", present=_on_path("Xvfb"), packages={"pacman": ("xorg-server-xvfb",), "apt-get": ("xvfb",), "dnf": ("xorg-x11-server-Xvfb",)})
XDOTOOL = provision.Prerequisite(name="xdotool", purpose="the smokes' input driver and window search", present=_on_path("xdotool"), packages={"pacman": ("xdotool",), "apt-get": ("xdotool",), "dnf": ("xdotool",)})
IMAGEMAGICK = provision.Prerequisite(name="ImageMagick's import", purpose="the windowed smoke's screenshots", present=_on_path("import"), packages={"pacman": ("imagemagick",), "apt-get": ("imagemagick",), "dnf": ("ImageMagick",)})
# winit loads it at run time to read the keyboard on X11 (and panics without it), so no link step catches its absence; desktops have it, minimal systems and containers don't.
XKBCOMMON = provision.Prerequisite(name="libxkbcommon-x11", purpose="a desktop host's keyboard input under X11", present=lambda: ctypes.util.find_library("xkbcommon-x11") is not None, packages={"pacman": ("libxkbcommon-x11",), "apt-get": ("libxkbcommon-x11-0",), "dnf": ("libxkbcommon-x11",)})
# request_close talks to the server through it, since xdotool has no close request.
LIBX11 = provision.Prerequisite(name="libX11", purpose="the project smoke's window close requests", present=lambda: ctypes.util.find_library("X11") is not None, packages={"pacman": ("libx11",), "apt-get": ("libx11-6",), "dnf": ("libX11",)})
PREREQUISITES = [XVFB, XDOTOOL, IMAGEMAGICK, XKBCOMMON, LIBX11]

def lavapipe_icd() -> str | None:
    """This machine's lavapipe ICD manifest, for a driver that points VK_DRIVER_FILES at it; None when lavapipe isn't installed."""
    return find_lavapipe_icd(_ICD_DIRS)


# The GPU-less renderer the smokes, Firefox's WebGPU and the native GPU tests share (toolchains.Need.SOFTWARE_VULKAN). Here because host_env points VK_DRIVER_FILES at it (lavapipe_icd).
LAVAPIPE = provision.Prerequisite(name="lavapipe (mesa's software Vulkan driver)", purpose="GPU-less native rendering (the smokes, Firefox's WebGPU and the native GPU tests)", present=lambda: lavapipe_icd() is not None, packages={"pacman": ("vulkan-swrast",), "apt-get": ("mesa-vulkan-drivers",), "dnf": ("mesa-vulkan-drivers",)})


def missing(prerequisites: list[provision.Prerequisite]) -> list[str]:
    """Which of a driver's `prerequisites` this system lacks, each as a reason to fail."""
    return [f"{prerequisite.name} is missing ({prerequisite.purpose}); ./tool.bat test-all offers to install it" for prerequisite in prerequisites if not prerequisite.present()]


def host_env(display: str, scale: float) -> dict[str, str]:
    """The environment a windowed desktop host runs in on the Xvfb at `display`: rendering on lavapipe, at display scale `scale`. Raises RuntimeError without lavapipe (missing says so first)."""
    icd = lavapipe_icd()
    if icd is None:
        raise RuntimeError(missing([LAVAPIPE])[0])
    env = dict(os.environ)
    env["DISPLAY"] = display
    # winit picks Wayland whenever WAYLAND_DISPLAY is set, which would put the window on the developer's desktop instead of Xvfb.
    env.pop("WAYLAND_DISPLAY", None)
    env["VK_DRIVER_FILES"] = icd
    env["WINIT_X11_SCALE_FACTOR"] = str(scale)
    return env


class OutputCollector:
    """Reads a child's stream on a thread, so the driver can wait on lines as they arrive."""

    def __init__(self, stream: IO[str]) -> None:
        self._lock = threading.Condition()
        self._chunks: list[str] = []
        self._closed = False
        self._thread = threading.Thread(target=self._pump, args=(stream,), daemon=True)
        self._thread.start()

    def _pump(self, stream: IO[str]) -> None:
        for line in iter(stream.readline, ""):
            with self._lock:
                self._chunks.append(line)
                self._lock.notify_all()
        with self._lock:
            self._closed = True
            self._lock.notify_all()

    def text(self) -> str:
        with self._lock:
            return "".join(self._chunks)

    def wait(self, timeout: float) -> None:
        """Until more output arrives, the stream closes, or `timeout` passes."""
        with self._lock:
            if not self._closed:
                self._lock.wait(timeout)

    def join(self, timeout: float) -> None:
        self._thread.join(timeout)


# The drivers' usual Xvfb screen size.
SCREEN = (1024, 768)


def start_xvfb(log: IO[bytes], screen: tuple[int, int]) -> tuple[subprocess.Popen[bytes], str]:
    """An Xvfb with a `screen`-sized screen on a display it picks itself (-displayfd), so concurrent runs never collide. Its own output goes to `log`, a file, so a chatty server can never block on a full pipe."""
    read_end, write_end = os.pipe()
    try:
        # A repeat delay far past any step: a stalled machine must not turn a held key into auto-repeat lines a driver's steps don't expect.
        process = subprocess.Popen(["Xvfb", "-displayfd", str(write_end), "-screen", "0", f"{screen[0]}x{screen[1]}x24", "-nolisten", "tcp", "-ardelay", "3600000"], pass_fds=(write_end,), stdout=log, stderr=log)
    finally:
        os.close(write_end)
    try:
        received = b""
        deadline = time.monotonic() + _XVFB_TIMEOUT
        while not received.endswith(b"\n"):
            remaining = deadline - time.monotonic()
            if remaining <= 0 or not select.select([read_end], [], [], remaining)[0]:
                raise RuntimeError(f"Xvfb never reported its display number within {_XVFB_TIMEOUT}s: {_read_log(log)}")
            chunk = os.read(read_end, 64)
            if not chunk:
                raise RuntimeError(f"Xvfb closed its display pipe without reporting a display number: {_read_log(log)}")
            received += chunk
    except BaseException:
        stop(process)
        raise
    finally:
        os.close(read_end)
    return (process, ":" + received.decode().strip())


def _read_log(log: IO[bytes]) -> str:
    log.seek(0)
    return log.read().decode(errors="replace").strip()


@contextlib.contextmanager
def xvfb(log_path: str, screen: tuple[int, int]) -> Generator[str, None, None]:
    """An Xvfb of its own for the block, with a `screen`-sized screen, yielding its DISPLAY; its output goes to log_path. For other drivers that need a display (the headed browser cells)."""
    with open(log_path, "wb") as log:
        process, display = start_xvfb(log, screen)
        try:
            yield display
        finally:
            stop(process)


def stop(process: subprocess.Popen[bytes] | subprocess.Popen[str]) -> None:
    """Ends a child that's still running: terminated, then killed if it lingers."""
    if process.poll() is not None:
        return
    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


class _XClientMessageEvent(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int), ("display", ctypes.c_void_p), ("window", ctypes.c_ulong), ("message_type", ctypes.c_ulong), ("format", ctypes.c_int), ("data", ctypes.c_long * 5)]


class _XEvent(ctypes.Union):
    # Xlib's XEvent is a union padded to 24 longs.
    _fields_ = [("xclient", _XClientMessageEvent), ("pad", ctypes.c_long * 24)]


class _XErrorEvent(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("display", ctypes.c_void_p), ("resourceid", ctypes.c_ulong), ("serial", ctypes.c_ulong), ("error_code", ctypes.c_ubyte), ("request_code", ctypes.c_ubyte), ("minor_code", ctypes.c_ubyte)]


_X_ERROR_HANDLER = ctypes.CFUNCTYPE(ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p)

# Xlib's event type for a ClientMessage (X.h), and its error code for a window that doesn't exist.
_CLIENT_MESSAGE = 33
_BAD_WINDOW = 3


def request_close(display: str, windows: list[int]) -> None:
    """Asks each of `windows` on `display` to close, as a window manager's close button does: a WM_PROTOCOLS ClientMessage carrying WM_DELETE_WINDOW. xdotool has no such command: windowquit asks a window manager, which a bare Xvfb lacks, and windowclose destroys the window outright. Raises RuntimeError when libX11 can't be loaded, the display can't be opened, or the server reports an error other than a window that's already gone."""
    name = ctypes.util.find_library("X11")
    if name is None:
        raise RuntimeError(missing([LIBX11])[0])
    xlib = ctypes.CDLL(name)
    xlib.XOpenDisplay.restype = ctypes.c_void_p
    xlib.XOpenDisplay.argtypes = [ctypes.c_char_p]
    xlib.XInternAtom.restype = ctypes.c_ulong
    xlib.XInternAtom.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
    xlib.XSendEvent.restype = ctypes.c_int
    xlib.XSendEvent.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_long, ctypes.POINTER(_XEvent)]
    xlib.XSync.argtypes = [ctypes.c_void_p, ctypes.c_int]
    xlib.XCloseDisplay.argtypes = [ctypes.c_void_p]
    xlib.XSetErrorHandler.restype = ctypes.c_void_p
    xlib.XSetErrorHandler.argtypes = [ctypes.c_void_p]
    # Xlib reports a request's errors asynchronously, through a handler whose default exits the process; this one records them for the XSync below to collect.
    errors: list[tuple[int, int]] = []

    def record(connection: int | None, address: int | None) -> int:
        assert address is not None
        event = _XErrorEvent.from_address(address)
        errors.append((event.error_code, event.resourceid))
        return 0

    handler = _X_ERROR_HANDLER(record)
    previous = xlib.XSetErrorHandler(ctypes.cast(handler, ctypes.c_void_p))
    try:
        connection = xlib.XOpenDisplay(display.encode())
        if not connection:
            raise RuntimeError(f"XOpenDisplay({display}) failed")
        try:
            protocols = xlib.XInternAtom(connection, b"WM_PROTOCOLS", 0)
            delete = xlib.XInternAtom(connection, b"WM_DELETE_WINDOW", 0)
            for window in windows:
                event = _XEvent()
                event.xclient.type = _CLIENT_MESSAGE
                event.xclient.window = window
                event.xclient.message_type = protocols
                event.xclient.format = 32
                event.xclient.data[0] = delete
                xlib.XSendEvent(connection, window, 0, 0, ctypes.byref(event))
            xlib.XSync(connection, 0)
        finally:
            xlib.XCloseDisplay(connection)
    finally:
        xlib.XSetErrorHandler(previous)
    # A window gone by the time the server handled the request is an expected race: its host closed it (exiting, or closing one window as another is asked) after the caller listed it; the caller judges the host by how it exits.
    unexpected = [(code, resource) for code, resource in errors if code != _BAD_WINDOW]
    if unexpected:
        raise RuntimeError(f"the X server refused the close requests: {', '.join(f'error {code} on resource {resource:#x}' for code, resource in unexpected)}")
