"""What a store or a phone needs to know of a game before it runs: project.xml's <app>, which Android and iOS share. Every field may be left out, since a project runs without them; what a target can't do without is its own to ask for."""

import os
import re
import struct
import xml.etree.ElementTree as ElementTree
from dataclasses import dataclass

from lib import strictxml

# The parts of an id Google and Apple both take: Google allows no "-", Apple no "_".
_ID = re.compile(r"[A-Za-z][A-Za-z0-9]*(\.[A-Za-z][A-Za-z0-9]*)+")
# An Android app's id names a Java package, whose parts can't be these.
_JAVA_RESERVED = frozenset("abstract assert boolean break byte case catch char class const continue default do double else enum extends false final finally float for goto if implements import instanceof int interface long native new null package private protected public return short static strictfp super switch synchronized this throw throws transient true try void volatile while".split())
# A game's folder is named by its id (Buckminster.Storage), and Windows takes a name of these for a device, whatever follows its first dot.
_WINDOWS_RESERVED = frozenset(["con", "prn", "aux", "nul", *(f"{device}{number}" for device in ("com", "lpt") for number in range(1, 10))])
# What a development app's id starts with, which the project's name follows.
PLACEHOLDER_ID = "buckminster.placeholder"
_WHOLE_NUMBER = r"(0|[1-9][0-9]*)"
# Apple's rule; Google takes any text.
_VERSION = re.compile(rf"{_WHOLE_NUMBER}(\.{_WHOLE_NUMBER}){{0,2}}")
# Google Play's limit.
_BUILD_LIMIT = 2_100_000_000
ORIENTATIONS = ("landscape", "portrait")
# A SHA-256, as apksigner prints one, or with keytool's colons.
_FINGERPRINT = re.compile(r"[0-9A-Fa-f]{64}|[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){31}")
# An icon's layers in pixels: what the sharpest Android screens show one at, and Apple's one size, beyond which a layer only costs the phone memory.
_ICON_LEAST = 432
_ICON_MOST = 1024


@dataclass(frozen=True)
class Icon:
    """Its two layers' files, relative to the project's folder. What matters is in the middle two thirds of each: Android moves the layers and crops them to that."""

    # With transparency.
    foreground: str
    # Filling its square.
    background: str


@dataclass(frozen=True)
class App:
    id: str | None = None
    # What players see.
    version: str | None = None
    # What stores tell uploads apart by, a higher one each time.
    build: int | None = None
    icon: Icon | None = None
    # One of ORIENTATIONS, either way up; None follows the phone.
    orientation: str | None = None
    # The SHA-256 of the certificate that players' copies are signed with, in lowercase and without colons.
    certificate: str | None = None


def parse(reader: strictxml.Reader, element: ElementTree.Element) -> App:
    where = "<app>"
    fields = reader.fields(element, set(), {"id", "version", "build", "icon", "orientation", "certificate"}, "")
    texts = {name: reader.text(field, where) for name, field in fields.items() if name != "icon"}

    def refuse(name: str, rule: str) -> Exception:
        return reader.fail_at(where, f"<{name}>{texts[name]}</{name}> {rule}")

    if "id" in texts:
        if not _ID.fullmatch(texts["id"]):
            raise refuse("id", "must be two or more parts with dots between, each a letter followed by letters and digits, like com.mystudio.mygame")
        reserved = [part for part in texts["id"].split(".") if part in _JAVA_RESERVED]
        if reserved:
            raise refuse("id", f"has the part '{reserved[0]}', a word of the Java language, which Android refuses; use another")
        if texts["id"].split(".")[0].lower() in _WINDOWS_RESERVED:
            raise refuse("id", f"starts with '{texts['id'].split('.')[0]}', a name Windows keeps for itself, so it can't name the game's folder there; use another")
        if texts["id"].startswith(PLACEHOLDER_ID + "."):
            raise refuse("id", "is one that development apps have; give the game its own")
    if "version" in texts and not _VERSION.fullmatch(texts["version"]):
        raise refuse("version", "must be one to three whole numbers with dots between, like 1.2.0")
    build: int | None = None
    if "build" in texts:
        if not re.fullmatch(r"[0-9]{1,10}", texts["build"]) or texts["build"][0] == "0" or not 1 <= int(texts["build"]) <= _BUILD_LIMIT:
            raise refuse("build", f"must be a whole number from 1 to {_BUILD_LIMIT}")
        build = int(texts["build"])
    if "orientation" in texts and texts["orientation"] not in ORIENTATIONS:
        raise refuse("orientation", f"must be {' or '.join(ORIENTATIONS)}; leave it out to follow the phone")
    if "certificate" in texts and not _FINGERPRINT.fullmatch(texts["certificate"]):
        raise refuse("certificate", "must be a certificate's SHA-256 fingerprint: 64 hexadecimal digits, with a colon after every two or none")
    return App(
        id=texts.get("id"),
        version=texts.get("version"),
        build=build,
        icon=_parse_icon(reader, fields["icon"]) if "icon" in fields else None,
        orientation=texts.get("orientation"),
        certificate=texts["certificate"].replace(":", "").lower() if "certificate" in texts else None,
    )


def _parse_icon(reader: strictxml.Reader, element: ElementTree.Element) -> Icon:
    where = "<app>, <icon>"
    layers = {name: reader.inner_path(field, where, "the project's folder") for name, field in reader.fields(element, {"foreground", "background"}, set(), "<app>").items()}
    return Icon(foreground=layers["foreground"], background=layers["background"])


def icon_problems(app: App, project_dir: str) -> list[str]:
    """What is wrong with the image files the icon names."""
    if app.icon is None:
        return []
    problems: list[str] = []
    for layer, path in (("foreground", app.icon.foreground), ("background", app.icon.background)):
        problem = _image_problem(os.path.join(project_dir, path))
        if problem is not None:
            problems.append(f"the icon's <{layer}>, {path}, {problem}")
    return problems


def _image_problem(path: str) -> str | None:
    if not os.path.isfile(path):
        return "doesn't exist"
    with open(path, "rb") as handle:
        # A PNG's signature and its first chunk's length, name and first two fields.
        header = handle.read(24)
    if len(header) < 24 or header[:8] != b"\x89PNG\r\n\x1a\n" or header[12:16] != b"IHDR":
        return "isn't a PNG image"
    width, height = struct.unpack(">II", header[16:24])
    if width != height:
        return f"is {width}x{height} pixels, but must be square"
    if not _ICON_LEAST <= width <= _ICON_MOST:
        return f"is {width}x{height} pixels, but must be from {_ICON_LEAST} to {_ICON_MOST} a side"
    return None
