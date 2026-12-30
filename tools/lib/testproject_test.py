"""Unit tests for what `./tool.bat test-project` refuses; test-all's test-project-command row runs it for real."""

import contextlib
import io
import os
import tempfile
import unittest
from unittest import mock

from lib import cli
from lib import toolchains
from lib import util


class TestProjectTest(unittest.TestCase):
    def test_what_has_no_tests_to_run_is_refused_before_anything_is_installed(self) -> None:
        test_project = util.load_command("test-project")
        with tempfile.TemporaryDirectory() as empty:
            for directory in (os.path.join(util.repo_root(), "demo", "empty"), empty):
                with self.subTest(directory), mock.patch.object(toolchains, "ensure_toolchains", side_effect=AssertionError("installs first")), mock.patch.dict(os.environ, {util.INVOCATION_DIR_ENV: os.path.dirname(directory)}):
                    printed = io.StringIO()
                    with contextlib.redirect_stdout(printed), self.assertRaises(SystemExit) as raised:
                        test_project.run(cli.parse(test_project.CLI, "test-project", [os.path.basename(directory)], None))
                    self.assertEqual(raised.exception.code, 1)
                    self.assertIn(directory, printed.getvalue())


if __name__ == "__main__":
    unittest.main()
