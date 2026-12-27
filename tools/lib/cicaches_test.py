"""Unit tests for CI's cache definitions (lib/cicaches.py): keys that follow their sources, and what each cache holds."""

import os
import subprocess
import tempfile
import unittest

from lib import cicaches
from lib import provision
from lib import rustc
from lib import util


class CacheKeys(unittest.TestCase):
    def test_a_key_changes_with_its_sources_and_only_them(self) -> None:
        with tempfile.TemporaryDirectory() as repo:
            for name, content in (("pins.txt", "1"), ("code.py", "x"), ("other.txt", "unrelated")):
                with open(os.path.join(repo, name), "w", encoding="utf-8") as f:
                    f.write(content)
            sources = ["pins.txt", "code.py"]
            first = cicaches.key_of("tools", repo, sources)
            self.assertEqual(cicaches.key_of("tools", repo, list(reversed(sources))), first)
            with open(os.path.join(repo, "other.txt"), "w", encoding="utf-8") as f:
                f.write("changed")
            self.assertEqual(cicaches.key_of("tools", repo, sources), first)
            with open(os.path.join(repo, "pins.txt"), "w", encoding="utf-8") as f:
                f.write("2")
            self.assertNotEqual(cicaches.key_of("tools", repo, sources), first)
            self.assertNotEqual(cicaches.key_of("cargo", repo, sources), cicaches.key_of("tools", repo, sources))

    def test_the_nuget_cache_hashes_the_tracked_msbuild_files_whatever_their_names(self) -> None:
        with tempfile.TemporaryDirectory() as repo:
            subprocess.run(["git", "init", "-q"], cwd=repo, check=True)
            tracked = ["My Game/My Game.csproj", "Jeu \u00e9t\u00e9/Directory.Build.props", "global.json", "src/Engine.targets"]
            for relative in [*tracked, "notes.txt", "Untracked Game/Untracked.csproj"]:
                path = os.path.join(repo, *relative.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8") as f:
                    f.write(relative)
            subprocess.run(["git", "add", "--", *tracked, "notes.txt"], cwd=repo, check=True)
            sources = cicaches.sources_of("nuget", repo)
            self.assertEqual(sources, sorted(tracked))
            # Every source opens under the name listed.
            self.assertTrue(cicaches.key_of("nuget", repo, sources).startswith("nuget-"))

    def test_every_cache_names_sources_that_exist(self) -> None:
        repo = util.repo_root()
        for name in cicaches.NAMES:
            sources = cicaches.sources_of(name, repo)
            self.assertTrue(sources, f"cache {name} hashes nothing")
            for relative in sources:
                self.assertTrue(os.path.isfile(os.path.join(repo, relative)), f"cache {name}'s source {relative} doesn't exist")
        with self.assertRaises(ValueError):
            cicaches.sources_of("bogus", repo)

    def test_the_github_outputs_carry_each_caches_key_and_paths(self) -> None:
        text = cicaches.github_outputs(util.repo_root())
        for name in cicaches.NAMES:
            self.assertIn(f"\n{name}_key={name}-", "\n" + text)
            block = text.split(f"{name}_paths<<BUCKMINSTER_CACHE_PATHS\n", 1)[1].split("\nBUCKMINSTER_CACHE_PATHS\n", 1)[0]
            self.assertEqual(block.split("\n"), cicaches.paths_of(name, util.repo_root()))

    def test_no_cache_holds_a_directory_it_excludes_part_of(self) -> None:
        # The exclusion would do nothing: the directory goes into the archive whole.
        for name in cicaches.NAMES:
            paths = cicaches.paths_of(name, util.repo_root())
            for excluded in [path[1:] for path in paths if path.startswith("!")]:
                self.assertIn(f"{os.path.dirname(excluded)}/*", paths)
                self.assertFalse([path for path in paths if excluded.startswith(path + "/")], f"{name}: !{excluded} is inside a path the cache holds")

    def test_the_tools_cache_holds_the_pinned_rust_toolchain_only(self) -> None:
        paths = cicaches.paths_of("tools", util.repo_root())
        self.assertIn(f"~/.rustup/toolchains/{rustc.pinned_channel(util.repo_root())}-*", paths)
        self.assertIn(f"!{provision.LOCAL_DIRNAME}/cache", paths)


if __name__ == "__main__":
    unittest.main()
