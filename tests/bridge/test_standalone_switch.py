"""Only run the translator's own template with an isolated engine double."""
import ast
import builtins
import textwrap
import types
import unittest
from test_native_font_resolver import ROOT, native_template_python


def production_switch():
    code = (ROOT / "src/EnCn.LiveTranslator.Core/RenPyNativePackageService.cs").read_text(encoding="utf-8")
    body = code.split('const string StandaloneSwitch = """', 1)[1].split('"""', 1)[0]
    return textwrap.dedent(body.split("init 980 python in _lt_native_languages:\n", 1)[1])


class Keymap:
    __slots__ = ("keymap",)

    def __init__(self, **actions):
        self.keymap = actions


class StandaloneSwitchTests(unittest.TestCase):
    def setUp(self):
        self.prefs = types.SimpleNamespace(language=None)
        self.bindings = []
        self.packs = {"live_translator_japanese", "live_translator_schinese"}
        self.languages = self.packs | {"german", "live_translator_unregistered", None}
        self.history = []
        self.api = types.SimpleNamespace(known_languages=lambda: set(self.languages), Keymap=Keymap, run=lambda a: a())
        self.engine = types.SimpleNamespace(game=types.SimpleNamespace(preferences=self.prefs),
                                            config=types.SimpleNamespace(underlay=self.bindings),
                                            display=types.SimpleNamespace(behavior=types.SimpleNamespace(Keymap=Keymap)))
        self.ns = dict(_b=builtins, _api=self.api, _r=self.engine, _s=types.SimpleNamespace(Language=self.action),
                       managed_languages=self.packs, names={}, text_types=(str,))
        definitions = [node for node in ast.parse(native_template_python()).body
                       if isinstance(node, ast.FunctionDef) and node.name == "available"]
        exec(compile(ast.Module(body=definitions, type_ignores=[]), "available", "exec"), self.ns)

    def action(self, language):
        def apply():
            self.history.append(language)
            self.prefs.language = language
        return apply

    def install(self):
        exec(compile(production_switch(), "standalone-switch", "exec"), self.ns)

    def press(self):
        self.bindings[0].keymap["ctrl_shift_K_l"]()

    def test_native_choice_is_restored_and_unowned_prefix_excluded(self):
        self.prefs.language = "german"
        self.install()
        self.assertEqual([], self.history)
        for _ in range(3):
            self.press()
        self.assertEqual(sorted(self.packs) + ["german"], self.history)
        self.prefs.language = None
        for _ in range(3):
            self.press()
        self.assertIsNone(self.prefs.language)

    def test_restarted_inside_pack_or_missing_language_returns_to_original(self):
        self.install()
        self.prefs.language = sorted(self.packs)[-1]
        self.press()
        self.assertIsNone(self.prefs.language)
        self.prefs.language = "german"
        self.press()
        self.languages.remove("german")
        self.press()
        self.press()
        self.assertIsNone(self.prefs.language)

    def test_missing_registration_and_deferred_discovery(self):
        self.languages.difference_update(self.packs)
        self.install()
        self.press()
        self.assertEqual([], self.history)
        self.languages.add("live_translator_japanese")
        self.press()
        self.press()
        self.assertEqual(["live_translator_japanese", None], self.history)

    def test_existing_key_binding_wins(self):
        self.bindings.append(Keymap(ctrl_shift_K_l=lambda: self.history.append("existing")))
        self.install()
        self.assertEqual(1, len(self.bindings))
        self.press()
        self.assertEqual(["existing"], self.history)

    def test_repeated_registration_and_legacy_keymap(self):
        del self.api.Keymap
        self.install()
        self.install()
        self.assertEqual(1, len(self.bindings))
        self.press()
        self.assertEqual("live_translator_japanese", self.prefs.language)

    def test_missing_shared_support_and_missing_keymap_do_not_break_init(self):
        exec(compile(production_switch(), "standalone-switch", "exec"), {})
        del self.api.Keymap
        del self.engine.display.behavior.Keymap
        self.install()
        self.assertEqual([], self.bindings)


if __name__ == "__main__":
    unittest.main()
