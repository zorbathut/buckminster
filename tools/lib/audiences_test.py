import re
import unittest

from lib import audiences


class Vocabulary(unittest.TestCase):
    def test_implications_name_audiences(self) -> None:
        for name, audience in audiences.AUDIENCES.items():
            for implied in audience.implies:
                with self.subTest(audience=name):
                    self.assertIn(implied, audiences.AUDIENCES)
                    self.assertNotEqual(implied, name)

    # The patterns are .NET regexes; these are written in the subset Python reads the same way, so the classification is pinned here.
    def test_namespaces_classify_as_the_convention_says(self) -> None:
        expected = {
            "Buckminster.Ffi": "binding",
            "Buckminster.Rll.Ffi": "binding",
            "Buckminster.Host.Desktop.Ffi": "binding",
            "Buckminster.Host": "host",
            "Buckminster": None,
            "Buckminster.Rhl": None,
            "Buckminster.FfiLike": None,
            "Buckminster.Host.Desktop": None,
            "Other.Ffi": None,
        }
        for namespace, audience in expected.items():
            with self.subTest(namespace=namespace):
                matches = [name for name, entry in audiences.AUDIENCES.items() if re.fullmatch(entry.namespace, namespace)]
                self.assertEqual(matches, [audience] if audience else [])


class Granted(unittest.TestCase):
    def test_closes_over_implications_in_vocabulary_order(self) -> None:
        self.assertEqual(audiences.granted(["host"]), ("binding", "host"))
        self.assertEqual(audiences.granted(["binding"]), ("binding",))
        self.assertEqual(audiences.granted(["host", "binding"]), ("binding", "host"))
        self.assertEqual(audiences.granted([]), ())

    def test_unknown_and_game_are_refused(self) -> None:
        for name in ["game", "hots"]:
            with self.subTest(name=name), self.assertRaises(ValueError) as raised:
                audiences.granted([name])
            self.assertIn(name, str(raised.exception))


if __name__ == "__main__":
    unittest.main()
