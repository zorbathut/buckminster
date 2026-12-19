import os
import unittest
from unittest import mock

from lib import gpuvalidation
from lib import matrix
from lib import toolchains
from lib.gpuvalidation import Level

_SWITCH = gpuvalidation.GPU_VALIDATION_ENV


class Variables(unittest.TestCase):
    def test_the_engine_switch_is_always_set_to_the_level(self) -> None:
        for platform in matrix.Platform:
            for level in Level:
                self.assertEqual(gpuvalidation.variables(level, platform, None, {})[_SWITCH], level.value)

    def test_a_provisioned_layer_is_added_ahead_of_inherited_dirs(self) -> None:
        alone = gpuvalidation.variables(Level.ON, matrix.Platform.WINDOWS, "layers", {})
        self.assertEqual(alone["VK_ADD_LAYER_PATH"], "layers")
        joined = gpuvalidation.variables(Level.ON, matrix.Platform.WINDOWS, "layers", {"VK_ADD_LAYER_PATH": "theirs"})
        self.assertEqual(joined["VK_ADD_LAYER_PATH"], "layers" + os.pathsep + "theirs")

    def test_no_layer_path_without_a_provisioned_layer_or_validation(self) -> None:
        self.assertNotIn("VK_ADD_LAYER_PATH", gpuvalidation.variables(Level.ON, matrix.Platform.LINUX, None, {}))
        self.assertNotIn("VK_ADD_LAYER_PATH", gpuvalidation.variables(Level.OFF, matrix.Platform.WINDOWS, "layers", {}))

    def test_metal_validation_follows_the_level_on_macos_only(self) -> None:
        metal = {"MTL_DEBUG_LAYER", "MTL_SHADER_VALIDATION"}
        on = gpuvalidation.variables(Level.ON, matrix.Platform.MACOS, None, {})
        assisted = gpuvalidation.variables(Level.GPU_ASSISTED, matrix.Platform.MACOS, None, {})
        self.assertEqual({name: on[name] for name in metal & on.keys()}, {"MTL_DEBUG_LAYER": "1"})
        self.assertEqual({name: assisted[name] for name in metal & assisted.keys()}, {"MTL_DEBUG_LAYER": "1", "MTL_SHADER_VALIDATION": "1"})
        for platform in (matrix.Platform.LINUX, matrix.Platform.WINDOWS):
            self.assertFalse(metal & gpuvalidation.variables(Level.GPU_ASSISTED, platform, None, {}).keys())

    def test_off_sets_the_switch_alone_so_hand_set_backend_variables_stay(self) -> None:
        for platform in matrix.Platform:
            self.assertEqual(gpuvalidation.variables(Level.OFF, platform, "layers", {"MTL_DEBUG_LAYER": "1"}), {_SWITCH: "off"})

    def test_the_layers_own_filter_keeps_what_was_inherited(self) -> None:
        alone = gpuvalidation.variables(Level.ON, matrix.Platform.LINUX, None, {})["VK_LAYER_MESSAGE_ID_FILTER"]
        joined = gpuvalidation.variables(Level.ON, matrix.Platform.LINUX, None, {"VK_LAYER_MESSAGE_ID_FILTER": "theirs"})["VK_LAYER_MESSAGE_ID_FILTER"]
        self.assertTrue(alone)
        self.assertEqual(joined, alone + ",theirs")

    def test_browsers_get_none_of_what_validation_sets(self) -> None:
        env = {"PATH": "p", "VK_DRIVER_FILES": "icd"}
        for platform in matrix.Platform:
            env.update(gpuvalidation.variables(Level.GPU_ASSISTED, platform, "layers", {}))
        self.assertEqual(gpuvalidation.without(env), {"PATH": "p", "VK_DRIVER_FILES": "icd"})


class Needs(unittest.TestCase):
    def test_off_drops_the_layers_and_on_keeps_what_the_command_declares(self) -> None:
        renders = frozenset({toolchains.Need.RUST, toolchains.Need.GPU_VALIDATION})
        self.assertEqual(gpuvalidation.needs(renders, Level.OFF), {toolchains.Need.RUST})
        self.assertEqual(gpuvalidation.needs(renders, Level.ON), renders)
        self.assertEqual(gpuvalidation.needs(frozenset({toolchains.Need.RUST}), Level.GPU_ASSISTED), {toolchains.Need.RUST})

    def test_test_validates_and_run_declares_the_layers(self) -> None:
        self.assertIn(toolchains.Need.GPU_VALIDATION, toolchains.TEST)
        self.assertIsNot(gpuvalidation.TEST_DEFAULT, Level.OFF)
        run = toolchains.command_needs("run")
        assert run is not None
        self.assertIn(toolchains.Need.GPU_VALIDATION, run)


class InheritedLevel(unittest.TestCase):
    def test_unset_is_off_and_a_set_level_reads_back(self) -> None:
        with mock.patch.dict(os.environ, {}, clear=True):
            self.assertIs(gpuvalidation.inherited_level(), Level.OFF)
        for level in Level:
            with mock.patch.dict(os.environ, {_SWITCH: level.value}):
                self.assertIs(gpuvalidation.inherited_level(), level)

    def test_an_unknown_level_is_refused(self) -> None:
        with mock.patch.dict(os.environ, {_SWITCH: "yes"}):
            with self.assertRaises(RuntimeError):
                gpuvalidation.inherited_level()


class EngineAgreement(unittest.TestCase):
    def test_the_engine_reads_the_same_variable_and_levels(self) -> None:
        # src/rll/rust/validation.rs can't share code with the tooling, so this pins the two together.
        source_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "src", "rll", "rust", "validation.rs")
        with open(source_path, encoding="utf-8") as handle:
            source = handle.read()
        self.assertIn(f'pub(crate) const ENV: &str = "{_SWITCH}";', source)
        for level in Level:
            self.assertIn(f'Some("{level.value}")', source)


if __name__ == "__main__":
    unittest.main()
