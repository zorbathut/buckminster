"""Unit tests for the browser driver's report parsing."""

import base64
import os
import tempfile
import unittest

from lib import wasmbrowser


class GoldenFailures(unittest.TestCase):
    # The C# Golden.ReportDump writes these lines into a failing test's message, which the report indents only on its first line.
    def test_report_lines_decode_into_the_dump_dir(self) -> None:
        png = b"\x89PNG fake bytes"
        report = f"FAIL Some.Test\n    golden 'tri': 3 of 16 pixels differ; actual at the report line below\nBUCKMINSTER-GOLDEN-FAILURE tri.actual.png {base64.b64encode(png).decode()}\nPASS Other.Test\n"
        with tempfile.TemporaryDirectory() as scratch:
            written = wasmbrowser.save_golden_failures(report, os.path.join(scratch, "dumps"))
            self.assertEqual(written, [os.path.join(scratch, "dumps", "tri.actual.png")])
            with open(written[0], "rb") as handle:
                self.assertEqual(handle.read(), png)

    def test_an_indented_line_still_decodes(self) -> None:
        report = f"  Multiple failures:\n    BUCKMINSTER-GOLDEN-FAILURE tri.diff.png {base64.b64encode(b'y').decode()}\n"
        with tempfile.TemporaryDirectory() as scratch:
            self.assertEqual(len(wasmbrowser.save_golden_failures(report, scratch)), 1)

    def test_a_name_cannot_escape_the_dump_dir(self) -> None:
        report = f"BUCKMINSTER-GOLDEN-FAILURE ../../escape.png {base64.b64encode(b'x').decode()}\n"
        with tempfile.TemporaryDirectory() as scratch:
            written = wasmbrowser.save_golden_failures(report, os.path.join(scratch, "dumps"))
            self.assertEqual(written, [os.path.join(scratch, "dumps", "escape.png")])


if __name__ == "__main__":
    unittest.main()
