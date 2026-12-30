"""Unit tests for appinfo: what project.xml's <app> takes and refuses, and the icon files it names."""

import os
import struct
import tempfile
import unittest
import xml.etree.ElementTree as ElementTree
import zlib

from lib import appinfo
from lib import strictxml


class _Refused(Exception):
    pass


def png(width: int, height: int) -> bytes:
    """A blank RGBA image."""
    def chunk(kind: bytes, body: bytes) -> bytes:
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(b"\0" * (height * (1 + 4 * width)))) + chunk(b"IEND", b"")


def _parse(fields: str) -> appinfo.App:
    return appinfo.parse(strictxml.Reader("p.xml", _Refused), ElementTree.fromstring(f"<app>{fields}</app>"))


_FINGERPRINT = "0123456789abcdef" * 4


class Parse(unittest.TestCase):
    def test_every_field_is_read(self) -> None:
        colons = ":".join(_FINGERPRINT[i:i + 2] for i in range(0, 64, 2)).upper()
        app = _parse(f"<id>com.mystudio.mygame</id><version>1.2.0</version><build>7</build><icon><foreground>art/front.png</foreground><background>art/back.png</background></icon><orientation>landscape</orientation><certificate>{colons}</certificate>")
        self.assertEqual(app, appinfo.App(id="com.mystudio.mygame", version="1.2.0", build=7, icon=appinfo.Icon(foreground="art/front.png", background="art/back.png"), orientation="landscape", certificate=_FINGERPRINT))

    def test_every_field_may_be_left_out(self) -> None:
        self.assertEqual(_parse(""), appinfo.App())

    def test_accepted_values(self) -> None:
        for field in ("<id>a.b</id>", "<id>com.Studio2.Game3D</id>", "<id>com.classy.game</id>", "<id>studio.con.game</id>", "<version>1</version>", "<version>0.9</version>", "<version>10.20.30</version>", "<build>2100000000</build>", "<orientation>portrait</orientation>", f"<certificate>{_FINGERPRINT}</certificate>"):
            with self.subTest(field=field):
                _parse(field)

    def test_refusals_name_the_field_and_the_file(self) -> None:
        cases = {
            "id": ["mygame", "com.my-studio.game", "com.my_studio.game", "com.2fast.game", "com..game", ".com.game", "com.game.", "com.jeu\u00e9.game", "com.new.game", "com.null.game", "com.my studio.game", "con.studio.game", "Aux.studio.game", "com1.studio.game", "buckminster.placeholder.Game"],
            "version": ["1.2.0-beta", "v1.2", "1.2.3.4", "1.", "01.2", "1.02", "\u0661.2"],
            "build": ["0", "-1", "1.5", "07", "2100000001", "9" * 5000, "seven"],
            "orientation": ["Landscape", "sideways", "landscape-left"],
            "certificate": [_FINGERPRINT[:-1], _FINGERPRINT[:40], "g" * 64, _FINGERPRINT[:2] + ":" + _FINGERPRINT[2:]],
        }
        for field, values in cases.items():
            for value in values:
                with self.subTest(field=field, value=value):
                    with self.assertRaises(_Refused) as raised:
                        _parse(f"<{field}>{value}</{field}>")
                    self.assertIn(f"<{field}>", str(raised.exception))
                    self.assertIn("p.xml", str(raised.exception))

    def test_an_icon_is_two_paths_inside_the_project(self) -> None:
        for icon in ("<foreground>a.png</foreground>", "<background>a.png</background>", "icon.png", *(f"<foreground>{path}</foreground><background>b.png</background>" for path in ("/a.png", "../a.png", "art/../../a.png", "art\\a.png", "C:/a.png", "./a.png", "art//a.png"))):
            with self.subTest(icon=icon):
                with self.assertRaises(_Refused) as raised:
                    _parse(f"<icon>{icon}</icon>")
                self.assertIn("icon", str(raised.exception))

    def test_an_unknown_field_is_refused(self) -> None:
        with self.assertRaises(_Refused) as raised:
            _parse("<name>My Game</name>")
        self.assertIn("<name>", str(raised.exception))


class IconProblems(unittest.TestCase):
    def _problems(self, foreground: bytes | None, background: bytes | None) -> list[str]:
        with tempfile.TemporaryDirectory() as project:
            for name, data in (("front.png", foreground), ("back.png", background)):
                if data is not None:
                    with open(os.path.join(project, name), "wb") as handle:
                        handle.write(data)
            return appinfo.icon_problems(appinfo.App(icon=appinfo.Icon(foreground="front.png", background="back.png")), project)

    def test_square_pngs_pass(self) -> None:
        self.assertEqual(self._problems(png(432, 432), png(1024, 1024)), [])

    def test_a_project_without_an_icon_has_none_wrong(self) -> None:
        self.assertEqual(appinfo.icon_problems(appinfo.App(), "/nowhere"), [])

    def test_each_wrong_image_is_named(self) -> None:
        good = png(512, 512)
        for case, bad in {"missing": None, "not square": png(512, 500), "not a PNG": b"\xff\xd8\xff\xe0 a JPEG", "cut short": good[:20], "empty": b"", "too small": png(431, 431), "too large": png(1025, 1025)}.items():
            with self.subTest(case=case):
                (problem,) = self._problems(good, bad)
                self.assertIn("back.png", problem)
                self.assertEqual(len(self._problems(bad, bad)), 2)


if __name__ == "__main__":
    unittest.main()
