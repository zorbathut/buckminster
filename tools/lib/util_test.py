"""Unit tests for util's path test and git listing."""

import ntpath
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

from lib import util


class IsUnder(unittest.TestCase):
    def test_the_root_and_what_is_inside_it_are_and_a_sibling_sharing_its_name_is_not(self) -> None:
        with tempfile.TemporaryDirectory() as root:
            self.assertTrue(util.is_under(root, root))
            self.assertTrue(util.is_under(os.path.join(root, "a", "b"), root))
            self.assertFalse(util.is_under(root + "-other", root))
            self.assertFalse(util.is_under(os.path.dirname(root), root))

    # With Windows' path rules on every platform, where paths may have no common root at all.
    @mock.patch.object(os, "path", ntpath)
    def test_a_path_on_another_drive_is_not(self) -> None:
        self.assertFalse(util.is_under(r"C:\Users\someone\.rustup\toolchains\1.0", r"D:\checkout\.tools"))
        self.assertTrue(util.is_under(r"d:\Checkout\.tools\rustup", r"D:\checkout\.tools"))
        self.assertTrue(util.is_under(r"D:\checkout", "D:\\"))


class GitLsFiles(unittest.TestCase):
    def test_paths_come_whole_relative_and_slash_separated(self) -> None:
        with tempfile.TemporaryDirectory() as tree:
            subprocess.run(["git", "init", "-q"], cwd=tree, check=True)
            listed = ["Jeu été/Gałąź.csproj", "My Game/a name, été.props", "plain.txt"]
            if sys.platform != "win32":
                # A name git quotes for its quote, which Windows can't create.
                listed.append("My Game/a \"quoted\" name.props")
            for relative in listed:
                path = os.path.join(tree, *relative.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8") as handle:
                    handle.write(relative)
            subprocess.run(["git", "add", "-A"], cwd=tree, check=True)
            self.assertEqual(sorted(util.git_ls_files(tree, [])), sorted(listed))
            self.assertEqual(util.git_ls_files(tree, ["--", "*.csproj"]), [listed[0]])

    def test_a_failing_listing_raises(self) -> None:
        with tempfile.TemporaryDirectory() as tree:
            with self.assertRaises(util.GitError):
                util.git_ls_files(tree, ["--error-unmatch", "missing"])


if __name__ == "__main__":
    unittest.main()
