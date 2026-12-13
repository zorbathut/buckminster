import unittest

from lib import smokeinput as si

_DESKTOP = si.XdotoolTarget("77", (1000, 740), None)
_CANVAS = si.XdotoolTarget("77", (500, 900), (10, 120))


class XdotoolArgs(unittest.TestCase):
    def test_keys_name_their_keysym_by_code(self) -> None:
        cases = {
            si.Key("KeyA", si.Motion.TAP): ["key", "a"],
            si.Key("ShiftRight", si.Motion.DOWN): ["keydown", "Shift_R"],
            si.Key("MetaLeft", si.Motion.UP): ["keyup", "Super_L"],
            si.Key("F5", si.Motion.TAP): ["key", "F5"],
            si.Key("Backspace", si.Motion.TAP): ["key", "BackSpace"],
        }
        for action, args in cases.items():
            self.assertEqual(si.xdotool_args(action, _DESKTOP), args, action)

    def test_a_burst_chains_its_actions_in_one_invocation(self) -> None:
        burst = si.Burst((si.Key("KeyK", si.Motion.DOWN), si.Key("MetaLeft", si.Motion.TAP), si.Key("KeyK", si.Motion.UP)))
        self.assertEqual(si.xdotool_args(burst, _DESKTOP), ["keydown", "k", "key", "Super_L", "keyup", "k"])
        focused = si.Burst((si.WindowFocus(), si.Key("KeyS", si.Motion.DOWN)))
        self.assertEqual(si.xdotool_args(focused, _DESKTOP), ["windowfocus", "--sync", "77", "keydown", "s"])

    def test_a_code_with_no_keysym_is_refused(self) -> None:
        for code in ("Numpad5", "Keya", "KeyAB", "Fn"):
            with self.assertRaises(ValueError, msg=code):
                si.xdotool_args(si.Key(code, si.Motion.TAP), _DESKTOP)

    def test_moves_are_window_relative_or_offset_from_the_origin(self) -> None:
        self.assertEqual(si.xdotool_args(si.MouseMove(60, 40), _DESKTOP), ["mousemove", "--window", "77", "60", "40"])
        self.assertEqual(si.xdotool_args(si.MouseMove(60, 40), _CANVAS), ["mousemove", "70", "160"])
        self.assertEqual(si.xdotool_args(si.MouseLeave(), _CANVAS), ["mousemove", "500", "900"])

    def test_buttons_and_wheel_notches_are_x_buttons(self) -> None:
        cases = {
            si.MouseButton(si.Button.LEFT, si.Motion.TAP): ["click", "1"],
            si.MouseButton(si.Button.MIDDLE, si.Motion.DOWN): ["mousedown", "2"],
            si.MouseButton(si.Button.RIGHT, si.Motion.UP): ["mouseup", "3"],
            si.MouseButton(si.Button.BACK, si.Motion.TAP): ["click", "8"],
            si.MouseButton(si.Button.FORWARD, si.Motion.TAP): ["click", "9"],
            si.Wheel(0, 1): ["click", "4"],
            si.Wheel(0, -1): ["click", "5"],
            si.Wheel(-1, 0): ["click", "6"],
            si.Wheel(1, 0): ["click", "7"],
        }
        for action, args in cases.items():
            self.assertEqual(si.xdotool_args(action, _DESKTOP), args, action)

    def test_a_mouse_leave_needs_a_point_to_leave_to(self) -> None:
        with self.assertRaises(ValueError):
            si.xdotool_args(si.MouseLeave(), si.XdotoolTarget("77", None, None))

    def test_window_actions_address_the_window(self) -> None:
        self.assertEqual(si.xdotool_args(si.WindowFocus(), _DESKTOP), ["windowfocus", "--sync", "77"])
        self.assertEqual(si.xdotool_args(si.WindowUnfocus(), _DESKTOP), ["search", "--maxdepth", "0", "", "windowfocus", "--sync"])
        self.assertEqual(si.xdotool_args(si.WindowResize(800, 450), _DESKTOP), ["windowsize", "--sync", "77", "800", "450"])


class Vocabulary(unittest.TestCase):
    def test_a_wheel_step_off_one_notch_is_refused(self) -> None:
        for x, y in ((1, 1), (0, 2), (0, 0)):
            with self.assertRaises(ValueError, msg=(x, y)):
                si.Wheel(x, y)


if __name__ == "__main__":
    unittest.main()
