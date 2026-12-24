"""Structured engine diagnostics never become translatable UI captures."""
import unittest
from test_bridge_static import load_bridge_class


class DiagnosticTextTests(unittest.TestCase):
    def test_structured_reports_are_ineligible_for_capture(self):
        _, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        reports = [
            'File "game/a b.rpy", line 2: keyword argument is incompatible.\n    xalign 1 xpos 10\n      ^',
            'File "ui.rpy", line {1}: expected a statement.\r\n    pause .5\r\n    ^\r\n',
            'Traceback (most recent call last):\n  File "game/script.rpy", line 42, in script\nException: No idle image.',
            '{{a=edit:{0}:game/script.rpy}}File "game/script.rpy", line {1}{{/a}}, in script call\n    call screen map\nException: No idle image.',
            'File "renpy/display/screen.py", line 127, in render\nValueError: invalid value',
            '-- Full Traceback ------------------------------------------------\nTypeError: invalid argument',
            "I'm sorry, but an uncaught exception occurred.\nWhile running game code:\nValueError: invalid argument",
            'File "game/script.rpy", line 42, in script call\n    call screen map',
        ]
        for text in reports:
            with self.subTest(text=text):
                self.assertTrue(bridge._is_diagnostic_text(text))
                self.assertFalse(bridge._eligible_ui_text(text))

    def test_old_parse_reports_cannot_be_replayed(self):
        _, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.source_language = "en"
        bridge.target_language = "zh-CN"
        report = 'File "game/a.rpy", line 9: expected statement.\n    xpos 0\n    ^'
        bridge.cache = {bridge._cache_key("script", report): "stale",
                        bridge._cache_key("ui", report): "stale",
                        bridge._cache_key("ui", "Welcome"): "valid"}
        bridge.cache_by_text = bridge._build_cache_by_text(bridge.cache)
        self.assertNotIn("*\x1f" + report, bridge.cache_by_text)
        self.assertIsNone(bridge._cached("script", report))
        self.assertIsNone(bridge._cached_ui(report))
        self.assertEqual("valid", bridge._cached_ui("Welcome"))

    def test_story_words_and_plain_ui_are_not_reports(self):
        _, bridge_type = load_bridge_class()
        bridge = bridge_type()
        bridge.enabled = True
        ordinary = [
            'File "game/map.rpy", line 2: This is a clue.',
            'File "notes.txt", line 2: Try again.\n   North\n   ^',
            'File "game/map.rpy", line 2: Go up!\n   North\n   ^ here',
            'An error in the map brought us to this restaurant.',
            'There was an exception to every rule.',
            'She said: File "game/script.rpy", line 42 is a clue.',
            'Exception: I may be late tonight.',
            '[Rachel.c], [Zoey.c]s best friend, hears mischievous laughter.',
            "I'm sorry, but an uncaught exception occurred.",
            'While running game code is what the engineer called it.',
            'The traceback led us to a surprising error.',
            '{color=#fff}Open map{/color}',
        ]
        for text in ordinary:
            with self.subTest(text=text):
                self.assertFalse(bridge._is_diagnostic_text(text))


if __name__ == '__main__':
    unittest.main()
