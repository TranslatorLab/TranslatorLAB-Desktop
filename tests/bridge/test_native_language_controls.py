"""Exercise the production native language adapter, without executing game code."""
import ast
import builtins
import copy
import itertools
import types
import unittest

from test_native_font_resolver import native_template_python


class Node:
    serials = itertools.count(1)
    def __init__(self, location=("game/screens.rpy", 1), **attrs):
        self.serial = next(Node.serials)
        self.location = location
        self.__dict__.update(attrs)
    def copy(self, unused):
        return copy.deepcopy(self)


def adapter_namespace(source=None):
    tree = ast.parse(source or native_template_python())
    definitions = [node for node in tree.body if isinstance(node, ast.FunctionDef)]
    layout = types.SimpleNamespace(MultiBox=type("MultiBox", (), {}), Grid=type("Grid", (), {}))
    namespace = {"_b": builtins, "_ast": ast, "text_types": (str,),
                 "_r": types.SimpleNamespace(ui=types.SimpleNamespace(_textbutton=type("_textbutton", (), {})),
                                             display=types.SimpleNamespace(layout=layout)),
                 "_api": types.SimpleNamespace(known_languages=lambda: {"live_translator_schinese"}),
                 "managed_languages": {"live_translator_schinese"},
                 "names": {"live_translator_schinese": "简体中文（翻译器）"}}
    exec(compile(ast.Module(body=definitions, type_ignores=[]), "native language adapter", "exec"), namespace)
    return namespace


class NativeLanguageControlsTests(unittest.TestCase):
    def setUp(self):
        self.ns = adapter_namespace()
        self.renpy = self.ns["_r"]
        self.slast = types.SimpleNamespace(NOT_CONST=0, SLNode=Node)

    def button(self, language, compound=False, suffix=None):
        action = "Language(%r)" % language
        if compound:
            action = "[" + action + ", SetVariable('persistent.lang_chosen', True), Return()]"
        if suffix: action = "[" + action + ", " + suffix + "]"
        return Node(displayable=self.renpy.ui._textbutton, children=[], positional=[repr(language or "English")],
                    keyword=[("action", action), ("xalign", "0.5")], default_keywords={})

    def box(self, children, grid=False):
        return Node(displayable=self.renpy.display.layout.Grid if grid else self.renpy.display.layout.MultiBox,
                    positional=["2", "9"] if grid else [], keyword=[], children=children,
                    default_keywords={} if grid else {"layout": "vertical"})

    def extend(self, root):
        return self.ns["extend_button_groups"](list(self.ns["walk_nodes"](root)), self.slast)

    def test_preferences_inside_game_menu_transclusion_gets_native_choice(self):
        buttons = [self.button(None), self.button("de")]
        box = self.box(buttons)
        root = Node(children=[Node(children=[], block=Node(children=[box]))])
        originals = [copy.deepcopy(vars(button)) for button in buttons]
        self.assertEqual(1, self.extend(root))
        self.assertEqual(3, len(box.children))
        self.assertEqual(originals, [vars(button) for button in buttons])
        self.assertEqual("Language('live_translator_schinese')", dict(box.children[-1].keyword)["action"])
        self.assertEqual(0, self.extend(root))

    def test_victoria_grid_spare_cell_preserves_completion_and_unique_serial(self):
        buttons = [self.button(None, True)] + [self.button("lang%d" % i, True) for i in range(16)]
        box = self.box(buttons, grid=True)
        serials = {item.serial for item in buttons}
        self.assertEqual(1, self.extend(box))
        self.assertEqual(18, len(box.children))
        self.assertEqual(["2", "9"], box.positional)
        clone = box.children[-1]
        self.assertNotIn(clone.serial, serials)
        self.assertEqual("[Language('live_translator_schinese'), SetVariable('persistent.lang_chosen', True), Return()]",
                         dict(clone.keyword)["action"])
        calls = []
        actions = eval(dict(clone.keyword)["action"], {name: lambda *args, n=name: lambda: calls.append((n,args))
                       for name in ("Language", "SetVariable", "Return")})
        for action in actions: action()
        self.assertEqual([("Language", ("live_translator_schinese",)),
                          ("SetVariable", ("persistent.lang_chosen", True)), ("Return", ())], calls)
        self.assertEqual(0, self.extend(box))

    def test_full_or_dynamic_grid_is_not_resized_or_overfilled(self):
        for dimensions in (["2", "1"], ["2", "rows"], ["True", "9"]):
            with self.subTest(dimensions=dimensions):
                box = self.box([self.button(None), self.button("de")], grid=True)
                box.positional = dimensions
                self.assertEqual(0, self.extend(box))
                self.assertEqual(2, len(box.children))

    def test_side_effects_and_mismatched_completion_are_rejected(self):
        for suffix in ("Function(delete_save)", "Language('fr')", "Jump('start')",
                       "SetVariable('persistent.progress', True)"):
            with self.subTest(suffix=suffix):
                box = self.box([self.button(None, suffix=suffix), self.button("de", suffix=suffix)])
                self.assertEqual(0, self.extend(box))
        box = self.box([self.button(None, True), self.button("de")])
        self.assertEqual(0, self.extend(box))

    def test_absolute_positions_remain_untouched_and_cycles_terminate(self):
        buttons = [self.button(None), self.button("de")]
        for button in buttons: button.keyword.append(("xpos", "100"))
        box = self.box(buttons)
        box.block = box
        self.assertEqual(0, self.extend(box))


if __name__ == "__main__":
    unittest.main()
