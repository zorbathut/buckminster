"""Unit tests for strictxml: each check refuses what it should, as the caller's error type naming the file, and accepts the rest."""

import unittest

from lib import strictxml


class _TestError(Exception):
    pass


def _reader() -> strictxml.Reader:
    return strictxml.Reader("t.xml", _TestError)


class Refusals(unittest.TestCase):
    def test_refusals_raise_the_callers_type_naming_the_file(self) -> None:
        reader = _reader()
        cases = {
            "malformed": (lambda: reader.parse("<test", "test"), "well-formed"),
            "wrong root": (lambda: reader.parse("<other/>", "test"), "<other>"),
            "unknown attribute": (lambda: reader.refuse_unknown_attributes(reader.parse('<test a="1" b="2"/>', "test"), {"a"}), "'b'"),
            "text": (lambda: reader.refuse_text(reader.parse("<test>words</test>", "test")), "text"),
            "text after a child": (lambda: reader.refuse_text(reader.parse("<test><x/>words</test>", "test")), "text"),
            "children": (lambda: reader.refuse_children(reader.parse("<test><x/></test>", "test")), "child"),
            "missing attribute": (lambda: reader.required_attribute(reader.parse("<test/>", "test"), "name"), "'name'"),
            "blank attribute": (lambda: reader.required_attribute(reader.parse('<test name=" "/>', "test"), "name"), "'name'"),
            "missing format": (lambda: reader.require_format(reader.parse("<test/>", "test"), "1"), "'format'"),
            "other format": (lambda: reader.require_format(reader.parse('<test format="2"/>', "test"), "1"), '"2"'),
        }
        for case, (check, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(_TestError) as raised:
                    check()
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("t.xml", str(raised.exception))

    def test_conforming_input_passes(self) -> None:
        reader = _reader()
        root = reader.parse('<test format="1" name="n">\n  <x/>\n</test>', "test")
        reader.refuse_unknown_attributes(root, {"format", "name"})
        reader.refuse_text(root)
        reader.require_format(root, "1")
        self.assertEqual(reader.required_attribute(root, "name"), "n")
        reader.refuse_children(root[0])


if __name__ == "__main__":
    unittest.main()
