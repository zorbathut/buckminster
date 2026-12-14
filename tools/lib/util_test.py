"""Unit tests for util's git listing."""

import os
import subprocess
import sys
import tempfile
import unittest

from lib import util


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
