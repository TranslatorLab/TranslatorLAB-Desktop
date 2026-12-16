"""Ren'Py dialogue identity regression, entirely in memory.

The source fixture is the inertly inspected Say at chapter1.rpy:146 in
TheWitchingHour 0.10. No game AST, game code, real cache, save or process is used
by these tests. Numeric runtime templates belong to capable display sinks;
the Ren'Py dialogue bridge deliberately looks up its original source exactly.
"""

import copy
import os
import pathlib
import types
import unittest
from unittest import mock


ROOT = pathlib.Path(__file__).resolve().parents[2]
BRIDGE = ROOT / "bridge" / "renpy8" / "bridge.rpy"
SOURCE = (
    "It could be. But if you mention this to the Queen please don't tell her "
    "what transpired there with [w2]. Because then she might be curious of "
    "other things."
)
TRANSLATION = (
    "有可能。但你要是跟女王提起这件事，千万别告诉她我和[w2]在那里发生了什么，"
    "不然她可能还会对其他事情感到好奇。"
)


def load_bridge():
    lines = BRIDGE.read_text(encoding="utf-8").splitlines()
    source = "\n".join(line[4:] if line.startswith("    ") else line for line in lines[1:])
    namespace = {}
    with mock.patch.dict(os.environ, {}, clear=True):
        exec(compile(source, str(BRIDGE), "exec"), namespace)
        bridge = namespace["_EnCnLiveTranslatorBridge"]()
        bridge.enabled = True
    return namespace, bridge


class MemoryText:
    def __init__(self, text):
        self.text = [text]
        self.slow = True
        self.calls = []

    def set_text(self, text, **kwargs):
        self.calls.append((text, kwargs))
        self.text = [text]
        return True


class RuntimeTemplateIdentityTests(unittest.TestCase):
    def setUp(self):
        self.namespace, self.bridge = load_bridge()
        self.game_state = {"w2": "Phoebe", "persistent": {"gallery": [False]}, "save": {"chapter": 1}}
        self.substitution_calls = []

        def substitute(text, **kwargs):
            self.substitution_calls.append((text, kwargs))
            return text.replace("[w2]", self.game_state["w2"]), False

        self.namespace["renpy"] = types.SimpleNamespace(
            substitutions=types.SimpleNamespace(substitute=substitute),
            redraw=lambda widget, delay: None,
        )

    def seed(self, source, translation, kind="dialogue"):
        self.bridge.cache = {self.bridge._cache_key(kind, source): translation}
        self.bridge.cache_by_text = self.bridge._build_cache_by_text(self.bridge.cache)

    def current(self, original=SOURCE):
        widget = MemoryText(original.replace("[w2]", self.game_state["w2"]))
        return {
            "source": original,
            "context": "renpy:game/scripts/chapter1.rpy:146#say",
            "widget": widget,
            "expected_display": widget.text[0],
        }

    def test_capture_retains_original_interpolation_identity(self):
        Say = type("Say", (), {})
        node = Say()
        node.what = SOURCE
        node.who = "w1"
        node.filename = "game/scripts/chapter1.rpy"
        node.linenumber = 146
        before = copy.deepcopy(self.game_state)
        with mock.patch("builtins.open", side_effect=AssertionError("unexpected file access")):
            entry = self.bridge._visible_dialogue_entry(
                node, SOURCE.replace("[w2]", "Phoebe"), "Andemira", {})
        self.assertEqual(entry["text"], SOURCE)
        self.assertNotIn("Phoebe", entry["text"])
        self.assertEqual(entry["speaker_key"], "w1")
        self.assertEqual(self.game_state, before)

    def test_broken_numeric_interpolation_key_cannot_match_original(self):
        broken = SOURCE.replace("[w2]", "[w{0}]")
        self.seed(broken, TRANSLATION.replace("[w2]", "[w{0}]"))
        current = self.current()
        self.assertIsNone(self.bridge._cached("dialogue", SOURCE, current["context"]))
        self.assertEqual(current["widget"].text, [SOURCE.replace("[w2]", "Phoebe")])
        self.assertEqual(current["widget"].calls, [])

    def test_original_exact_cache_applies_and_expands_current_name(self):
        self.seed(SOURCE, TRANSLATION)
        current = self.current()
        before = copy.deepcopy(self.game_state)
        with mock.patch("builtins.open", side_effect=AssertionError("unexpected file access")):
            cached = self.bridge._cached("dialogue", SOURCE, current["context"])
            result = self.bridge._apply_dialogue(current, cached)
        self.assertEqual(result, (True, "applied"))
        self.assertEqual(current["widget"].text, [TRANSLATION.replace("[w2]", "Phoebe")])
        self.assertEqual(current["widget"].calls[0][1], {"substitute": False, "update": True})
        self.assertEqual(self.substitution_calls[0][1], {"scope": None, "force": False, "translate": False})
        self.assertEqual(self.game_state, before)
        self.assertEqual(self.bridge.cache[self.bridge._cache_key("dialogue", SOURCE)], TRANSLATION)

    def test_new_scope_expands_name_without_reusing_previous_display(self):
        self.seed(SOURCE, TRANSLATION)
        first = self.current()
        cached = self.bridge._cached("dialogue", SOURCE, first["context"])
        self.assertEqual(self.bridge._apply_dialogue(first, cached), (True, "applied"))
        first_display = first["widget"].text[0]
        self.game_state["w2"] = "Selene"  # External simulated game progression.
        before = copy.deepcopy(self.game_state)
        second = self.current()
        with mock.patch("builtins.open", side_effect=AssertionError("unexpected file access")):
            cached = self.bridge._cached("dialogue", SOURCE, second["context"])
            self.assertEqual(self.bridge._apply_dialogue(second, cached), (True, "applied"))
        self.assertEqual(second["widget"].text, [TRANSLATION.replace("[w2]", "Selene")])
        self.assertNotIn("Phoebe", second["widget"].text[0])
        self.assertEqual(first["widget"].text[0], first_display)
        self.assertEqual(self.game_state, before)
        self.assertEqual(self.bridge.cache[self.bridge._cache_key("dialogue", SOURCE)], TRANSLATION)

    def test_plain_dialogue_number_requires_exact_source_cache(self):
        source, translation = "I waited 2 days.", "我等了两天。"
        self.seed("I waited {0} days.", "我等了{0}天。")
        self.assertIsNone(self.bridge._cached("dialogue", source))
        self.seed(source, translation)
        current = self.current(source)
        self.assertEqual(self.bridge._apply_dialogue(current, self.bridge._cached("dialogue", source)),
                         (True, "applied"))
        self.assertEqual(current["widget"].text, [translation])


if __name__ == "__main__":
    unittest.main()
