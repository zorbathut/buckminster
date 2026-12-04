"""Strict reading of the engine's authored XML files (project.xml, package.xml, shader sets): data lives only in elements and attributes, and anything the reader doesn't know is refused rather than ignored, so a misspelled key can't silently do nothing. Each refusal is raised as the caller's own user-error type, naming the file."""

import xml.etree.ElementTree as ElementTree


class Reader:
    """The checks for one file: `source` names it in every message, and `error` is the user-error exception type the caller's entry point prints as a bare message."""

    def __init__(self, source: str, error: type[Exception]) -> None:
        self.source = source
        self.error = error

    def fail(self, message: str) -> Exception:
        """An error for this file, for the caller to raise."""
        return self.error(f"{self.source}: {message}")

    def parse(self, text: str, root_tag: str) -> ElementTree.Element:
        """The root element of `text`, which must be well-formed and rooted at `root_tag`."""
        try:
            root = ElementTree.fromstring(text)
        except ElementTree.ParseError as error:
            raise self.fail(f"not well-formed XML: {error}") from error
        if root.tag != root_tag:
            raise self.fail(f"the root element must be <{root_tag}>, not <{root.tag}>")
        return root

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

    def require_format(self, root: ElementTree.Element, supported: str) -> None:
        """The root's `format` attribute must name the one version this engine reads; a file naming another is refused rather than half-read."""
        file_format = self.required_attribute(root, "format")
        if file_format != supported:
            raise self.fail(f"format \"{file_format}\" is not one this engine reads (it reads \"{supported}\")")
