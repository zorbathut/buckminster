"""Unit tests for the browser axis: the browsers keep their rows apart."""

import unittest

from lib import browsers


class Browsers(unittest.TestCase):
    def test_browsers_write_apart(self) -> None:
        # Twin rows write their dumps and logs under the browser's name, and are told apart by its suffix.
        self.assertEqual(len({browser.name for browser in browsers.ALL}), len(browsers.ALL))
        self.assertEqual(len({browser.suffix for browser in browsers.ALL}), len(browsers.ALL))

    def test_chrome_is_the_unsuffixed_reference(self) -> None:
        self.assertEqual(browsers.CHROME.suffix, "")


if __name__ == "__main__":
    unittest.main()
