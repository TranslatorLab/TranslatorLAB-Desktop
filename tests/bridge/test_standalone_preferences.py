"""Native Ren'Py preferences in exported packs, without any game data."""
import ast
import builtins
import copy
import textwrap
import unittest
from types import SimpleNamespace as Obj

from test_native_font_resolver import ROOT, native_template_python


def preferences_code():
    source = (ROOT / "src/TranslatorLab.Core/RenPyStandalonePreferences.cs").read_text(encoding="utf8")
    return textwrap.dedent(source.split("init 905 python in _lt_native_languages:\n")[1].split('"""')[0])


class Node(Obj):
    def copy(self, constant):
        return copy.copy(self)


class PreferencesTests(unittest.TestCase):
    language = "live_translator_schinese_from_auto"

    def setUp(self):
        self.config = Obj(language="english", start_callbacks=[], change_language_callbacks=[])
        self.prefs = Obj(language=None)
        self.available = {self.language}
        self.env = {}
        self.ui = Obj(_label=object(), _textbutton=object())
        self.layout = Obj(MultiBox=object(), Grid=object())
        self.slast = Obj(NOT_CONST=0, SLNode=Obj(__init__=lambda n, loc: setattr(n, "serial", 99)))
        self.ns = dict(_b=builtins, _ast=ast, _os=Obj(environ=self.env), text_types=(str,),
                       _api=Obj(known_languages=lambda: self.available),
                       _r=Obj(config=self.config, game=Obj(preferences=self.prefs), ui=self.ui,
                              display=Obj(layout=self.layout)),
                       managed_languages={self.language}, asset_languages={self.language: "english"},
                       names={self.language: "简体中文（翻译器） · Auto"}, font="CJK.otf")
        required = {"native_widget_kind", "literal_language_button", "extend_button_groups", "available", "label"}
        functions = [n for n in ast.parse(native_template_python()).body
                     if isinstance(n, ast.FunctionDef) and n.name in required]
        exec(compile(ast.Module(body=functions, type_ignores=[]), "managed-support", "exec"), self.ns)
        exec(compile(preferences_code(), "preferences", "exec"), self.ns)
        self.title = Node(displayable=self.ui._label, positional=['"Language"'], keyword=[])
        self.button = Node(displayable=self.ui._textbutton, positional=['"English"'], location=("screens", 10),
                           keyword=[("text_font", '"latin.ttf"'), ("action", 'Language("english")')], serial=1)
        self.box = Node(displayable=self.layout.MultiBox, positional=[], children=[self.title, self.button],
                        default_keywords={"layout": "vertical"}, keyword=[("style_prefix", '"radio"')])
        self.root = Node(name="preferences")

    def install(self):
        return self.ns["extend_button_groups"]([self.root, self.box] + self.box.children, self.slast)

    def test_adds_native_action_once_without_replacing_original(self):
        self.assertEqual(1, self.install())
        self.assertEqual(0, self.install())
        title, original, new = self.box.children
        self.assertIs(title, self.title)
        self.assertIs(original, self.button)
        self.assertEqual("True", dict(original.keyword)["sensitive"])
        self.assertEqual('Language("english")', dict(original.keyword)["action"])
        self.assertNotIn("sensitive", dict(new.keyword))
        self.assertEqual("简体中文", ast.literal_eval(new.positional[0]))
        self.assertEqual("CJK.otf", ast.literal_eval(dict(new.keyword)["text_font"]))
        self.assertEqual("Language(%r)" % self.language, dict(new.keyword)["action"])
        self.assertNotEqual(original.serial, new.serial)
        self.assertIsNone(self.prefs.language)

    def test_preserves_user_choice_only_while_matching_pack_is_installed(self):
        self.install()
        start, = self.config.start_callbacks
        change, = self.config.change_language_callbacks
        start()
        self.assertEqual("english", self.config.language)
        self.prefs.language = self.language
        change()
        self.assertIsNone(self.config.language)
        self.config.language = "english"
        start()
        self.assertIsNone(self.config.language)
        self.prefs.language = "english"
        change()
        self.assertEqual("english", self.config.language)
        self.prefs.language = self.language
        self.env["RENPY_LANGUAGE"] = "german"
        start()
        self.assertEqual("english", self.config.language)
        self.env.clear()
        self.available.clear()
        start()
        self.assertEqual("english", self.config.language)

    def test_default_source_needs_no_language_override(self):
        self.button.keyword = [("action", "Language(None)")]
        self.config.language = None
        self.title.positional = ['_("Language")']
        self.assertEqual(1, self.install())
        self.assertEqual([], self.config.start_callbacks)
        self.assertEqual([], self.config.change_language_callbacks)
        self.assertNotIn("sensitive", dict(self.button.keyword))

    def test_registered_source_retains_original_sensitivity(self):
        self.available.add("english")
        self.assertEqual(1, self.install())
        self.assertNotIn("sensitive", dict(self.button.keyword))

    def test_skip_other_menus_actions_layouts_and_unavailable_packs(self):
        for obj, attr, value in [
            (self.root, "name", "main_menu"), (self.title, "positional", ['"Audio"']),
            (self.button, "keyword", [("action", "Language(variable)")]),
            (self.button, "keyword", [("action", '[Language("english"), Return()]')]),
            (self.button, "keyword", self.button.keyword + [("id", '"button"')]),
            (self.box, "keyword", self.box.keyword + [("ysize", "42")]),
            (self.box, "default_keywords", {"layout": "horizontal"}),
            (self.config, "language", "german"),
        ]:
            with self.subTest(attr=attr, value=value):
                original = getattr(obj, attr)
                setattr(obj, attr, value)
                self.assertEqual(0, self.install())
                setattr(obj, attr, original)
        self.ns["asset_languages"][self.language] = "spanish"
        self.assertEqual(0, self.install())
        self.ns["asset_languages"][self.language] = "english"
        self.available.clear()
        self.assertEqual(0, self.install())
        self.assertEqual([], self.config.start_callbacks)
        self.assertEqual(2, len(self.box.children))
