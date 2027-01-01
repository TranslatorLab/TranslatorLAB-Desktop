"""Exercise the exported helper with native screen and translation doubles."""
import ast
import builtins
import sys
import textwrap
import unittest
from types import SimpleNamespace as Obj
from unittest.mock import patch

from test_native_font_resolver import ROOT


def production():
    content = (ROOT / "src/TranslatorLab.Core/RenPyStandaloneInterpolation.cs").read_text(encoding="utf8")
    return textwrap.dedent(content.split("init 915 python in _lt_native_languages:\n", 1)[1].split('"""', 1)[0])


class StandaloneInterpolationTests(unittest.TestCase):
    expression = 'renpy.substitute("{color=af0}{size=%d}[line_1]{/size}{/color}" % font_size)'

    def setUp(self):
        self.text = object()
        self.slot = Obj(displayable=self.text, positional=[self.expression])
        self.other = Obj(displayable=object(), positional=[self.expression])
        self.root = Obj(name="hud", variant=None, location=("_fixture.rpy", 5), prepared=True,
                        children=[self.slot, self.other], const_ast=object(), not_const_ast=object())
        self.cache_key = ("hud", None, self.root.location)
        self.cache = Obj(const_analyzed={self.cache_key: True, "unrelated": True},
                         not_const_analyzed={self.cache_key: True})
        self.r = Obj(display=Obj(screen=Obj(screens={0: Obj(ast=self.root)})),
                     text=Obj(text=Obj(Text=self.text)))
        self.store = Obj(line_1="Please wait [seconds]")
        self.ns = dict(_b=builtins, _r=self.r, _ast=ast, _s=self.store, text_types=(str,),
                       managed_languages={"sample"}, walk_nodes=lambda root: root.children)
        with patch.dict(sys.modules, {"renpy.sl2": Obj(slast=Obj(scache=self.cache))}):
            exec(compile(production(), "standalone-interpolation", "exec"), self.ns)

    def test_only_matching_text_invalidates_its_own_cached_ast(self):
        self.assertIn("_tl_screen_value", self.slot.positional[0])
        self.assertFalse(self.root.prepared)
        self.assertIsNone(self.root.const_ast)
        self.assertIsNone(self.root.not_const_ast)
        self.assertEqual([self.expression], self.other.positional)
        self.assertEqual({"unrelated": True}, self.cache.const_analyzed)
        self.assertEqual({}, self.cache.not_const_analyzed)
        self.assertIsNone(self.ns["_tl_screen_expr"](self.slot.positional[0]))

    def test_translation_is_scoped_to_native_slots_and_keeps_nested_tokens(self):
        render = self.ns["_tl_screen_value"]
        def substitute(text, scope=None):
            raw = scope["line_1"] if scope else self.store.line_1
            return text.replace("[line_1!t]", "请稍候 [seconds]").replace("[line_1]", raw)
        template = "{size=-5}[line_1]{/size}"
        self.assertEqual("{size=-5}请稍候 [seconds]{/size}", render(substitute, template, "line_1", "sample"))
        self.ns["_tl_screen_choices"]["sample"] = {self.store.line_1: "还需 [seconds] 秒"}
        self.assertEqual("{size=-5}还需 [seconds] 秒{/size}", render(substitute, template, "line_1", "sample"))
        for language in (None, "english", "unrelated"):
            self.assertEqual("{size=-5}Please wait [seconds]{/size}", render(substitute, template, "line_1", language))
        self.assertEqual("Please wait [seconds]", self.store.line_1)

    def test_only_accept_wrapped_simple_names_and_literal_sizes(self):
        transform = self.ns["_tl_screen_expr"]
        for template in ("{b}[label]{/b}", "{size=-4}{i}[history_3]{/i}{/size}"):
            self.assertIn("_tl_screen_value", transform("renpy.substitute(%r)" % template))
        for template in ("[who]", "{b}Prefix [x]{/b}", "{b}[a][b]{/b}", "{b}[obj.name]{/b}",
                         "{b}[fn()]{/b}", "{b}[arr[0]]{/b}", "{b}[x!q]{/b}", "{b}[x!t]{/b}",
                         "{b}[[x]]{/b}", "{i}[x]{/b}", "{a=jump:other}[x]{/a}", "{size=%d}[x]{/size}"):
            self.assertIsNone(transform("renpy.substitute(%r)" % template), template)
        for expression in (self.expression.replace("renpy.", "other."),
                           self.expression.replace("font_size","side_effect()"),
                           self.expression.replace("font_size","font_size, translate=False"),
                           self.expression.replace("%d","%s"), self.expression + " or fn()",
                           "renpy.substitute(variable)", "renpy.substitute(", None):
            self.assertIsNone(transform(expression), expression)

    def test_untouched_values_and_other_screen_content(self):
        self.store.line_1 = 42
        self.assertEqual("{i}[line_1]{/i}",self.ns["_tl_screen_value"](
            str, "{i}[line_1]{/i}", "line_1", "sample"))
