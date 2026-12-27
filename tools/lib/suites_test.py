"""Unit tests for the suite lists' agreement with the tree."""

import glob
import json
import os
import re
import unittest

from lib import suites
from lib import util


class CsTestProjectsTest(unittest.TestCase):
    def test_every_test_project_the_build_autodetects_is_in_the_solution(self) -> None:
        # src/Directory.Build.props makes any project under a module's tests/cs a test project; coverage runs the solution's, so one missing from the solution would go unmeasured.
        on_disk = {os.path.normpath(path) for path in glob.glob(os.path.join(util.repo_root(), "src", "*", "tests", "cs", "*.csproj"))}
        # test-wasm's tests/cs holds sources the browser runner compiles in, not a project.
        self.assertEqual(on_disk, {os.path.normpath(path) for path in suites.cs_test_projects(util.repo_root())})


class RustNativeTest(unittest.TestCase):
    def test_every_crate_with_tests_is_in_a_suite(self) -> None:
        src = os.path.join(util.repo_root(), "src")
        with open(os.path.join(src, "Cargo.toml"), encoding="utf-8") as handle:
            # Each a list of strings on a line of its own, which reads as JSON (tomllib is newer than the oldest Python the tools run on).
            lists: dict[str, list[str]] = {name: json.loads(value) for name, value in re.findall(r"^(members|default-members) = (\[.*\])$", handle.read(), re.MULTILINE)}
        run = {f"buckminster-{member}" for member in lists["default-members"]} | {suite.package for suite in suites.RUST_NATIVE}
        for member in lists["members"]:
            sources = glob.glob(os.path.join(src, member, "rust", "**", "*.rs"), recursive=True) + glob.glob(os.path.join(src, member, "tests", "**", "*.rs"), recursive=True)
            tested = False
            for path in sources:
                with open(path, encoding="utf-8") as handle:
                    tested = tested or re.search(r"^\s*#\[(\w+::)?test\]", handle.read(), re.MULTILINE) is not None
            if tested:
                with self.subTest(member):
                    self.assertIn(f"buckminster-{member}", run)


if __name__ == "__main__":
    unittest.main()
