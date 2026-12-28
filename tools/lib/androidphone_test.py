"""Unit tests for which phone `run` takes, and which it turns down, from what adb says of them."""

import unittest

from lib import androidphone

_HEADING = "List of devices attached\n"


class Choose(unittest.TestCase):
    def test_the_one_phone_is_taken_and_emulators_passed_over(self) -> None:
        self.assertEqual(androidphone.choose(f"{_HEADING}emulator-5554\tdevice\n3A111FDJ\tdevice\n\n"), "3A111FDJ")

    def test_none_several_and_one_that_wont_let_us_in_each_say_so(self) -> None:
        messages: set[str] = set()
        for listed in ("", "emulator-5554\tdevice\n", "A\tdevice\nB\tdevice\n", "A\tunauthorized\n", "A\toffline\n"):
            with self.subTest(listed), self.assertRaises(androidphone.PhoneError) as raised:
                androidphone.choose(_HEADING + listed)
            messages.add(str(raised.exception))
        # The first two are the same: no phone.
        self.assertEqual(len(messages), 4)


class Unusable(unittest.TestCase):
    def test_only_a_new_enough_64_bit_phone_will_do(self) -> None:
        self.assertIsNone(androidphone.unusable("33", "arm64-v8a,armeabi-v7a,armeabi"))
        self.assertIsNotNone(androidphone.unusable("32", "arm64-v8a,armeabi-v7a,armeabi"))
        self.assertIsNotNone(androidphone.unusable("36", "armeabi-v7a,armeabi"))


if __name__ == "__main__":
    unittest.main()
