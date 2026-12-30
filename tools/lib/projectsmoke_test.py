"""Unit tests for the generic project smokes' verdicts."""

import os
import unittest

from lib import projectsmoke
from lib import util
from lib import websmoke

_PRESENT = f"[Info] buckminster_rll::surface ./src/rll/rust/surface.rs:1 render_surface_present: surface 0x1 {websmoke.FIRST_PRESENT}"
# Fixture modules: a project whose packages declare two, booted after a platform module.
_MODULES = ["Fixture.ModuleStage", "Fixture.ModuleGamepad"]
_INITIALIZED = f"[Info] cs ./src/core/cs/Engine.cs:1 {projectsmoke.MODULES_INITIALIZED} Fixture.ModulePlatform, Fixture.ModuleStage, Fixture.ModuleGamepad"
_READY = f"[Info] cs ./src/core/cs/Engine.cs:1 {projectsmoke.ENGINE_READY}"
_CLEAN = f"{_INITIALIZED}\n{_PRESENT}\nBuckminster Test: finished after 12 ticks, shutting down clean\nBUCKMINSTER-EXIT ticks=12\n"


class JudgeDesktop(unittest.TestCase):
    def test_a_clean_run_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_desktop(0, _CLEAN, "", _MODULES), [])

    def test_any_tick_count_from_one_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_desktop(0, _CLEAN.replace("ticks=12", "ticks=1"), "", _MODULES), [])

    def test_each_failure_fails_alone(self) -> None:
        cases = {
            "a nonzero exit": (134, _CLEAN, ""),
            "no sentinel": (0, f"{_INITIALIZED}\n{_PRESENT}\n", ""),
            "a sentinel inside a line": (0, f"{_INITIALIZED}\n{_PRESENT}\nsaid BUCKMINSTER-EXIT ticks=12\n", ""),
            "no ticks": (0, _CLEAN.replace("ticks=12", "ticks=0"), ""),
            "no first present": (0, _CLEAN.replace(websmoke.FIRST_PRESENT, "configured"), ""),
            "no record of the initialized modules": (0, _CLEAN.replace(projectsmoke.MODULES_INITIALIZED, "modules configured:"), ""),
            "a package module that never initialized": (0, _CLEAN.replace(", Fixture.ModuleGamepad", ""), ""),
            "anything on stderr": (0, _CLEAN, "[Warn] cs something\n"),
        }
        for name, (returncode, stdout, stderr) in cases.items():
            with self.subTest(name):
                self.assertEqual(len(projectsmoke.judge_desktop(returncode, stdout, stderr, _MODULES)), 1)

    def test_every_reason_is_reported_and_each_reads_differently(self) -> None:
        reasons = projectsmoke.judge_desktop(1, "", "boom\n", _MODULES)
        self.assertEqual(len(reasons), 5)
        self.assertEqual(len(set(reasons)), 5)


class JudgeModules(unittest.TestCase):
    def test_a_project_without_package_modules_needs_only_the_record(self) -> None:
        self.assertEqual(projectsmoke.judge_desktop(0, _CLEAN, "", []), [])
        self.assertEqual(len(projectsmoke.judge_desktop(0, _CLEAN.replace(projectsmoke.MODULES_INITIALIZED, "modules configured:"), "", [])), 1)

    def test_a_name_counts_only_whole(self) -> None:
        for initialized in ("Fixture.ModulePlatform, Fixture.ModuleStage, Fixture.ModuleGamepadX", "Fixture.ModuleStage, Other.Fixture.ModuleGamepad"):
            with self.subTest(initialized):
                stdout = _CLEAN.replace(_INITIALIZED, f"[Info] cs {projectsmoke.MODULES_INITIALIZED} {initialized}")
                self.assertEqual(len(projectsmoke.judge_desktop(0, stdout, "", _MODULES)), 1)

    def test_the_failure_names_each_missing_module(self) -> None:
        reasons = projectsmoke.judge_desktop(0, _CLEAN.replace("Fixture.ModuleStage, Fixture.ModuleGamepad", "Fixture.ModuleOther"), "", _MODULES)
        self.assertEqual(len(reasons), 1)
        self.assertIn("Fixture.ModuleStage", reasons[0])
        self.assertIn("Fixture.ModuleGamepad", reasons[0])


class JudgeWeb(unittest.TestCase):
    def test_a_clean_console_that_presented_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_web([f"log: {_INITIALIZED}", f"log: {_PRESENT}"], _MODULES), [])

    def test_no_first_present_fails(self) -> None:
        self.assertEqual(len(projectsmoke.judge_web([f"log: {_INITIALIZED}", "log: [Info] render init"], _MODULES)), 1)

    def test_a_package_module_that_never_initialized_fails(self) -> None:
        self.assertEqual(len(projectsmoke.judge_web([f"log: {_INITIALIZED.replace(', Fixture.ModuleGamepad', '')}", f"log: {_PRESENT}"], _MODULES)), 1)

    def test_each_error_level_line_fails(self) -> None:
        for line in ("error: [Error] cs broke", "warning: [Warn] cs odd", "exception: TypeError", "assert: failed"):
            with self.subTest(line):
                self.assertEqual(len(projectsmoke.judge_web([f"log: {_INITIALIZED}", f"log: {_PRESENT}", line], _MODULES)), 1)


class FirstPresent(unittest.TestCase):
    def test_the_rll_logs_the_text_the_smokes_wait_for(self) -> None:
        # The two must agree and can't share code; a mismatch would fail every project row only after a full build.
        with open(os.path.join(util.repo_root(), "src", "rll", "rust", "surface.rs"), encoding="utf-8") as source:
            self.assertIn(f'const FIRST_PRESENT: &str = "{websmoke.FIRST_PRESENT}";', source.read())


class ModulesInitialized(unittest.TestCase):
    def test_the_engine_logs_the_text_the_smokes_read(self) -> None:
        # The two must agree and can't share code; a mismatch would fail every project row only after a full build.
        with open(os.path.join(util.repo_root(), "src", "core", "cs", "Engine.cs"), encoding="utf-8") as source:
            self.assertIn(f'const string ModulesInitialized = "{projectsmoke.MODULES_INITIALIZED}";', source.read())


class EngineReady(unittest.TestCase):
    def test_the_engine_logs_the_text_the_smokes_wait_for(self) -> None:
        # The two must agree and can't share code; a mismatch would fail every headless row only after a full build.
        with open(os.path.join(util.repo_root(), "src", "core", "cs", "Engine.cs"), encoding="utf-8") as source:
            self.assertIn(f'const string Ready = "{projectsmoke.ENGINE_READY}";', source.read())


class JudgeHeadless(unittest.TestCase):
    _RUNNING = f"{_INITIALIZED}\n{_READY}\n"

    def test_a_run_still_going_with_every_module_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_headless(None, self._RUNNING, "", _MODULES), [])

    def test_a_run_that_exited_clean_passes(self) -> None:
        self.assertEqual(projectsmoke.judge_headless(0, f"{self._RUNNING}BUCKMINSTER-EXIT ticks=100\n", "", _MODULES), [])

    def test_each_failure_fails_alone(self) -> None:
        cases = {
            "a missing module": (None, self._RUNNING.replace("Fixture.ModuleGamepad", "Fixture.ModuleOther"), ""),
            "no modules record": (None, f"{_READY}\n", ""),
            "an engine never ready": (None, f"{_INITIALIZED}\n", ""),
            "a warning": (None, self._RUNNING, "[Warn] cs ./x.cs:1 careful\n"),
            "a nonzero exit": (134, f"{self._RUNNING}BUCKMINSTER-EXIT ticks=100\n", ""),
            "an exit with no sentinel": (0, self._RUNNING, ""),
        }
        for name, (returncode, stdout, stderr) in cases.items():
            with self.subTest(name):
                self.assertEqual(len(projectsmoke.judge_headless(returncode, stdout, stderr, _MODULES)), 1)


class JudgeIos(unittest.TestCase):
    _DREW = f"{_INITIALIZED}\n[Info] rs surface.rs:1 render surface 0x1 {websmoke.FIRST_PRESENT}\n"

    def test_a_run_still_going_passes_and_one_that_ended_needs_its_sentinel(self) -> None:
        self.assertEqual(projectsmoke.judge_phone(False, False, self._DREW, "", _MODULES), [])
        self.assertEqual(projectsmoke.judge_phone(True, False, f"{self._DREW}BUCKMINSTER-EXIT ticks=100\n", "", _MODULES), [])
        self.assertEqual(len(projectsmoke.judge_phone(True, False, self._DREW, "", _MODULES)), 1)

    def test_only_a_headless_run_needs_no_frame(self) -> None:
        self.assertEqual(projectsmoke.judge_phone(False, True, f"{_INITIALIZED}\n{_READY}", "", _MODULES), [])
        self.assertEqual(len(projectsmoke.judge_phone(False, False, _INITIALIZED, "", _MODULES)), 1)


if __name__ == "__main__":
    unittest.main()
