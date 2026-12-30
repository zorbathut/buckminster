"""Unit tests for the refusal of threaded web builds."""

import contextlib
import io
import unittest

from lib import webthreads
from lib import webvariant


def _check(variant: webvariant.WebVariant, allowed: bool) -> str:
    with contextlib.redirect_stdout(io.StringIO()) as output:
        webthreads.check(variant, "[what is refused]", "[what to do instead]", allowed)
    return output.getvalue()


class Check(unittest.TestCase):
    def test_exactly_the_threaded_variants_are_refused(self) -> None:
        refused: list[webvariant.WebVariant] = []
        for variant in webvariant.ALL:
            try:
                self.assertEqual(_check(variant, allowed=False), "")
            except webthreads.ThreadsError as error:
                self.assertIn("[what is refused]", str(error))
                self.assertIn("[what to do instead]", str(error))
                self.assertIn(webthreads.ALLOW.name, str(error))
                refused.append(variant)
        self.assertEqual(refused, [variant for variant in webvariant.ALL if variant.threads])
        self.assertNotEqual(refused, [])

    def test_allowed_they_pass_with_a_warning_and_the_others_in_silence(self) -> None:
        for variant in webvariant.ALL:
            self.assertEqual(_check(variant, allowed=True) != "", variant.threads, variant.name)
