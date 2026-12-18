"""Unit tests for featuregen over fixture engines built in temp dirs: the constants class and the NoWarn glue derived from the packages' declarations, and the owned directories following them as features come and go."""

import os
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree

from lib import featuregen


def _write(path: str, content: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write(content)


def _read(path: str) -> str:
    with open(path, encoding="utf-8") as handle:
        return handle.read()


def _package(engine: str, name: str, declared: str) -> None:
    _write(os.path.join(engine, "src", "Cargo.toml"), '[workspace.package]\nversion = "0.0.1-dev"\n')
    _write(os.path.join(engine, "src", name, "package.xml"), f"<package>{declared}</package>")
    _write(os.path.join(engine, "src", name, "cs", f"Test.{name}.csproj"), '<Project Sdk="Microsoft.NET.Sdk"></Project>')


class Generate(unittest.TestCase):
    def test_a_package_with_features_gets_its_constants_and_its_own_nowarn(self) -> None:
        with tempfile.TemporaryDirectory() as engine:
            _package(engine, "test-pad", "<experimental><li>Rumble</li><li>Gyro</li></experimental><graduated><Old>0.0.1</Old></graduated>")
            _package(engine, "testcore", "")
            featuregen.generate(engine)
            constants = _read(os.path.join(featuregen.constants_dir(engine, "test-pad"), "TestPadFeatures.g.cs"))
            self.assertIn("internal static class TestPadFeatures", constants)
            self.assertIn('public const string Rumble = "BUCKX_TestPad_Rumble";', constants)
            self.assertIn('public const string Gyro = "BUCKX_TestPad_Gyro";', constants)
            # Only current features have constants: an item can't be tagged with a graduated one.
            self.assertNotIn("Old", constants)
            self.assertFalse(os.path.exists(featuregen.constants_dir(engine, "testcore")))
            props = _read(os.path.join(engine, featuregen.PROPS_DIR, featuregen.PROPS_NAME))
            # MSBuild refuses an import that isn't well-formed XML.
            ElementTree.fromstring(props)
            self.assertIn("<PropertyGroup Condition=\"'$(MSBuildProjectName)' == 'Test.test-pad'\">\n        <NoWarn>$(NoWarn);BUCKX_TestPad_Rumble;BUCKX_TestPad_Gyro</NoWarn>", props)
            self.assertNotIn("Test.testcore", props)
            self.assertIn("'$(BuckminsterTestProject)' == 'true' or '$(BuckminsterEngineTestSources)' == 'true'\">\n        <NoWarn>$(NoWarn);BUCKX_TestPad_Rumble;BUCKX_TestPad_Gyro</NoWarn>", props)

    def test_no_features_anywhere_is_an_empty_glue_file(self) -> None:
        with tempfile.TemporaryDirectory() as engine:
            _package(engine, "testcore", "")
            featuregen.generate(engine)
            self.assertNotIn("NoWarn", _read(os.path.join(engine, featuregen.PROPS_DIR, featuregen.PROPS_NAME)))

    def test_a_package_whose_last_feature_goes_loses_its_constants_dir(self) -> None:
        with tempfile.TemporaryDirectory() as engine:
            _package(engine, "testpad", "<experimental><li>Rumble</li></experimental>")
            featuregen.generate(engine)
            self.assertTrue(os.path.isdir(featuregen.constants_dir(engine, "testpad")))
            _package(engine, "testpad", "<graduated><Rumble>0.0.1</Rumble></graduated>")
            featuregen.generate(engine)
            self.assertFalse(os.path.exists(featuregen.constants_dir(engine, "testpad")))

    def test_an_unchanged_regeneration_writes_nothing(self) -> None:
        with tempfile.TemporaryDirectory() as engine:
            _package(engine, "testpad", "<experimental><li>Rumble</li></experimental>")
            featuregen.generate(engine)
            paths = [os.path.join(engine, featuregen.PROPS_DIR, featuregen.PROPS_NAME), os.path.join(featuregen.constants_dir(engine, "testpad"), "TestpadFeatures.g.cs")]
            for path in paths:
                os.utime(path, (1000, 1000))
            featuregen.generate(engine)
            for path in paths:
                self.assertEqual(os.path.getmtime(path), 1000, path)


if __name__ == "__main__":
    unittest.main()
