"""Unit tests for CI's cache definitions (lib/cicaches.py): keys that follow their sources, and what each cache holds."""

# pyright: reportPrivateUsage=false

import itertools
import os
import subprocess
import tempfile
import unittest
from unittest import mock

from lib import androidsdk
from lib import cicaches
from lib import provision
from lib import rustc
from lib import toolchains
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

    def test_a_dxc_built_from_source_is_cached_apart_and_outlives_other_pins_and_runner_images(self) -> None:
        repo = util.repo_root()
        excluded = f"!{provision.LOCAL_DIRNAME}/dxc"
        with mock.patch.object(cicaches, "_builds_dxc", return_value=True):
            self.assertIn(excluded, cicaches.paths_of("tools", repo))
            self.assertFalse(set(cicaches.sources_of("dxc", repo)) & set(cicaches.sources_of("tools", repo)))
        with mock.patch.object(cicaches, "_builds_dxc", return_value=False):
            self.assertNotIn(excluded, cicaches.paths_of("tools", repo))
            self.assertLessEqual(set(cicaches.sources_of("dxc", repo)), set(cicaches.sources_of("tools", repo)))
        keys: list[dict[str, str]] = []
        for image in ("test-image-1", "test-image-2"):
            with mock.patch.dict(os.environ, {"ImageVersion": image}):
                keys.append({name: cicaches.key_of(name, repo, ["global.json"]) for name in ("tools", "dxc")})
        self.assertEqual(keys[0]["dxc"], keys[1]["dxc"])
        self.assertNotEqual(keys[0]["tools"], keys[1]["tools"])

    def test_no_cache_holds_a_directory_it_excludes_part_of(self) -> None:
        # The exclusion would do nothing: the directory goes into the archive whole.
        for name, builds_dxc in itertools.product(cicaches.NAMES, (True, False)):
            with mock.patch.object(cicaches, "_builds_dxc", return_value=builds_dxc):
                paths = cicaches.paths_of(name, util.repo_root())
            for excluded in [path[1:] for path in paths if path.startswith("!")]:
                self.assertIn(f"{os.path.dirname(excluded)}/*", paths)
                self.assertFalse([path for path in paths if excluded.startswith(path + "/")], f"{name}: !{excluded} is inside a path the cache holds")

    def test_the_tools_cache_leaves_out_every_android_download(self) -> None:
        self.assertIn(f"!{provision.LOCAL_DIRNAME}/{androidsdk.INSTALL_PREFIX}*", cicaches.paths_of("tools", util.repo_root()))
        for artifact in (*(package.artifact for package in (*androidsdk.DEVICE_PACKAGES, *androidsdk.BUILD_PACKAGES)), toolchains.CHROMIUM_ANDROID):
            self.assertTrue(artifact.name.startswith(androidsdk.INSTALL_PREFIX), artifact.name)

    def test_the_tools_cache_holds_the_pinned_rust_toolchain_only(self) -> None:
        paths = cicaches.paths_of("tools", util.repo_root())
        self.assertIn(f"~/.rustup/toolchains/{rustc.pinned_channel(util.repo_root())}-*", paths)
        self.assertIn(f"!{provision.LOCAL_DIRNAME}/cache", paths)


if __name__ == "__main__":
    unittest.main()
