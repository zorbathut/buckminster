"""Unit tests for the suite lists' agreement with the tree."""

import glob
import os
import unittest

from lib import suites
from lib import util


class CsTestProjectsTest(unittest.TestCase):
    def test_every_test_project_the_build_autodetects_is_in_the_solution(self) -> None:
        # src/Directory.Build.props makes any project under a module's tests/cs a test project; coverage runs the solution's, so one missing from the solution would go unmeasured.
        on_disk = {os.path.normpath(path) for path in glob.glob(os.path.join(util.repo_root(), "src", "*", "tests", "cs", "*.csproj"))}
        # test-wasm's tests/cs holds sources the browser runner compiles in, not a project.
        self.assertEqual(on_disk, {os.path.normpath(path) for path in suites.cs_test_projects(util.repo_root())})


if __name__ == "__main__":
    unittest.main()
