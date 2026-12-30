"""Unit tests for the runs of the test projects that coverage counts: which runs a project gets, and that one leaving no coverage fails."""

import contextlib
import io
import os
import tempfile
import unittest
from collections.abc import Callable
from unittest import mock

from lib import coverageruns
from lib import projectgen
from lib import util
from lib import windowsmoke


def _run(drive: Callable[[str], None]) -> tuple[int, str]:
    """coverageruns.main over one passing run, `drive`, which is given the temp dir coverlet would write into; returns the exit code and what it printed."""
    project = projectgen.discover_test_projects(util.repo_root())[0]
    with tempfile.TemporaryDirectory() as directory:
        def passing() -> windowsmoke.Outcome:
            drive(directory)
            return windowsmoke.Outcome("", "", [])
        output = io.StringIO()
        with mock.patch.dict(os.environ), mock.patch.object(tempfile, "tempdir", directory), mock.patch.object(coverageruns, "runs", return_value=[coverageruns.Run("test-run", passing)]), contextlib.redirect_stdout(output):
            code = coverageruns.main("dotnet", os.path.join(directory, "Test.dll"), project, os.path.join(directory, "profiles"))
        return code, output.getvalue()


def _profile(directory: str) -> None:
    path = os.environ["LLVM_PROFILE_FILE"]
    os.makedirs(os.path.dirname(path))
    with open(path, "w", encoding="utf-8"):
        pass


def _hits(directory: str) -> None:
    with open(os.path.join(directory, "Buckminster.Host.Desktop_0123"), "w", encoding="utf-8"):
        pass


class Evidence(unittest.TestCase):
    def test_a_run_leaving_both_languages_coverage_passes(self) -> None:
        def drive(directory: str) -> None:
            _profile(directory)
            _hits(directory)
        self.assertEqual(_run(drive)[0], 0)

    def test_a_passing_run_that_left_either_out_fails_by_name(self) -> None:
        for drive, language in ((_profile, "C#"), (_hits, "Rust")):
            code, output = _run(drive)
            self.assertEqual(code, 1, language)
            self.assertIn("test-run", output)
            self.assertIn(language, output)


class Runs(unittest.TestCase):
    def test_every_test_project_is_opened_in_a_window_and_one_is_scripted(self) -> None:
        scripted = 0
        for project_dir in projectgen.discover_test_projects(util.repo_root()):
            names = [run.name for run in coverageruns.runs("dotnet", "Test.dll", projectgen.plan(project_dir, util.repo_root()))]
            self.assertIn("windowed", names, project_dir)
            scripted += len(names) > 1
        # A renamed project would otherwise fall back to the generic run without a word.
        self.assertEqual(scripted, 1)


if __name__ == "__main__":
    unittest.main()
