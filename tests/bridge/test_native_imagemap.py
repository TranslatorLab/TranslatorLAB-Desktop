"""Void Calling's language-dependent image properties and native hotspot safety."""
import copy
import types
import unittest
from test_native_language_controls import Node, adapter_namespace


class NativeImagemapTests(unittest.TestCase):
    def setUp(self):
        self.ns = adapter_namespace()
        self.ns["asset_languages"] = {"live_translator_schinese": "english", "cn": "english"}
        self.ns["_r"].loader = types.SimpleNamespace(loadable=lambda name: name.endswith(".png"))
        self.slast = types.SimpleNamespace(SLIf=Node, SLNode=Node, NOT_CONST=0)

    def imagemap(self):
        branches = []
        for language, name in (("english", "eng"), (None, "default")):
            block = Node(keyword=[("ground", repr(name + ".png")), ("hover", repr(name + "_hover.png"))], children=[])
            branches.append(Node(entries=[("preferences.language == " + repr(language), block)]))
        self.hotspot = Node(keyword=[("action", "Start()")], children=[])
        return Node(imagemap=True, keyword=[], children=branches + [self.hotspot])

    def properties(self, imagemap, language):
        props = {}
        scope = {"preferences": types.SimpleNamespace(language=language), "_lt_native_languages": types.SimpleNamespace(**self.ns)}
        for child in imagemap.children:
            for cond, block in getattr(child, "entries", []):
                if eval(cond, scope):
                    props.update((key, eval(value)) for key, value in block.keyword)
                    break
        return props

    def test_missing_native_chinese_branch_uses_english_images_only(self):
        node = self.imagemap()
        before = copy.deepcopy([vars(x) for x in node.children])
        self.assertNotIn("ground", self.properties(node, "cn"))
        self.assertEqual(1, self.ns["extend_imagemap_assets"]([node], self.slast))
        # Comparing individual fields avoids synthetic Node identity differences.
        self.assertIs(self.hotspot, node.children[2])
        self.assertEqual("Start()", dict(self.hotspot.keyword)["action"])
        for language, ground in ((None, "default.png"), ("english", "eng.png"), ("cn", "eng.png"),
                                  ("live_translator_schinese", "eng.png")):
            self.assertEqual(ground, self.properties(node, language)["ground"])
        self.assertEqual({}, self.properties(node, "unmanaged_language"))
        self.assertEqual(0, self.ns["extend_imagemap_assets"]([node], self.slast))
        serials = [x.serial for x in node.children]
        self.assertEqual(len(serials), len(set(serials)))

    def test_dynamic_conditions_actions_missing_assets_and_existing_ground_are_untouched(self):
        for case in ("condition", "action", "missing", "ground", "else"):
            with self.subTest(case=case):
                node = self.imagemap()
                cond, block = node.children[0].entries[0]
                if case == "condition": node.children[0].entries[0] = ("call_game_code()", block)
                if case == "action": block.children.append(Node(keyword=[("action", "Return()")]))
                if case == "missing": block.keyword[0] = ("ground", "'absent.webp'")
                if case == "ground": node.keyword = [("ground", "'native.png'")]
                if case == "else": node.children[0].entries[0] = (None, block)
                self.assertEqual(0, self.ns["extend_imagemap_assets"]([node], self.slast))
                self.assertEqual(3, len(node.children))

    def test_game_provided_chinese_image_branch_wins(self):
        node = self.imagemap()
        node.children.append(Node(entries=[("preferences.language == 'cn'", Node(keyword=[("ground", "'cn.png'")], children=[]))]))
        self.ns["extend_imagemap_assets"]([node], self.slast)
        self.assertEqual("cn.png", self.properties(node, "cn")["ground"])


if __name__ == "__main__": unittest.main()
