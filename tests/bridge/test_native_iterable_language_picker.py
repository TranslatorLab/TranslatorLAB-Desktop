"""The reviewed Elena picker AST, with no game code or conditions executed."""
import ast
import copy
import types
import unittest

from test_bridge_static import load_bridge_class
from test_native_language_controls import Node, adapter_namespace


TARGET = "live_translator_schinese_from_auto"


def picker_namespace(source=None):
    ns = adapter_namespace(source)
    ns["managed_languages"] = {TARGET}
    ns["names"] = {TARGET: "简体中文（翻译器） · 自动识别"}
    ns["_api"].known_languages = lambda: {TARGET}
    ns["_r"].display.behavior = types.SimpleNamespace(Button=type("Button", (), {}))
    ns["_r"].text = types.SimpleNamespace(text=types.SimpleNamespace(Text=type("Text", (), {})))
    ns["_r"].config = types.SimpleNamespace(screen_width=600, screen_height=1000)
    return ns


def node(kind, line, **attrs):
    return type(kind, (Node,), {})(location=("game/screens.rpy", line), **attrs)


def actual_picker_fixture(ns):
    """Data-only fields transcribed from archived screens.rpyc slot1 AST.

    Verified archive SHA 074a8856316d4e27ea4fdac2cf52927a5bfa03723b668ee404cdb1042ee4eb22.
    Actual screen uses independent OK->Return; the loop's only Python is unpack.
    """
    text = node("SLDisplayable", 51, displayable=ns["_r"].text.text.Text,
                children=[], positional=["lbl"], default_keywords={},
                keyword=[("size", "22"), ("bold", "True"), ("align", "(0.5, 0.5)")])
    button = node("SLDisplayable", 45, displayable=ns["_r"].display.behavior.Button,
                  children=[text], positional=[], default_keywords={}, keyword=[
                      ("xsize", "244"), ("ysize", "56"),
                      ("background", "rbox((C_ACCENT if _preferences.language == lang else C_SURFACE2), 24)"),
                      ("hover_background", "rbox(C_ACCENT, 24)"), ("action", "Language(lang)")])
    unpack = node("SLPython", 44, code=types.SimpleNamespace(source="lbl, lang  = _sl2_i", mode="exec"))
    loop = node("SLFor", 44, variable="_sl2_i", index_expression=None, keyword=[],
                expression='(("English", None), ("Türkçe", "turkish"))', children=[unpack, button])
    box = node("SLDisplayable", 42, displayable=ns["_r"].display.layout.MultiBox,
               positional=[], keyword=[("spacing", "12")], default_keywords={"layout": "horizontal"}, children=[loop])
    picker = node("SLScreen", 41, name="language_picker", children=[box])
    use = node("SLUse", 64, target="language_picker", children=[], block=None)
    ok = node("SLUse", 65, target="menu_button", children=[], block=None,
              args=types.SimpleNamespace(arguments=[(None, '"OK"'), (None, "Return()"), (None, "C_ACCENT")]))
    frame = node("SLDisplayable", 57, children=[use, ok], keyword=[("align", "(0.5, 0.45)"),
                 ("xsize", "500"), ("spacing", "26")])
    select = node("SLScreen", 54, name="language_select", modal="True", children=[frame])
    return picker, box, loop, button, text, unpack, select, ok


class NativeIterableLanguagePickerTests(unittest.TestCase):
    def setUp(self):
        self.ns = picker_namespace()
        self.fixture = actual_picker_fixture(self.ns)
        self.picker, self.box, self.loop, self.button, self.text, self.unpack, self.select, self.ok = self.fixture

    def extend(self):
        return self.ns["extend_iterable_language_picker"](list(self.ns["walk_nodes"](self.picker)))

    def assert_unchanged(self, operation):
        before = copy.deepcopy(self.fixture)
        self.assertEqual(0, operation())
        for old, current in zip(before, self.fixture):
            self.assertEqual(vars(old), vars(current)) if not getattr(current, "children", ()) else None
        self.assertEqual(before[1].default_keywords, self.box.default_keywords)
        self.assertEqual(before[2].expression, self.loop.expression)
        self.assertEqual(before[3].keyword, self.button.keyword)
        self.assertEqual(before[7].args.arguments, self.ok.args.arguments)

    def test_old_button_group_rejects_actual_loop_new_adapter_adds_native_choice(self):
        slast = types.SimpleNamespace(NOT_CONST=0, SLNode=Node)
        self.assertEqual(0, self.ns["extend_button_groups"](list(self.ns["walk_nodes"](self.picker)), slast))
        before_pairs = ast.literal_eval(self.loop.expression)
        original_ids = [id(item) for item in self.fixture]
        original_serials = [item.serial for item in self.fixture]
        original_button = list(self.button.keyword)
        original_ok = list(self.ok.args.arguments)
        shared_defaults = self.box.default_keywords
        self.assertEqual(1, self.extend())
        self.assertEqual(before_pairs + (("简体中文", TARGET),), ast.literal_eval(self.loop.expression))
        self.assertEqual({"layout": "vertical"}, self.box.default_keywords)
        self.assertEqual({"layout": "horizontal"}, shared_defaults)
        self.assertIsNot(shared_defaults, self.box.default_keywords)
        self.assertEqual(original_button, self.button.keyword)
        self.assertEqual(original_ok, self.ok.args.arguments)
        self.assertEqual("lbl, lang  = _sl2_i", self.unpack.code.source)
        self.assertEqual(original_ids, [id(item) for item in self.fixture])
        self.assertEqual(original_serials, [item.serial for item in self.fixture])
        self.assertEqual(0, self.extend())
        self.assertLessEqual(244, 500)
        self.assertEqual(192, 3 * 56 + 2 * 12)
        self.assertGreater(3 * 244 + 2 * 12, 600)

    def test_dynamic_and_unknown_language_lists_are_left_unchanged(self):
        for expression in ("game_languages", "get_languages()", "[(name, lang) for name, lang in game_languages]",
                           "(('English', None), ('Türkçe', 'turkish'), ('Other', 'fr'))",
                           "(('English', 'en'), ('Türkçe', 'turkish'))",
                           "(('English', None), ('Other', None))"):
            with self.subTest(expression=expression):
                self.loop.expression = expression
                self.assert_unchanged(self.extend)

    def test_unpack_variables_or_extra_loop_side_effects_are_rejected_without_execution(self):
        for source in ("lbl, other = _sl2_i", "other, lang = _sl2_i", "lbl, lang = different",
                       "lbl, lang = _sl2_i\npersistent.language_chosen = True",
                       "lbl, lang = _sl2_i\nraise AssertionError('must never execute')"):
            with self.subTest(source=source):
                self.unpack.code.source = source
                self.assert_unchanged(self.extend)
        self.unpack.code.source = "lbl, lang = _sl2_i"
        self.loop.index_expression = "side_effect()"
        self.assert_unchanged(self.extend)

    def test_non_native_actions_labels_and_callbacks_are_rejected(self):
        for action in ("Language(other)", "[Language(lang), Return()]", "Function(choose_language, lang)",
                       "[Language(lang), SetVariable('persistent.language_chosen', True)]"):
            with self.subTest(action=action):
                self.button.keyword[-1] = ("action", action)
                self.assert_unchanged(self.extend)
        self.button.keyword[-1] = ("action", "Language(lang)")
        for name in ("xpos", "at", "sensitive", "selected", "hovered", "alternate"):
            with self.subTest(keyword=name):
                self.button.keyword.append((name, "callback()"))
                self.assert_unchanged(self.extend)
                self.button.keyword.pop()
        self.text.positional = ["translate_label(lbl)"]
        self.assert_unchanged(self.extend)

    def test_unknown_structure_sizes_or_layout_are_rejected(self):
        self.loop.children.append(node("SLPython", 52, code=types.SimpleNamespace(source="side_effect()")))
        self.assert_unchanged(self.extend)
        self.loop.children.pop()
        self.button.keyword[0] = ("xsize", "button_width")
        self.assert_unchanged(self.extend)
        self.button.keyword[0] = ("xsize", "244")
        self.box.keyword.append(("xpos", "100"))
        self.assert_unchanged(self.extend)
        self.box.keyword.pop()
        self.button.atl_transform = object()
        self.assert_unchanged(self.extend)

    def test_multiple_managed_choices_or_overlong_fixed_button_label_do_not_expand(self):
        self.ns["managed_languages"].add("other_target")
        self.ns["_api"].known_languages = lambda: {TARGET, "other_target"}
        self.assert_unchanged(self.extend)
        self.ns["_api"].known_languages = lambda: {TARGET}
        self.ns["names"][TARGET] = "这是一个超过固定按钮宽度的语言名称"
        self.assert_unchanged(self.extend)

    def test_unknown_or_smaller_virtual_viewport_is_not_modified(self):
        for size in ((320, 568), (600, 600), (None, None), (800, 1000)):
            with self.subTest(size=size):
                self.ns["_r"].config.screen_width, self.ns["_r"].config.screen_height = size
                self.assert_unchanged(self.extend)
    def test_native_choice_retains_english_and_chinese_capture_and_independent_ok(self):
        self.assertEqual(1, self.extend())
        namespace, bridge_type = load_bridge_class()
        preferences = types.SimpleNamespace(language=TARGET)
        persistent = {"language_chosen": False, "save": "unchanged"}
        namespace["renpy"] = types.SimpleNamespace(game=types.SimpleNamespace(preferences=preferences))
        bridge = bridge_type()
        bridge.enabled = True
        bridge.native_language = TARGET
        captured = []
        bridge._report_playback_state = lambda: None
        bridge._install_hooks = lambda: None
        bridge._reload_cache_if_changed = lambda: False
        bridge._submit_stable_text = lambda: captured.append("submit_current")
        bridge._heartbeat_visible_untranslated = lambda: captured.append("capture_visible")
        bridge._clear_menu_context = lambda: None

        def choose(language):
            # The unchanged native action's only contract is selecting language.
            preferences.language = language
            bridge.pump()

        pairs = ast.literal_eval(self.loop.expression)
        choose(pairs[0][1])
        self.assertEqual(["submit_current", "capture_visible"], captured)
        self.assertTrue(bridge._native_language_active())
        choose(pairs[-1][1])
        self.assertEqual(["submit_current", "capture_visible"] * 2, captured)
        self.assertTrue(bridge._native_language_active())
        events = []
        while not bridge.outbound.empty():
            item = bridge.outbound.get_nowait()
            if item.get("type") == "native_language_state": events.append(item)
        self.assertEqual([True, True], [item["active"] for item in events])
        self.assertEqual([1, 2], [item["language_revision"] for item in events])
        self.assertEqual(["", TARGET], [item["language"] for item in events])
        self.assertEqual("Return()", self.ok.args.arguments[1][1])
        self.assertEqual({"language_chosen": False, "save": "unchanged"}, persistent)


if __name__ == "__main__":
    unittest.main()
