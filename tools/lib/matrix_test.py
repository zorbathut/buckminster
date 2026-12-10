"""Unit tests for test-all's row model: selection by target and name, the rows a platform can't run, the unions a selection provisions and builds, and meta-tests over the real rows."""

import importlib.util
import os
import unittest
from collections.abc import Sequence
from types import MappingProxyType

from lib import matrix
from lib import sections
from lib import toolchains
from lib import util

W = matrix.Platform.WINDOWS


def _row(name: str, target: matrix.Target, needs: tuple[str, ...] = (), extra: frozenset[toolchains.Need] = frozenset(), scons: tuple[str, ...] = (), unsupported: str | None = None) -> matrix.Row[None]:
    return matrix.Row(name, target, lambda _: True, needs=needs, toolchains=extra, scons_targets=scons, unsupported=MappingProxyType({W: unsupported}) if unsupported else MappingProxyType({}))


_ROWS = [
    _row("native", matrix.Target.DESKTOP, extra=frozenset({toolchains.Need.SOFTWARE_VULKAN})),
    _row("publish", matrix.Target.WEB, scons=("build-threads",)),
    _row("node", matrix.Target.WEB, needs=("publish",), extra=frozenset({toolchains.Need.NODE})),
    _row("browser", matrix.Target.WEB, needs=("publish",), extra=frozenset({toolchains.Need.CHROME}), unsupported="no channel"),
    _row("after-browser", matrix.Target.WEB, needs=("browser",)),
    _row("gate", matrix.Target.GATE, extra=toolchains.CHECK),
]


def _names(rows: Sequence[matrix.Row[None]]) -> list[str]:
    return [row.name for row in rows]


class Select(unittest.TestCase):
    def test_no_selection_is_every_row(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, [], [])), _names(_ROWS))

    def test_a_target_selects_its_rows_in_declared_order(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, ["web"], [])), ["publish", "node", "browser", "after-browser"])
        self.assertEqual(_names(matrix.select(_ROWS, ["desktop", "gate"], [])), ["native", "gate"])

    def test_a_row_brings_what_it_needs_transitively(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, [], ["after-browser"])), ["publish", "browser", "after-browser"])
        self.assertEqual(_names(matrix.select(_ROWS, ["gate"], ["node"])), ["publish", "node", "gate"])

    def test_unknown_names_are_refused(self) -> None:
        with self.assertRaises(matrix.SelectionError):
            matrix.select(_ROWS, ["mobile"], [])
        with self.assertRaises(matrix.SelectionError):
            matrix.select(_ROWS, [], ["nope"])


class Unrunnable(unittest.TestCase):
    def test_an_unsupported_row_and_what_needs_it_are_unrunnable(self) -> None:
        reasons = matrix.unrunnable(_ROWS, W)
        self.assertEqual(sorted(reasons), ["after-browser", "browser"])
        self.assertEqual(reasons["browser"], "no channel")
        self.assertIn("browser", reasons["after-browser"])

    def test_a_platform_without_limits_runs_everything(self) -> None:
        self.assertEqual(matrix.unrunnable(_ROWS, matrix.Platform.LINUX), {})


class Unions(unittest.TestCase):
    def test_needs_and_build_follow_the_selection(self) -> None:
        web = matrix.select(_ROWS, ["web"], [])
        self.assertEqual(matrix.toolchain_needs(web), toolchains.BUILD | {toolchains.Need.NODE, toolchains.Need.CHROME})
        self.assertEqual(matrix.scons_targets(web), ["build", "build-threads"])
        desktop = matrix.select(_ROWS, ["desktop"], [])
        self.assertEqual(matrix.toolchain_needs(desktop), toolchains.BUILD | {toolchains.Need.SOFTWARE_VULKAN})
        self.assertEqual(matrix.scons_targets(desktop), ["build"])


def _real_rows() -> Sequence[matrix.Row[object]]:
    path = os.path.join(util.repo_root(), "tools", "test-all.py")
    spec = importlib.util.spec_from_file_location("buckminster_test_all_rows", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    rows: Sequence[matrix.Row[object]] = getattr(module, "ROWS")
    return rows


class RealRows(unittest.TestCase):
    def test_names_are_unique_and_needs_name_rows(self) -> None:
        rows = _real_rows()
        names = _names(rows)  # pyright: ignore[reportArgumentType]
        self.assertEqual(len(names), len(set(names)))
        for row in rows:
            for need in row.needs:
                self.assertIn(need, names, f"{row.name} needs unknown row {need}")

    def test_linux_runs_every_row(self) -> None:
        # Linux is the platform the whole matrix runs on; a row it couldn't run would be one nobody runs.
        self.assertEqual(matrix.unrunnable(_real_rows(), matrix.Platform.LINUX), {})

    def test_every_target_has_rows(self) -> None:
        targets = {row.target for row in _real_rows()}
        self.assertEqual(targets, set(matrix.Target))


class DesktopOptIn(unittest.TestCase):
    # The opt-in is process environment, so each test sets it both ways around itself.
    def setUp(self) -> None:
        self._saved = os.environ.pop(matrix.DESKTOP_OPT_IN, None)
        self.addCleanup(self._restore)

    def _restore(self) -> None:
        os.environ.pop(matrix.DESKTOP_OPT_IN, None)
        if self._saved is not None:
            os.environ[matrix.DESKTOP_OPT_IN] = self._saved

    def _desktop_row(self) -> matrix.Row[None]:
        return matrix.Row("shows", matrix.Target.WEB, lambda _: True, holds=("cargo",), desktop=True)

    def test_a_desktop_row_needs_the_opt_in_on_windows_only(self) -> None:
        rows = [self._desktop_row(), _row("needs-it", matrix.Target.WEB, needs=("shows",))]
        reasons = matrix.unrunnable(rows, W)
        self.assertEqual(set(reasons), {"shows", "needs-it"})
        self.assertIn(matrix.DESKTOP_OPT_IN, reasons["shows"])
        self.assertEqual(matrix.unrunnable(rows, matrix.Platform.LINUX), {})

    def test_the_opt_in_lets_it_run(self) -> None:
        os.environ[matrix.DESKTOP_OPT_IN] = "1"
        self.assertEqual(matrix.unrunnable([self._desktop_row()], W), {})

    def test_a_desktop_row_holds_the_desktop_on_windows_only(self) -> None:
        self.assertEqual(matrix.holds_on(self._desktop_row(), W), ("cargo", "desktop"))
        self.assertEqual(matrix.holds_on(self._desktop_row(), matrix.Platform.LINUX), ("cargo",))

    def test_the_desktop_hold_exists(self) -> None:
        self.assertIn("desktop", sections.HOLDS)

if __name__ == "__main__":
    unittest.main()
