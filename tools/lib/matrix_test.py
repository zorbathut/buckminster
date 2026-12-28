"""Unit tests for test-all's row model: selection by target and name, the rows a platform can't run, the unions a selection provisions and builds, and meta-tests over the real rows."""

import contextlib
import functools
import importlib.util
import io
import json
import os
import re
import types
import unittest
import unittest.mock
from collections.abc import Callable, Sequence
from types import MappingProxyType

from lib import androidsdk
from lib import browsers
from lib import matrix
from lib import sections
from lib import toolchains
from lib import util
from lib import webvariant

W = matrix.Platform.WINDOWS
WEB_A = matrix.web_target(webvariant.DEFAULT)
WEB_B = matrix.web_target(webvariant.WebVariant(release=True, aot=False, threads=False))


def _row(name: str, target: matrix.Target, needs: tuple[str, ...] = (), extra: frozenset[toolchains.Need] = frozenset(), scons: tuple[str, ...] = (), unsupported: str | None = None) -> matrix.Row[None]:
    return matrix.Row(name, target, lambda _: True, needs=needs, toolchains=extra, scons_targets=scons, unsupported=MappingProxyType({W: unsupported}) if unsupported else MappingProxyType({}))


_ROWS = [
    _row("native", matrix.DESKTOP, extra=frozenset({toolchains.Need.SOFTWARE_VULKAN})),
    _row("publish", WEB_A, scons=("build-threads",)),
    _row("node", WEB_A, needs=("publish",), extra=frozenset({toolchains.Need.NODE})),
    _row("browser", WEB_A, needs=("publish",), extra=frozenset({toolchains.Need.CHROME}), unsupported="no channel"),
    _row("after-browser", WEB_A, needs=("browser",)),
    _row("other-web", WEB_B),
    _row("simulated", matrix.IOS_SIMULATOR),
    _row("gate", matrix.GATE, extra=toolchains.CHECK),
]


def _names(rows: Sequence[matrix.Row[None]]) -> list[str]:
    return [row.name for row in rows]


class Select(unittest.TestCase):
    def test_no_selection_is_every_row(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, [], [])), _names(_ROWS))

    def test_a_target_selects_its_rows_in_declared_order(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, ["web-debug"], [])), ["publish", "node", "browser", "after-browser"])
        self.assertEqual(_names(matrix.select(_ROWS, ["desktop", "gate"], [])), ["native", "gate"])

    def test_a_family_selects_every_target_of_it(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, ["web"], [])), _names(matrix.select(_ROWS, ["web-debug", "web-release"], [])))
        self.assertEqual(_names(matrix.select(_ROWS, ["web"], [])), ["publish", "node", "browser", "after-browser", "other-web"])

    def test_a_row_brings_what_it_needs_transitively(self) -> None:
        self.assertEqual(_names(matrix.select(_ROWS, [], ["after-browser"])), ["publish", "browser", "after-browser"])
        self.assertEqual(_names(matrix.select(_ROWS, ["gate"], ["node"])), ["publish", "node", "gate"])

    def test_unknown_names_are_refused(self) -> None:
        with self.assertRaises(matrix.SelectionError) as refused:
            matrix.select(_ROWS, ["mobile"], [])
        self.assertIn("(targets: desktop, web, web-debug, web-release, ios-simulator, gate)", str(refused.exception))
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


class Partition(unittest.TestCase):
    def test_named_rows_split_into_those_that_run_and_those_reported_not_run(self) -> None:
        runnable, not_run = matrix.partition(matrix.select(_ROWS, [], ["node", "after-browser"]), W)
        self.assertEqual(_names(runnable), ["publish", "node"])
        self.assertEqual(sorted(not_run), ["after-browser", "browser"])
        self.assertEqual(not_run["browser"], "no channel")

    def test_a_selection_with_nothing_to_run_is_refused_naming_each_reason(self) -> None:
        with self.assertRaises(matrix.SelectionError) as refused:
            matrix.partition([row for row in _ROWS if row.name in ("browser", "after-browser")], W)
        self.assertIn("browser: no channel", str(refused.exception))


class Unions(unittest.TestCase):
    def test_needs_and_build_follow_the_selection(self) -> None:
        web = matrix.select(_ROWS, ["web-debug"], [])
        self.assertEqual(matrix.toolchain_needs(web), toolchains.BUILD | {toolchains.Need.NODE, toolchains.Need.CHROME})
        self.assertEqual(matrix.scons_targets(web), ["build", "build-threads"])
        desktop = matrix.select(_ROWS, ["desktop"], [])
        self.assertEqual(matrix.toolchain_needs(desktop), toolchains.BUILD | {toolchains.Need.SOFTWARE_VULKAN})
        self.assertEqual(matrix.scons_targets(desktop), ["build"])

    def test_the_ios_simulator_builds_none_of_the_other_targets(self) -> None:
        simulated = matrix.select(_ROWS, ["ios-simulator"], [])
        self.assertEqual(matrix.scons_targets(simulated), [])
        self.assertEqual(matrix.toolchain_needs(simulated), {toolchains.Need.RUST, toolchains.Need.IOS_SIMULATOR_NATIVE, toolchains.Need.SIMULATOR})
        # Together with another target's rows, that one's build is made too.
        self.assertEqual(matrix.scons_targets(matrix.select(_ROWS, ["ios-simulator", "desktop"], [])), ["build"])

    def test_every_family_has_a_base(self) -> None:
        self.assertEqual(set(matrix.BASES), set(matrix.TargetFamily))


@functools.cache
def _test_all() -> types.ModuleType:
    path = os.path.join(util.repo_root(), "tools", "test-all.py")
    spec = importlib.util.spec_from_file_location("buckminster_test_all_rows", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _real_rows() -> Sequence[matrix.Row[object]]:
    rows: Sequence[matrix.Row[object]] = getattr(_test_all(), "ROWS")
    return rows


def _rows_for(project_dirs: list[str]) -> Sequence[matrix.Row[object]]:
    """test-all's whole matrix as it would be with these projects."""
    derive: Callable[[list[str]], Sequence[matrix.Row[object]]] = getattr(_test_all(), "_rows")
    return derive(project_dirs)


def _validate(rows: Sequence[matrix.Row[object]]) -> None:
    """The scheduler's own check on the rows: unique names, needs on rows declared earlier, known holds."""
    sections.validate([sections.Section(row.name, (), needs=row.needs, holds=row.holds) for row in rows], sections.HOLDS)


def _ci_lines() -> list[str]:
    with open(os.path.join(util.repo_root(), ".github", "workflows", "ci.yml"), encoding="utf-8") as handle:
        return handle.read().splitlines()


def _ci_targets() -> list[str]:
    """The target list ci.yml's jobs share through its `&targets` anchor, written as a one-line flow sequence so this can read it without a YAML parser."""
    path = os.path.join(util.repo_root(), ".github", "workflows", "ci.yml")
    lines = [line for line in _ci_lines() if "&targets [" in line]
    if len(lines) != 1:
        raise AssertionError(f"{path} should hold exactly one `&targets [...]` line, the target list its jobs share; found {len(lines)}")
    listed = lines[0].split("&targets [", 1)[1].split("]", 1)[0]
    return [item.strip() for item in listed.split(",") if item.strip()]


def _ci_macos_targets() -> list[str]:
    """The macOS job's own target list, the one job that doesn't take `&targets`, also a one-line flow sequence."""
    lines = [line.strip() for line in _ci_lines() if line.strip().startswith("target: [")]
    if len(lines) != 1:
        raise AssertionError(f"ci.yml should hold exactly one `target: [...]` line, the macOS job's; found {len(lines)}")
    return [item.strip() for item in lines[0].removeprefix("target: [").removesuffix("]").split(",") if item.strip()]


def _ci_android_targets() -> list[str]:
    """The target of the job for the Android emulator, which only Linux runs: a job of its own, as nothing else its machine does leaves room for what it installs."""
    lines = [line for line in _ci_lines() if f"test-all --target {matrix.ANDROID_EMULATOR.name}" in line]
    if len(lines) != 1:
        raise AssertionError(f"ci.yml should run test-all --target {matrix.ANDROID_EMULATOR.name} in exactly one job; found {len(lines)}")
    return [matrix.ANDROID_EMULATOR.name]


def _targets_on(platform: matrix.Platform) -> list[str]:
    """The targets with a row `platform` can run, as CI runs it (the desktop opt-in set), the gates aside: what its job must list."""
    with unittest.mock.patch.dict(os.environ, {matrix.DESKTOP_OPT_IN: "1"}):
        rows = _real_rows()
        unrunnable = matrix.unrunnable(rows, platform)
        return sorted({row.target.name for row in rows if row.name not in unrunnable and row.target != matrix.GATE})


def _ci_arm64_targets() -> tuple[list[str], list[str]]:
    """The ARM64 jobs' target lists, a scheduled run's and a push's: JSON arrays in the one expression, shared through its `&arm64_targets` anchor, that picks between them, the weekly run's first."""
    lines = [line for line in _ci_lines() if "target: &arm64_targets ${{ fromJSON(github.event_name == 'schedule' && " in line]
    if len(lines) != 1:
        raise AssertionError(f"ci.yml should hold exactly one `target: &arm64_targets ${{{{ fromJSON(...) }}}}` line, the list its ARM64 jobs share; found {len(lines)}")
    scheduled, pushed = [json.loads(text) for text in re.findall(r"'(\[.*?\])'", lines[0])]
    return scheduled, pushed


# The CI jobs whose target is a matrix's, as (platform, targets): Linux and Windows take one shared list, the ARM64 ones another, macOS its own.
def _ci_jobs() -> list[tuple[matrix.Platform, list[str]]]:
    return [(matrix.Platform.LINUX, _ci_targets()), (matrix.Platform.WINDOWS, _ci_targets()), (matrix.Platform.WINDOWS, _ci_arm64_targets()[0]), (matrix.Platform.MACOS, _ci_macos_targets()), (matrix.Platform.LINUX, _ci_arm64_targets()[0])]


class RealRows(unittest.TestCase):
    def test_names_are_unique_and_needs_name_rows(self) -> None:
        rows = _real_rows()
        names = _names(rows)  # pyright: ignore[reportArgumentType]
        self.assertEqual(len(names), len(set(names)))
        for row in rows:
            for need in row.needs:
                self.assertIn(need, names, f"{row.name} needs unknown row {need}")

    def test_the_scheduler_takes_the_rows(self) -> None:
        _validate(_real_rows())

    def test_every_row_runs_on_some_platform(self) -> None:
        # As CI runs (the desktop opt-in set): a row no platform can run is one nobody runs.
        rows = _real_rows()
        with unittest.mock.patch.dict(os.environ, {matrix.DESKTOP_OPT_IN: "1"}):
            unrunnable = [matrix.unrunnable(rows, platform) for platform in matrix.Platform]
        for row in rows:
            self.assertFalse(all(row.name in reasons for reasons in unrunnable), f"no platform runs {row.name}")

    def test_linux_runs_every_row_but_the_macos_ones(self) -> None:
        # Linux is the platform the matrix runs on; only what macOS alone has, its browser, its app-wide Quit and the iOS Simulator, takes rows away from it.
        reasons = matrix.unrunnable(_real_rows(), matrix.Platform.LINUX)
        with unittest.mock.patch.dict(os.environ, {matrix.DESKTOP_OPT_IN: "1"}):
            macos_reasons = matrix.unrunnable(_real_rows(), matrix.Platform.MACOS)
        self.assertTrue(reasons)
        for name in reasons:
            self.assertNotIn(name, macos_reasons, f"{name} runs on neither Linux nor macOS")

    def test_every_web_variant_has_a_target(self) -> None:
        variants = getattr(_test_all(), "WEB_VARIANTS")
        targets = {row.target for row in _real_rows()}
        self.assertEqual(targets, {matrix.DESKTOP, matrix.IOS_SIMULATOR, matrix.ANDROID_EMULATOR, matrix.GATE} | {matrix.web_target(variant) for variant in variants})

    def test_needs_stay_in_their_target(self) -> None:
        # A need in another target would run in that target's CI job and again in this one's.
        rows = _real_rows()
        by_name = {row.name: row for row in rows}
        for row in rows:
            for need in row.needs:
                self.assertEqual(by_name[need].target, row.target, f"{row.name} needs {need}, which is in another target")

    def test_ci_runs_every_target(self) -> None:
        # The gates ride in each host's desktop job (--target gate there), so the lists name the rest: Linux and Windows share one, macOS has its own, and the Android emulator's job names its target itself.
        self.assertEqual(sorted(_ci_targets() + _ci_android_targets()), _targets_on(matrix.Platform.LINUX))
        self.assertEqual(sorted(_ci_targets()), _targets_on(matrix.Platform.WINDOWS))
        self.assertEqual({target for _, targets in _ci_jobs() for target in targets} | set(_ci_android_targets()), {row.target.name for row in _real_rows()} - {matrix.GATE.name})
        target_lines = [line.strip() for line in _ci_lines() if line.strip().startswith("target:")]
        self.assertEqual(len(target_lines), len(_ci_jobs()))
        self.assertTrue(target_lines[0].startswith("target: &targets ["), target_lines[0])
        self.assertEqual(target_lines[1], "target: *targets")
        self.assertEqual(target_lines[-1], "target: *arm64_targets")
        self.assertEqual(len([line for line in _ci_lines() if "matrix.target == 'desktop' && '--target gate'" in line]), len(_ci_jobs()))

    def test_arm64_runs_the_desktop_on_a_push_and_every_target_weekly(self) -> None:
        # What a web build makes doesn't depend on the machine that built it, so a push doesn't build it again on ARM64; the weekly run does, since the compilers there are builds of their own.
        scheduled, pushed = _ci_arm64_targets()
        self.assertEqual(scheduled, _ci_targets())
        self.assertEqual(pushed, [matrix.DESKTOP.name])

    def test_macos_runs_only_the_safari_desktop_ios_simulator_and_gate_rows_and_what_they_need(self) -> None:
        rows = _real_rows()
        by_name = {row.name: row for row in rows}
        with unittest.mock.patch.dict(os.environ, {matrix.DESKTOP_OPT_IN: "1"}):
            unrunnable = matrix.unrunnable(rows, matrix.Platform.MACOS)
        runnable = [row for row in rows if row.name not in unrunnable]
        scoped = [row for row in runnable if toolchains.Need.SAFARI in row.toolchains or row.target in (matrix.DESKTOP, matrix.IOS_SIMULATOR, matrix.GATE)]
        self.assertTrue(any(toolchains.Need.SAFARI in row.toolchains for row in scoped))
        self.assertTrue(any(row.target == matrix.DESKTOP for row in scoped))
        self.assertTrue(any(row.target == matrix.IOS_SIMULATOR for row in scoped))
        self.assertTrue(any(row.target == matrix.GATE for row in scoped))
        needed = {need for row in scoped for need in row.needs}
        needed |= {need for name in list(needed) for need in by_name[name].needs}
        self.assertEqual({row.name for row in runnable} - {row.name for row in scoped}, needed - {row.name for row in scoped})

    def test_the_macos_job_runs_every_target_macos_can(self) -> None:
        self.assertEqual(sorted(_ci_macos_targets()), _targets_on(matrix.Platform.MACOS))

    def test_ci_cache_family_follows_the_web_prefix(self) -> None:
        # ci.yml's CACHE_FAMILY takes a target's family from its name: web- for the web family, and the name itself for the others.
        for row in _real_rows():
            if row.target.family == matrix.TargetFamily.WEB:
                self.assertTrue(row.target.name.startswith("web-"), row.target.name)
            else:
                self.assertEqual(row.target.name, row.target.family.value)

    def test_every_ci_job_has_a_row_it_can_run(self) -> None:
        # As CI runs: with the desktop opt-in set. A job whose every row is NOT RUN fails ("none of the selected rows can run").
        with unittest.mock.patch.dict(os.environ, {matrix.DESKTOP_OPT_IN: "1"}):
            for platform, targets in _ci_jobs():
                for target in targets:
                    selected = matrix.select(_real_rows(), [target], [])
                    unrunnable = matrix.unrunnable(selected, platform)
                    self.assertTrue([row for row in selected if row.name not in unrunnable], f"{platform.value} can run none of {target}'s rows")


class AbsentSimulator(unittest.TestCase):
    def _not_run(self, usable: bool, platform: matrix.Platform) -> set[str]:
        """The rows a run of everything reports NOT RUN beyond those the platform never runs."""
        module = _test_all()
        without: Callable[[Sequence[matrix.Row[object]], matrix.Platform], Sequence[matrix.Row[object]]] = getattr(module, "_without_absent_simulator")
        with unittest.mock.patch.object(getattr(module, "simulator"), "usable", return_value=usable):
            rows = without(_real_rows(), platform)
        return set(matrix.unrunnable(rows, platform)) - set(matrix.unrunnable(_real_rows(), platform))

    def test_a_mac_without_a_simulator_still_runs_everything_else(self) -> None:
        simulated = {row.name for row in _real_rows() if row.target == matrix.IOS_SIMULATOR}
        self.assertTrue(simulated)
        self.assertEqual(self._not_run(False, matrix.Platform.MACOS), simulated)
        self.assertEqual(self._not_run(True, matrix.Platform.MACOS), set())


class ProjectRows(unittest.TestCase):
    def test_each_project_gets_a_desktop_run_a_headless_run_and_a_published_web_run_per_browser(self) -> None:
        rows = _rows_for([os.path.join("engine", "demo", "zeta")])
        _validate(rows)
        self.assertEqual([name for name in _names(rows) if name.startswith("project-")], ["project-desktop-zeta", "project-headless-zeta", "project-ios-zeta", "project-android-zeta", "project-web-publish-zeta", "project-web-zeta", "project-web-zeta-firefox", "project-web-zeta-safari"])  # pyright: ignore[reportArgumentType]
        by_name = {row.name: row for row in rows}
        self.assertEqual(by_name["project-web-zeta-firefox"].needs, ("project-web-publish-zeta",))

    def test_no_projects_is_a_failing_row_in_a_matrix_that_still_runs(self) -> None:
        rows = _rows_for([])
        _validate(rows)
        found = [row for row in rows if row.name.startswith("project-")]
        self.assertEqual(len(found), 1)
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertFalse(found[0].run(None))


class AndroidRows(unittest.TestCase):
    """What a run makes of the Android rows, on a machine that has the emulator's platform."""

    def _selected(self, unusable: str | None) -> dict[str, str]:
        module = _test_all()
        without: Callable[[Sequence[matrix.Row[object]]], Sequence[matrix.Row[object]]] = getattr(module, "_without_unusable_android")
        with unittest.mock.patch.object(androidsdk, "unusable", return_value=unusable), unittest.mock.patch.object(matrix.Platform, "current", return_value=matrix.Platform.LINUX):
            return matrix.unrunnable(without(_real_rows()), matrix.Platform.LINUX)

    def test_only_they_wait_for_the_license_and_say_so(self) -> None:
        android = {row.name for row in _real_rows() if matrix.toolchain_needs([row]) & toolchains.ANDROID_NEEDS}
        self.assertTrue(android)
        accepted = self._selected(None)
        self.assertFalse(android & set(accepted))
        refused = self._selected("not accepted yet")
        self.assertEqual(set(refused) - set(accepted), android)
        for name in android:
            self.assertIn("not accepted yet", refused[name])

    def test_ci_readies_the_job_that_runs_them(self) -> None:
        # The steps that insist on the license and open /dev/kvm name the job's target, which a row moving to another would leave behind. The android job runs nothing else, so it asks nothing.
        targets = {row.target.name for row in _real_rows() if matrix.toolchain_needs([row]) & toolchains.ANDROID_NEEDS} & set(_ci_targets())
        conditions = [line for line in _ci_lines() if line.strip().startswith("if: ") and androidsdk.ACCEPT_ENV in line]
        self.assertEqual(len(conditions), 2)
        for line in conditions:
            self.assertEqual([target for target in _ci_targets() if f"'{target}'" in line], sorted(targets), line)

    def test_a_row_on_the_device_holds_it(self) -> None:
        row = _row("on-device", WEB_A, extra=frozenset({toolchains.Need.ANDROID_DEVICE}))
        self.assertEqual(matrix.holds_on(row, matrix.Platform.LINUX), ("android",))
        self.assertIn("android", sections.HOLDS)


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
        return matrix.Row("shows", WEB_A, lambda _: True, holds=("cargo",), desktop=True)

    def test_a_desktop_row_needs_the_opt_in_on_a_shared_desktop_only(self) -> None:
        rows = [self._desktop_row(), _row("needs-it", WEB_A, needs=("shows",))]
        for shared in (W, matrix.Platform.MACOS):
            reasons = matrix.unrunnable(rows, shared)
            self.assertEqual(set(reasons), {"shows", "needs-it"})
            self.assertIn(matrix.DESKTOP_OPT_IN, reasons["shows"])
        self.assertEqual(matrix.unrunnable(rows, matrix.Platform.LINUX), {})

    def test_the_opt_in_lets_it_run(self) -> None:
        os.environ[matrix.DESKTOP_OPT_IN] = "1"
        self.assertEqual(matrix.unrunnable([self._desktop_row()], W), {})
        self.assertEqual(matrix.unrunnable([self._desktop_row()], matrix.Platform.MACOS), {})

    def test_a_desktop_row_holds_the_desktop_on_a_shared_desktop_only(self) -> None:
        self.assertEqual(matrix.holds_on(self._desktop_row(), W), ("cargo", "desktop"))
        self.assertEqual(matrix.holds_on(self._desktop_row(), matrix.Platform.MACOS), ("cargo", "desktop"))
        self.assertEqual(matrix.holds_on(self._desktop_row(), matrix.Platform.LINUX), ("cargo",))

    def test_the_desktop_hold_exists(self) -> None:
        self.assertIn("desktop", sections.HOLDS)

    def test_a_row_running_a_browser_holds_the_browser_on_windows_only(self) -> None:
        for browser in (toolchains.Need.CHROME, toolchains.Need.FIREFOX):
            row: matrix.Row[None] = matrix.Row("page", WEB_A, lambda _: True, holds=("cargo",), toolchains=frozenset({browser, toolchains.Need.SOFTWARE_VULKAN}))
            with self.subTest(browser=browser):
                self.assertEqual(matrix.holds_on(row, W), ("cargo", "browser"))
                self.assertEqual(matrix.holds_on(row, matrix.Platform.LINUX), ("cargo",))
        self.assertEqual(matrix.holds_on(_row("node", WEB_A), W), ())
        self.assertIn("browser", sections.HOLDS)

    def test_a_safari_row_holds_safaridriver_wherever_it_runs(self) -> None:
        # safaridriver serves one session per machine.
        row: matrix.Row[None] = matrix.Row("page", WEB_A, lambda _: True, toolchains=frozenset({toolchains.Need.SAFARI}))
        self.assertEqual(matrix.holds_on(row, matrix.Platform.MACOS), ("browser", "safari"))
        self.assertIn("safari", sections.HOLDS)

    def test_a_row_in_the_simulator_holds_it(self) -> None:
        # A run boots one, and its family brings the need, so no row of it can forget the hold.
        self.assertEqual(matrix.holds_on(_row("simulated", matrix.IOS_SIMULATOR), matrix.Platform.MACOS), ("simulator",))
        self.assertIn("simulator", sections.HOLDS)

    def test_every_browser_counts_as_one_for_the_browser_hold(self) -> None:
        # matrix can't import browsers (browsers imports matrix), so the needs that mark a browser row are listed there, and pinned here.
        for browser in browsers.ALL:
            self.assertTrue(browser.needs & matrix.BROWSER_NEEDS, browser.name)


if __name__ == "__main__":
    unittest.main()
