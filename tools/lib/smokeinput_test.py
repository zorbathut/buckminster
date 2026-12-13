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


class WebDriverSources(unittest.TestCase):
    def test_keys_are_one_keyboard_source_by_webdriver_key_value(self) -> None:
        actions = si.WebDriverInput(1.0)
        self.assertEqual(actions.sources([si.Key("KeyA", si.Motion.TAP)]), [{"type": "key", "id": "keyboard", "actions": [{"type": "keyDown", "value": "a"}, {"type": "keyUp", "value": "a"}]}])
        command = [si.Key("MetaLeft", si.Motion.DOWN), si.Key("ShiftRight", si.Motion.TAP), si.Key("MetaLeft", si.Motion.UP)]
        self.assertEqual(actions.sources(command), [{"type": "key", "id": "keyboard", "actions": [{"type": "keyDown", "value": "\ue03d"}, {"type": "keyDown", "value": "\ue050"}, {"type": "keyUp", "value": "\ue050"}, {"type": "keyUp", "value": "\ue03d"}]}])
        burst = si.Burst((si.Key("KeyK", si.Motion.DOWN), si.Key("MetaLeft", si.Motion.TAP), si.Key("KeyK", si.Motion.UP)))
        self.assertEqual(actions.sources([burst]), [{"type": "key", "id": "keyboard", "actions": [{"type": "keyDown", "value": "k"}, {"type": "keyDown", "value": "\ue03d"}, {"type": "keyUp", "value": "\ue03d"}, {"type": "keyUp", "value": "k"}]}])

    def test_a_code_with_no_key_value_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            si.WebDriverInput(1.0).sources([si.Key("Numpad5", si.Motion.TAP)])

    def test_sources_pause_through_each_others_ticks(self) -> None:
        # Shift held around a click: the click lands between Shift's down and up.
        shifted_click = [si.Key("ShiftLeft", si.Motion.DOWN), si.MouseButton(si.Button.LEFT, si.Motion.TAP), si.Key("ShiftLeft", si.Motion.UP)]
        pause = {"type": "pause"}
        self.assertEqual(si.WebDriverInput(1.0).sources(shifted_click), [
            {"type": "key", "id": "keyboard", "actions": [{"type": "keyDown", "value": "\ue008"}, pause, pause, {"type": "keyUp", "value": "\ue008"}]},
            {"type": "pointer", "id": "mouse", "parameters": {"pointerType": "mouse"}, "actions": [pause, {"type": "pointerDown", "button": 0}, {"type": "pointerUp", "button": 0}, pause]},
        ])

    def test_moves_are_in_css_pixels_and_the_wheel_scrolls_where_the_pointer_is(self) -> None:
        actions = si.WebDriverInput(2.0)
        pointer = {"type": "pointer", "id": "mouse", "parameters": {"pointerType": "mouse"}}
        self.assertEqual(actions.sources([si.MouseMove(201, 123)]), [{**pointer, "actions": [{"type": "pointerMove", "origin": "viewport", "x": 100, "y": 62}]}])
        self.assertEqual(actions.sources([si.MouseButton(si.Button.RIGHT, si.Motion.TAP)]), [{**pointer, "actions": [{"type": "pointerDown", "button": 2}, {"type": "pointerUp", "button": 2}]}])
        # A notch up is a scroll up: a negative deltaY.
        self.assertEqual(actions.sources([si.Wheel(0, 1)]), [{"type": "wheel", "id": "wheel", "actions": [{"type": "scroll", "origin": "viewport", "x": 100, "y": 62, "deltaX": 0, "deltaY": -si.WEBDRIVER_NOTCH}]}])
        self.assertEqual(actions.sources([si.Wheel(1, 0)])[0]["actions"], [{"type": "scroll", "origin": "viewport", "x": 100, "y": 62, "deltaX": si.WEBDRIVER_NOTCH, "deltaY": 0}])

    def test_what_webdriver_cant_do_is_refused(self) -> None:
        for action in (si.MouseLeave(), si.WindowFocus(), si.WindowResize(800, 450)):
            with self.assertRaises(ValueError, msg=str(action)):
                si.WebDriverInput(1.0).sources([action])


class WebDriverGroups(unittest.TestCase):
    def test_a_group_closes_once_everything_pressed_is_up(self) -> None:
        group = si.WebDriverGroup()
        self.assertFalse(group.add(si.Key("ShiftLeft", si.Motion.DOWN)))
        self.assertFalse(group.add(si.MouseButton(si.Button.LEFT, si.Motion.DOWN)))
        self.assertFalse(group.add(si.Key("ShiftLeft", si.Motion.UP)))
        self.assertTrue(group.add(si.MouseButton(si.Button.LEFT, si.Motion.UP)))
        self.assertEqual(len(group.actions), 4)

    def test_taps_moves_and_bursts_close_a_group_at_once(self) -> None:
        for action in (si.Key("KeyA", si.Motion.TAP), si.MouseMove(1, 2), si.Wheel(0, 1), si.Burst((si.Key("KeyK", si.Motion.DOWN), si.Key("KeyK", si.Motion.UP)))):
            self.assertTrue(si.WebDriverGroup().add(action), action)


if __name__ == "__main__":
    unittest.main()
