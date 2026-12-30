"""Unit tests for strictxml: each check refuses what it should, as the caller's error type naming the file and the place given, and accepts the rest."""

import unittest
import xml.etree.ElementTree as ElementTree
from collections.abc import Callable

from lib import strictxml


class _TestError(Exception):
    pass


def _reader() -> strictxml.Reader:
    return strictxml.Reader("t.xml", _TestError)


class Refusals(unittest.TestCase):
    def _assert_refused(self, cases: dict[str, tuple[Callable[[], object], str]]) -> None:
        for case, (check, fragment) in cases.items():
            with self.subTest(case=case):
                with self.assertRaises(_TestError) as raised:
                    check()
                self.assertIn(fragment, str(raised.exception))
                self.assertIn("t.xml", str(raised.exception))

    def test_document_refusals(self) -> None:
        reader = _reader()
        self._assert_refused({
            "malformed": (lambda: reader.parse("<test", "test", None), "well-formed"),
            "wrong root": (lambda: reader.parse("<other/>", "test", None), "<other>"),
            "missing format": (lambda: reader.parse("<test/>", "test", "1"), "'format'"),
            "other format": (lambda: reader.parse('<test format="2"/>', "test", "1"), '"2"'),
        })

    def test_field_refusals_name_the_place(self) -> None:
        reader = _reader()

        def fields(text: str, supported_format: str | None = None) -> object:
            return reader.fields(reader.parse(text, "test", supported_format), {"a"}, {"b"}, "the place")

        self._assert_refused({
            "unknown field": (lambda: fields("<test><a>1</a><c>2</c></test>"), "<c>"),
            "field twice": (lambda: fields("<test><a>1</a><a>2</a></test>"), "twice"),
            "missing field": (lambda: fields("<test><b>1</b></test>"), "<a>"),
            "attribute on the root": (lambda: fields('<test name="n"><a>1</a></test>'), "'name'"),
            "format on a root that takes none": (lambda: fields('<test format="1"><a>1</a></test>'), "'format'"),
            "format below the root": (lambda: reader.text(reader.fields(reader.parse('<test format="1"><a format="1">1</a></test>', "test", "1"), {"a"}, set(), "")["a"], ""), "'format'"),
            "text beside fields": (lambda: fields("<test>words<a>1</a></test>"), "text"),
            "text after a field": (lambda: fields("<test><a>1</a>words</test>"), "text"),
        })
        with self.assertRaises(_TestError) as raised:
            fields("<test><c/></test>")
        self.assertIn("the place", str(raised.exception))

    def test_leaf_list_and_map_refusals(self) -> None:
        reader = _reader()
        root = reader.parse('<test><leaf name="x">v</leaf><parent><x/></parent><blank> </blank><lines>a&#10;b</lines><list><li>a</li><li>a</li></list><mixed><li>a</li><other>b</other></mixed><none/><map><A>1</A><A>2</A></map><deep><A><B/></A></deep><nomap/></test>', "test", None)

        def child(tag: str) -> ElementTree.Element:
            found = root.find(tag)
            assert found is not None
            return found

        self._assert_refused({
            "attribute below the root": (lambda: reader.text(child("leaf"), ""), "'name'"),
            "leaf with children": (lambda: reader.text(child("parent"), ""), "only text"),
            "empty leaf": (lambda: reader.text(child("blank"), ""), "empty"),
            "line break in a value": (lambda: reader.text(child("lines"), ""), "line break"),
            "repeated item": (lambda: reader.items(child("list"), ""), "'a'"),
            "non-item in a list": (lambda: reader.items(child("mixed"), ""), "<li>"),
            "empty list": (lambda: reader.items(child("none"), ""), "empty"),
            "a record that isn't an item": (lambda: reader.item_records(child("mixed"), ""), "<li>"),
            "empty list of records": (lambda: reader.item_records(child("none"), ""), "empty"),
            "repeated key": (lambda: reader.mapping(child("map"), ""), "<A>"),
            "map value with children": (lambda: reader.mapping(child("deep"), ""), "only text"),
            "empty map": (lambda: reader.mapping(child("nomap"), ""), "empty"),
            "other record": (lambda: reader.records(root, "leaf", ""), "<parent>"),
        })

    def test_conforming_input_reads(self) -> None:
        reader = _reader()
        root = reader.parse('<test format="1">\n  <name> my  game </name>\n  <list><li>b</li><!-- a note --><li>a</li></list>\n  <map><X/><Y> 2 </Y></map>\n</test>', "test", "1")
        found = reader.fields(root, {"name", "list"}, {"map", "absent"}, "")
        self.assertEqual(sorted(found), ["list", "map", "name"])
        self.assertEqual(reader.text(found["name"], ""), "my  game")
        self.assertEqual(reader.items(found["list"], ""), ["b", "a"])
        self.assertEqual(reader.mapping(found["map"], ""), {"X": "", "Y": "2"})
        records = reader.parse("<test><r/><r/></test>", "test", None)
        self.assertEqual(len(reader.records(records, "r", "")), 2)
        listed = reader.parse("<test><li><a>1</a></li><li><a>1</a></li></test>", "test", None)
        self.assertEqual([reader.text(reader.fields(item, {"a"}, set(), "")["a"], "") for item in reader.item_records(listed, "")], ["1", "1"])

    def test_a_path_stays_inside_its_folder(self) -> None:
        reader = _reader()

        def path(value: str) -> str:
            return reader.inner_path(reader.parse(f"<file>{value}</file>", "file", None), "the place", "the project's folder")

        self.assertEqual(path(" art/a b.png "), "art/a b.png")
        self._assert_refused({value: (lambda value=value: path(value), "the project's folder") for value in ("/a.png", "../a.png", "art/../../a.png", "art\\a.png", "C:/a.png", "./a.png", "art//a.png", "art/")})

if __name__ == "__main__":
    unittest.main()
