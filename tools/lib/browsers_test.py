"""Unit tests for the browser axis: the browsers keep their rows apart, and test-all declares each browser row for every browser with what it needs."""

import importlib.util
import os
import unittest
from types import ModuleType

from lib import browsers
from lib import matrix
from lib import toolchains
from lib import util


def _test_all() -> ModuleType:
    path = os.path.join(util.repo_root(), "tools", "test-all.py")
    spec = importlib.util.spec_from_file_location("buckminster_test_all_rows", path)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class Browsers(unittest.TestCase):
    def test_browsers_write_apart(self) -> None:
        # Twin rows write their dumps and logs under the browser's name, and are told apart by its suffix.
        self.assertEqual(len({browser.name for browser in browsers.ALL}), len(browsers.ALL))
        self.assertEqual(len({browser.suffix for browser in browsers.ALL}), len(browsers.ALL))

    def test_chrome_is_the_unsuffixed_reference(self) -> None:
        self.assertEqual(browsers.CHROME.suffix, "")


class BrowserRows(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.rows: dict[str, matrix.Row[object]] = {row.name: row for row in _test_all().ROWS}

    def test_every_browser_row_has_a_twin_per_browser_with_its_needs(self) -> None:
        others = [browser for browser in browsers.ALL if browser is not browsers.CHROME]
        chrome_rows = [name for name in self.rows if name.startswith(("rust-wasm-browser", "cs-wasm-browser", "cs-web-page", "project-web-")) and "publish" not in name and not name.endswith("-stage") and not any(browser.suffix in name for browser in others)]
        self.assertTrue(chrome_rows)
        for name in chrome_rows:
            for browser in others:
                # The page smoke has rows only for the browsers whose driver takes screenshots.
                if name.startswith("cs-web-page") and not browser.screenshots:
                    continue
                base, _, variant = name.partition("-release")
                twin = browser.row_name(base) + (f"-release{variant}" if variant else "")
                self.assertIn(twin, self.rows, name)
                self.assertLessEqual(browser.needs, self.rows[twin].toolchains, twin)
                self.assertLessEqual(browsers.CHROME.needs, self.rows[name].toolchains, name)
                # Beyond its browser's, a twin needs what the row itself needs, and runs the same way, but on the desktop when its browser can't run headless.
                self.assertEqual(self.rows[twin].toolchains - browser.needs, self.rows[name].toolchains - browsers.CHROME.needs, twin)
                self.assertEqual((self.rows[twin].needs, self.rows[twin].holds, self.rows[twin].desktop), (self.rows[name].needs, self.rows[name].holds, self.rows[name].desktop or not browser.headless), twin)

    def test_a_browser_without_screenshots_has_no_page_smoke_rows(self) -> None:
        for browser in browsers.ALL:
            if not browser.screenshots:
                self.assertFalse([name for name in self.rows if browser.suffix in name and "page" in name and not name.startswith("project-")], browser.name)

    def test_headed_browser_rows_can_start_their_xvfb(self) -> None:
        # They run headed on an Xvfb of their own on Linux, which the windowed smoke's prerequisites provide.
        for name, row in self.rows.items():
            if name.startswith(("cs-wasm-browser", "cs-web-page")) and "publish" not in name:
                self.assertIn(toolchains.Need.WINDOWED_SMOKE, row.toolchains, name)

    def test_twin_rows_share_their_input_through_a_row_of_its_own(self) -> None:
        # Two browsers' rows publishing or staging into one tree at once would race; each needs the one row that does it.
        for name, row in self.rows.items():
            if name.startswith("cs-web-page") and "publish" not in name:
                self.assertEqual([need for need in row.needs if need.startswith("cs-web-page-publish")], [need for need in row.needs], name)
                self.assertEqual(len(row.needs), 1, name)
                self.assertEqual(row.scons_targets, (), name)
            if name.startswith("rust-wasm-browser") and name != "rust-wasm-browser-stage":
                self.assertEqual(row.needs, ("rust-wasm-browser-stage",), name)
                self.assertEqual(row.holds, (), name)


if __name__ == "__main__":
    unittest.main()
