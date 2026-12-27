"""Unit tests for buildtype: the four types derive the cargo profile, configurations, lane and native dir each layer builds with, and the default builds exactly where a plain build does."""

import os
import unittest

from lib import buildtype
from lib import cargodirs
from lib import matrix
from lib import util
from lib.arch import Arch
from lib.buildtype import BuildType


class Derivation(unittest.TestCase):
    def test_each_type_debugs_one_layer_further_down_the_order(self) -> None:
        # Each layer's debuggability, game > engine > third-party: a type may only debug a layer if it debugs every layer above it, and the four types are the four such cuts, one per depth.
        depths: list[int] = []
        for build_type in BuildType:
            with self.subTest(build_type=build_type.value):
                game = build_type.game_configuration == "Debug"
                engine = not build_type.engine_optimized
                self.assertEqual(engine, build_type.cargo_profile != "release", "the engine's C# and Rust debug together")
                third_party = build_type.cargo_profile == "dev-all"
                self.assertTrue(game >= engine >= third_party)
                depths.append(game + engine + third_party)
        self.assertEqual(depths, [0, 1, 2, 3])

    def test_the_default_builds_where_a_plain_build_does(self) -> None:
        root = util.repo_root()
        self.assertIs(buildtype.DEFAULT, BuildType.DEBUG_ENGINE)
        self.assertEqual(buildtype.DEFAULT.native_dir(root), cargodirs.dev_desktop_dir(root))
        self.assertEqual(buildtype.DEFAULT.msbuild_properties("Desktop.csproj", root), [])
        # src/NativeDesktop.props' own default dir, which a build passing no BuckminsterNativeDir uses.
        with open(os.path.join(root, "src", "NativeDesktop.props"), encoding="utf-8") as handle:
            self.assertIn("$(MSBuildThisFileDirectory)" + os.path.relpath(cargodirs.dev_desktop_dir(root), os.path.join(root, "src")).replace(os.sep, "/") + "/", handle.read())

    def test_every_other_type_builds_apart_with_its_own_native_library(self) -> None:
        root = util.repo_root()
        others = [build_type for build_type in BuildType if build_type is not buildtype.DEFAULT]
        lanes = [build_type.lane for build_type in others]
        self.assertNotIn(None, lanes)
        self.assertEqual(len(set(lanes)), len(lanes))
        for build_type in others:
            with self.subTest(build_type=build_type.value):
                properties = build_type.msbuild_properties("Desktop.csproj", root)
                self.assertIn(f"-p:Configuration={build_type.game_configuration}", properties)
                self.assertIn(f"-p:BuckminsterNativeDir={build_type.native_dir(root).replace(os.sep, '/')}/", properties)
                self.assertEqual("-p:BuckminsterEngineOptimized=true" in properties, build_type.engine_optimized)

    def test_the_vocabulary_is_every_type_by_its_name(self) -> None:
        entries = buildtype.entries(matrix.Host(matrix.Platform.LINUX, Arch.X64))
        self.assertEqual([entry.value for entry in entries], list(BuildType))
        self.assertEqual([entry.name for entry in entries], ["release", "debug-game", "debug-engine", "debug-all"])
        self.assertTrue(all(entry.unavailable is None and entry.note for entry in entries))


if __name__ == "__main__":
    unittest.main()
