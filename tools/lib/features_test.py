"""Unit tests for features: parsing a package's declared features and its refusals, the grace window across release units, the derived C# names, and the engine-version reader against the C# build's."""

import os
import re
import tempfile
import unittest

from lib import features
from lib import strictxml
from lib import util


class _Error(Exception):
    pass


def _parse(body: str, engine: str = "0.1.0") -> features.Features:
    reader = strictxml.Reader("package.xml", _Error)
    root = reader.parse(f"<package>{body}</package>", "package", None)
    fields = reader.fields(root, set(), features.FIELDS, "")
    version = features.parse_version(engine)
    assert version is not None
    return features.parse(reader, fields, version, reader.fail)


def _v(text: str) -> features.Version:
    version = features.parse_version(text)
    assert version is not None
    return version


class Parse(unittest.TestCase):
    def test_nothing_declared_is_no_features(self) -> None:
        self.assertEqual(_parse(""), features.NONE)

    def test_current_graduated_and_removed_parse_in_file_order(self) -> None:
        declared = _parse("<experimental><li>Probe</li><li>Shadows</li></experimental><graduated><Old>0.1.0</Old></graduated><removed><Gone>0.0.3-dev</Gone></removed>")
        self.assertEqual(declared.current, ("Probe", "Shadows"))
        self.assertEqual(declared.graduated, (("Old", _v("0.1.0")),))
        self.assertEqual(declared.removed, (("Gone", _v("0.0.3")),))

    def test_refusals_name_what_is_wrong(self) -> None:
        cases = {
            "<experimental><li>probe</li></experimental>": "PascalCase",
            "<experimental><li>Probe_2</li></experimental>": "PascalCase",
            "<experimental><li>Probe</li></experimental><graduated><Probe>0.1.0</Probe></graduated>": "declared twice",
            "<graduated><Old>soon</Old></graduated>": "engine version it graduated in",
            "<removed><Gone>0.2.0</Gone></removed>": "later than the engine's version",
        }
        for body, expected in cases.items():
            with self.subTest(body=body):
                with self.assertRaisesRegex(_Error, expected):
                    _parse(body)

    def test_a_record_whose_window_closed_is_refused_so_it_gets_deleted(self) -> None:
        with self.assertRaisesRegex(_Error, "delete the record"):
            _parse("<graduated><Old>0.1.0</Old></graduated>", engine="0.3.0")
        self.assertEqual(_parse("<graduated><Old>0.1.0</Old></graduated>", engine="0.2.5").graduated, (("Old", _v("0.1.0")),))


class Window(unittest.TestCase):
    def test_the_window_is_the_release_unit_it_changed_in_and_the_next(self) -> None:
        # (changed, engine, still warns): one minor version while in v0, one major from 1.0 on; a prerelease suffix counts as its release.
        cases = [
            ("0.0.2", "0.0.2", True),
            ("0.0.2", "0.0.9", True),
            ("0.0.2", "0.1.0", True),
            ("0.0.2", "0.2.0", False),
            ("0.1.0", "0.2.7", True),
            ("0.1.3", "0.3.0-dev", False),
            ("0.9.0", "1.0.0", True),
            ("0.9.0", "1.4.0", True),
            ("0.9.0", "2.0.0", False),
            ("1.2.0", "1.9.0", True),
            ("1.2.0", "2.4.0", True),
            ("1.2.0", "3.0.0", False),
            ("1.0.0", "3.0.0-dev", False),
        ]
        for changed, engine, warns in cases:
            with self.subTest(changed=changed, engine=engine):
                self.assertEqual(features.in_grace(_v(changed), _v(engine)), warns)

    def test_versions_parse_with_or_without_a_prerelease_suffix(self) -> None:
        self.assertEqual(features.parse_version("0.0.1-dev"), features.Version(0, 0, 1))
        self.assertEqual(features.parse_version("10.2.33"), features.Version(10, 2, 33))
        for text in ("0.1", "v0.1.0", "0.1.0 ", "0.1.x"):
            with self.subTest(text=text):
                self.assertIsNone(features.parse_version(text))


class Names(unittest.TestCase):
    def test_ids_and_classes_derive_from_the_package_and_feature(self) -> None:
        self.assertEqual(features.diagnostic_id("core", "Probe"), "BUCKX_Core_Probe")
        self.assertEqual(features.diagnostic_id("format-png-read", "Apng"), "BUCKX_FormatPngRead_Apng")
        self.assertEqual(features.constants_class("ui-reactive"), "UiReactiveFeatures")


class EngineVersion(unittest.TestCase):
    def test_the_reader_finds_what_the_csharp_build_reads(self) -> None:
        # src/Directory.Build.props reads the same version with a .NET lookbehind; the same pattern without it is the reader's.
        root = util.repo_root()
        with open(os.path.join(root, "src", "Directory.Build.props"), encoding="utf-8") as handle:
            props = handle.read()
        self.assertIn(r'(?&lt;=\[workspace\.package\]\s+version = ")[^"]+', props)
        with open(os.path.join(root, "src", "Cargo.toml"), encoding="utf-8") as handle:
            match = re.search(r'(?<=\[workspace\.package\]\n)version = "([^"]+)"', handle.read())
        assert match is not None
        self.assertEqual(features.engine_version(root), features.parse_version(match.group(1)))

    def test_a_missing_or_malformed_version_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            os.makedirs(os.path.join(directory, "src"))
            path = os.path.join(directory, "src", "Cargo.toml")
            for content, expected in (("[workspace]\n", "no version"), ('[workspace.package]\nversion = "one"\n', "isn't X.Y.Z")):
                with self.subTest(content=content):
                    with open(path, "w", encoding="utf-8") as handle:
                        handle.write(content)
                    with self.assertRaisesRegex(ValueError, expected):
                        features.engine_version(directory)


if __name__ == "__main__":
    unittest.main()
