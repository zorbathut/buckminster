"""Strict reading of the engine's authored XML files (project.xml, package.xml, shader sets), in Dec's idiom: a field is a child element holding text, a list of values is `<li>` items, a list of records directly under the root is elements named for the record, a map is `<KEY>value</KEY>`, no element mixes text with children, and the only attribute is the root's `format` (ARCHITECTURE.md "Conventions", "Authored XML"). Anything the reader doesn't know is refused rather than ignored, so a misspelled key can't silently do nothing. Each refusal is raised as the caller's own user-error type, naming the file and, where the caller gives one, the place in it."""

import xml.etree.ElementTree as ElementTree


def _inside(where: str, tag: str) -> str:
    """The place `where` extended into the element <`tag`>."""
    return f"{where}, <{tag}>" if where else f"<{tag}>"


class Reader:
    """The checks for one file: `source` names it in every message, and `error` is the user-error exception type the caller's entry point prints as a bare message."""

    def __init__(self, source: str, error: type[Exception]) -> None:
        self.source = source
        self.error = error
        # The root of a file with a format, the one element that may carry an attribute.
        self._formatted: ElementTree.Element | None = None

    def fail(self, message: str) -> Exception:
        """An error for this file, for the caller to raise."""
        return self.error(f"{self.source}: {message}")

    def fail_at(self, where: str, message: str) -> Exception:
        """An error for a place in this file (a helper's `where`, "" for the root), for the caller to raise."""
        return self.fail(f"{where}: {message}" if where else message)

    def parse(self, text: str, root_tag: str, supported_format: str | None) -> ElementTree.Element:
        """The root element of `text`, which must be well-formed and rooted at `root_tag`. With `supported_format`, its `format` attribute must name that one version, so a file naming another is refused rather than half-read; without, the root takes no format."""
        try:
            root = ElementTree.fromstring(text)
        except ElementTree.ParseError as error:
            raise self.fail(f"not well-formed XML: {error}") from error
        if root.tag != root_tag:
            raise self.fail(f"the root element must be <{root_tag}>, not <{root.tag}>")
        if supported_format is not None:
            file_format = root.get("format")
            if file_format is None or not file_format.strip():
                raise self.fail(f"<{root.tag}> needs a non-empty 'format' attribute")
            if file_format != supported_format:
                raise self.fail(f"format \"{file_format}\" is not one this engine reads (it reads \"{supported_format}\")")
            self._formatted = root
        return root

    def _refuse_attributes(self, element: ElementTree.Element, where: str) -> None:
        allowed: set[str] = {"format"} if element is self._formatted else set()
        for attribute in sorted(element.attrib):
            if attribute not in allowed:
                raise self.fail_at(where, f"<{element.tag}> has attribute '{attribute}'; these files write values as child elements, not attributes")

    def _refuse_text(self, element: ElementTree.Element, where: str) -> None:
        if (element.text or "").strip() or any((child.tail or "").strip() for child in element):
            raise self.fail_at(where, f"<{element.tag}> holds text beside its child elements; text belongs only in an element with no children")

    def _children(self, element: ElementTree.Element, where: str) -> list[ElementTree.Element]:
        """`element`'s child elements, after refusing its attributes and any text between them."""
        self._refuse_attributes(element, where)
        self._refuse_text(element, where)
        return list(element)

    def fields(self, element: ElementTree.Element, required: set[str], optional: set[str], where: str) -> dict[str, ElementTree.Element]:
        """A record's fields, its child elements by tag, in any order: each at most once, every `required` one present, and nothing outside `required` and `optional`."""
        known = required | optional
        found: dict[str, ElementTree.Element] = {}
        for child in self._children(element, where):
            if child.tag not in known:
                raise self.fail_at(where, f"<{element.tag}> has unknown element <{child.tag}> (known: {', '.join(f'<{tag}>' for tag in sorted(known)) or 'none'})")
            if child.tag in found:
                raise self.fail_at(where, f"<{element.tag}> has <{child.tag}> twice")
            found[child.tag] = child
        for tag in sorted(required):
            if tag not in found:
                raise self.fail_at(where, f"<{element.tag}> needs a <{tag}>")
        return found

    def records(self, element: ElementTree.Element, tag: str, where: str) -> list[ElementTree.Element]:
        """A list of records directly under the root: `element`'s children in file order, each a <`tag`>."""
        children = self._children(element, where)
        for child in children:
            if child.tag != tag:
                raise self.fail_at(where, f"<{element.tag}> has unknown element <{child.tag}> (known: <{tag}>)")
        return children

    def text(self, element: ElementTree.Element, where: str) -> str:
        """A leaf field's trimmed text, which must not be empty."""
        value = self._leaf(element, where)
        if not value:
            raise self.fail_at(where, f"<{element.tag}> is empty")
        return value

    def _leaf(self, element: ElementTree.Element, where: str) -> str:
        """A leaf's trimmed text, possibly empty: one line, since element text keeps the line breaks an attribute's value would have normalized away."""
        self._refuse_attributes(element, where)
        if len(element):
            raise self.fail_at(where, f"<{element.tag}> holds child elements where it takes only text")
        value = (element.text or "").strip()
        if any(character in value for character in "\n\r\t"):
            raise self.fail_at(where, f"<{element.tag}> holds a line break or tab; a value is one line")
        return value

    def items(self, element: ElementTree.Element, where: str) -> list[str]:
        """A list of values, `<li>` items in file order: at least one, none empty, none repeated (every list these files hold is a set, or a sequence without repeats)."""
        values: list[str] = []
        for child in self._children(element, where):
            if child.tag != "li":
                raise self.fail_at(where, f"<{element.tag}> is a list, so it holds <li> items, not <{child.tag}>")
            value = self.text(child, _inside(where, element.tag))
            if value in values:
                raise self.fail_at(where, f"<{element.tag}> lists '{value}' twice")
            values.append(value)
        if not values:
            raise self.fail_at(where, f"<{element.tag}> is an empty list; leave it out instead")
        return values

    def mapping(self, element: ElementTree.Element, where: str) -> dict[str, str]:
        """A map's entries, `<KEY>value</KEY>`, in file order: at least one, keys unrepeated, a value trimmed and possibly empty (`<KEY/>`). Keys are XML names."""
        entries: dict[str, str] = {}
        for child in self._children(element, where):
            if child.tag in entries:
                raise self.fail_at(where, f"<{element.tag}> has <{child.tag}> twice")
            entries[child.tag] = self._leaf(child, _inside(where, element.tag))
        if not entries:
            raise self.fail_at(where, f"<{element.tag}> is an empty map; leave it out instead")
        return entries

    # Attribute-style checks, for the files not yet read as elements.
    def refuse_unknown_attributes(self, element: ElementTree.Element, allowed: set[str]) -> None:
        for attribute in sorted(element.attrib):
            if attribute not in allowed:
                raise self.fail(f"<{element.tag}> has unknown attribute '{attribute}' (known: {', '.join(sorted(allowed)) or 'none'})")

    def refuse_text(self, element: ElementTree.Element) -> None:
        if (element.text or "").strip() or any((child.tail or "").strip() for child in element):
            raise self.fail(f"<{element.tag}> holds text; these files carry data only in elements and attributes")

    def refuse_children(self, element: ElementTree.Element) -> None:
        if len(element):
            raise self.fail(f"<{element.tag}> takes no child elements")

    def required_attribute(self, element: ElementTree.Element, attribute: str) -> str:
        value = element.get(attribute)
        if value is None or not value.strip():
            raise self.fail(f"<{element.tag}> needs a non-empty '{attribute}' attribute")
        return value
