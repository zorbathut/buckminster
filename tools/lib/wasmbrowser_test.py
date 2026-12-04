"""Unit tests for the browser driver's report and event parsing."""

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



class PausedExceptions(unittest.TestCase):
    # Shaped like Chrome's Debugger.paused for a caught exception: the frames are what makes the report worth having.
    def test_an_exception_names_itself_and_its_frames(self) -> None:
        params: dict[str, object] = {
            "reason": "exception",
            "data": {"description": "TypeError: Cannot read properties of null (reading 'getContext')"},
            "callFrames": [
                {"functionName": "_wgpuInstanceCreateSurface", "url": "http://host/dotnet.native.js", "location": {"lineNumber": 6256}},
                {"functionName": "", "url": "http://host/dotnet.native.wasm", "location": {"lineNumber": 0}},
            ],
        }
        described = wasmbrowser.describe_paused(params)
        assert described is not None
        self.assertIn("TypeError: Cannot read properties of null", described)
        self.assertIn("_wgpuInstanceCreateSurface (http://host/dotnet.native.js:6256)", described)
        self.assertIn("(anonymous) (http://host/dotnet.native.wasm:0)", described)

    def test_routine_runtime_control_flow_is_dropped(self) -> None:
        for description in ("ErrnoError", "ExitStatus"):
            self.assertIsNone(wasmbrowser.describe_paused({"reason": "exception", "data": {"description": description}, "callFrames": []}))

    def test_a_pause_that_is_not_an_exception_is_dropped(self) -> None:
        self.assertIsNone(wasmbrowser.describe_paused({"reason": "other", "callFrames": []}))


if __name__ == "__main__":
    unittest.main()
