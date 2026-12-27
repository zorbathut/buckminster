"""The browsers the web build is tested in, as values the browser rows are multiplied by (test-all's `_web_rows` and Rust browser rows), like the web variants: everything that differs per browser derives from one of these, so a row's name, its toolchains, its blockers, its driver and the paths it writes agree by construction."""

import dataclasses
import functools
from collections.abc import Callable, Mapping
from contextlib import AbstractContextManager
from types import MappingProxyType

from lib import androidsdk
from lib import matrix
from lib import smokeinput
from lib import toolchains
from lib import wasmbrowser
from lib import wasmbrowserandroid
from lib import wasmbrowserfirefox
from lib import wasmbrowsersafari


@dataclasses.dataclass(frozen=True)
class Browser:
    # Also the subdirectory a row of this browser writes its dumps and logs under, beside its twins'.
    name: str
    # The row-name suffix: Chrome, the reference browser the web goldens are pinned on, has none.
    suffix: str
    needs: frozenset[toolchains.Need]
    executable: Callable[[toolchains.Toolchains], str]
    open_page: wasmbrowser.PageOpener
    # Platforms where this browser's driver can't run yet, with the reason the summary prints; a row adds blockers of its own.
    unsupported: Mapping[matrix.Platform, str]
    # Whether its protocol can drive a real IME composition (LoadedPage.ime_compose).
    ime: bool
    # An opener that collects every JS exception the page throws, caught ones included (LoadedPage.caught), for the rerun after a hang; None where the driver can't.
    trace_opener: wasmbrowser.PageOpener | None
    # Whether it can run with no window: a row that would run it headless shows its window instead where it can't (Row.desktop).
    headless: bool
    # How the page smoke puts input into its page: xdotool's, judged by screenshots too, WebDriver's, judged by log lines alone, or none, judged by its first frames (websmoke).
    page_input: smokeinput.Driver
    # Whether it loses the release of a key let go while Command is down (macOS browsers), which the page smoke's Command step expects (windowsmoke.Step.expect_losing).
    loses_releases_under_command: bool
    # For a row that loads many pages in turn (the Rust wasm suite's test binaries): an opener whose pages share one browser session for the block, where starting a session per page is what fails; None gives each page its own (open_page).
    shared_opener: Callable[[], AbstractContextManager[wasmbrowser.PageOpener]] | None

    def row_name(self, base: str) -> str:
        return base + self.suffix


def _chrome(tc: toolchains.Toolchains) -> str:
    return tc.chrome


def _firefox(tc: toolchains.Toolchains) -> str:
    return tc.firefox


def _safaridriver(tc: toolchains.Toolchains) -> str:
    return tc.safaridriver


def _chromium_android(tc: toolchains.Toolchains) -> str:
    return tc.chromium_android


CHROME = Browser(
    name="chrome",
    suffix="",
    needs=frozenset({toolchains.Need.CHROME}),
    executable=_chrome,
    open_page=wasmbrowser.open_page,
    unsupported=MappingProxyType({matrix.Platform.WINDOWS: "the Chrome driver speaks CDP over fds 3/4, POSIX-only until its Windows channel lands", matrix.Platform.MACOS: "the Chrome driver shows headed Chrome only on an X display, and nothing has checked its launch on macOS"}),
    ime=True,
    trace_opener=functools.partial(wasmbrowser.open_page, trace_exceptions=True),
    headless=True,
    page_input=smokeinput.Driver.XDOTOOL,
    # It runs on Linux and Windows only.
    loses_releases_under_command=False,
    shared_opener=None,
)

# Its WebGPU runs on lavapipe on Linux (wasmbrowserfirefox), hence the software Vulkan need, which provisions nothing elsewhere.
FIREFOX = Browser(
    name="firefox",
    suffix="-firefox",
    needs=frozenset({toolchains.Need.FIREFOX, toolchains.Need.SOFTWARE_VULKAN}),
    executable=_firefox,
    open_page=wasmbrowserfirefox.open_page,
    unsupported=MappingProxyType({matrix.Platform.MACOS: "Mozilla publishes Firefox for macOS only as an installer image, which the provisioner can't unpack"}),
    ime=False,
    trace_opener=None,
    headless=True,
    page_input=smokeinput.Driver.XDOTOOL,
    # It runs on Linux and Windows only.
    loses_releases_under_command=False,
    shared_opener=None,
)

# The system's Safari, driven over WebDriver classic (wasmbrowsersafari). On GitHub's macOS runner its WebGPU needs a setting toolchains.Need.SAFARI provisions.
SAFARI = Browser(
    name="safari",
    suffix="-safari",
    needs=frozenset({toolchains.Need.SAFARI}),
    executable=_safaridriver,
    open_page=wasmbrowsersafari.open_page,
    unsupported=MappingProxyType({matrix.Platform.LINUX: "Safari runs only on macOS", matrix.Platform.WINDOWS: "Safari runs only on macOS"}),
    ime=False,
    trace_opener=None,
    headless=False,
    # On GitHub's macOS VM, the one Mac the matrix has, its GPU canvases screenshot blank, so its page smoke can only read the page's log.
    page_input=smokeinput.Driver.WEBDRIVER,
    loses_releases_under_command=True,
    shared_opener=wasmbrowsersafari.shared_pages,
)

# Every browser each browser row is multiplied by.
ALL = (CHROME, FIREFOX, SAFARI)

# Chromium on the run's virtual Android device. Kept out of ALL on purpose: a row there runs in every browser of it, and the device is slow and one at a time, so a row that wants this browser names it.
CHROMIUM_ANDROID = Browser(
    name="chromium-android",
    suffix="-android",
    needs=toolchains.ANDROID_NEEDS,
    executable=_chromium_android,
    open_page=wasmbrowserandroid.open_page,
    unsupported=MappingProxyType({matrix.Platform.WINDOWS: androidsdk.LINUX_ONLY, matrix.Platform.MACOS: androidsdk.LINUX_ONLY}),
    ime=False,
    trace_opener=None,
    # It shows on the device's own screen, which is neither the desktop's nor a window.
    headless=True,
    page_input=smokeinput.Driver.NONE,
    loses_releases_under_command=False,
    shared_opener=None,
)
