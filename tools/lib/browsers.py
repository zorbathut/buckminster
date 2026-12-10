"""The browsers the web build is tested in, as values the browser rows are multiplied by (test-all's `_web_rows` and Rust browser rows), like the web variants: everything that differs per browser derives from one of these, so a row's name, its toolchains, its blockers, its driver and the paths it writes agree by construction."""

import dataclasses
import functools
from collections.abc import Callable, Mapping
from types import MappingProxyType

from lib import matrix
from lib import toolchains
from lib import wasmbrowser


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

    def row_name(self, base: str) -> str:
        return base + self.suffix


def _chrome(tc: toolchains.Toolchains) -> str:
    return tc.chrome


CHROME = Browser(
    name="chrome",
    suffix="",
    needs=frozenset({toolchains.Need.CHROME}),
    executable=_chrome,
    open_page=wasmbrowser.open_page,
    unsupported=MappingProxyType({matrix.Platform.WINDOWS: "the Chrome driver speaks CDP over fds 3/4, POSIX-only until its Windows channel lands"}),
    ime=True,
    trace_opener=functools.partial(wasmbrowser.open_page, trace_exceptions=True),
)

ALL = (CHROME,)
