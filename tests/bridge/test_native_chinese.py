import os
import types
import unittest
from unittest import mock
from test_route_prediction import RoutePredictionTests


class NativeChineseTests(unittest.TestCase):
    def fixture(self):
        helper = RoutePredictionTests()
        bridge, _ = helper.make_bridge()
        translator = types.SimpleNamespace(language_translates={}, strings={})
        bridge._configure_native_chinese.__globals__["renpy"].game.script.translator = translator
        return helper, bridge, translator

    def test_do_not_activate_a_rejected_chinese_variant(self):
        helper,bridge,translator = self.fixture()
        translator.language_translates["a","chinese"] = helper.node("Translate",language="chinese",
            filename="game/tl/chinese/test.rpy",block=[helper.node("Say","這是已有的遊戲語言。")])
        bridge.planned_target = ""
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertNotIn("RENPY_LANGUAGE",os.environ)

    def test_generated_language_is_not_evidence_of_bundled_chinese(self):
        helper, bridge, translator = self.fixture()
        translator.language_translates["a", "schinese"] = helper.node("Translate", language="schinese",
            filename="game/tl/schinese/live_translator/strings.rpy", block=[helper.node("Say", "这是一句中文。")])
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertNotIn("RENPY_LANGUAGE", os.environ)

    def test_partial_bundled_chinese_selects_native_language_without_claiming_full_coverage(self):
        helper, bridge, translator = self.fixture()
        translator.language_translates["a", "schinese"] = helper.node("Translate", language="schinese",
            filename="game/tl/schinese/story.rpy", block=[helper.node("Say", "这是一句游戏原生中文。")])
        bridge.source_renpy_language = "english"
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertEqual("schinese", os.environ["RENPY_LANGUAGE"])
            self.assertEqual("schinese", bridge.native_language)
            self.assertEqual("english", bridge.source_renpy_language)
        self.assertFalse(bridge._already_chinese("This part still requires translation."))

    def test_verified_bundled_chinese_enables_font_support_without_becoming_managed(self):
        helper, bridge, translator = self.fixture()
        native = types.SimpleNamespace(font_languages=set(), asset_languages={},
                                       managed_languages={'live_translator_schinese'})
        engine = bridge._configure_native_chinese.__globals__['renpy']
        engine.store = types.SimpleNamespace(_lt_native_languages=native)
        translator.language_translates['choice', 'cn'] = helper.node('Translate', language='cn',
            filename='game/tl/cn/prol.rpy', block=[helper.node('Say', '干扰')])
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
        self.assertEqual({'cn'}, native.font_languages)
        self.assertEqual({'live_translator_schinese'}, native.managed_languages)
        self.assertEqual('cn', bridge.native_language)

    def test_untranslated_template_does_not_enable_native_font_support(self):
        helper, bridge, translator = self.fixture()
        native = types.SimpleNamespace(font_languages=set(), asset_languages={})
        engine = bridge._configure_native_chinese.__globals__['renpy']
        engine.store = types.SimpleNamespace(_lt_native_languages=native)
        translator.language_translates['empty', 'cn'] = helper.node('Translate', language='cn',
            filename='game/tl/cn/prol.rpy', block=[helper.node('Say', '')])
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
        self.assertFalse(native.font_languages)

    def test_whole_empty_templates_borrow_english_and_preserve_native_chinese_and_links(self):
        helper, bridge, translator = self.fixture()
        for index in range(10):
            for language, text in (("cn", ""), ("english", "Line %d" % index)):
                node = helper.node("Say", text, who="hero")
                node.next = object()
                translator.language_translates[str(index), language] = helper.node("Translate", language=language,
                    filename="game/tl/%s/empty.rpy" % language, block=[node])
        translator.language_translates["native", "cn"] = helper.node("Translate", language="cn",
            filename="game/tl/cn/done.rpy", block=[helper.node("Say", "保留原生中文。")])
        original_nodes = [translator.language_translates[str(i), "cn"].block[0] for i in range(10)]
        links = [node.next for node in original_nodes]
        translator.strings["cn"] = types.SimpleNamespace(translations={"key%d" % i: "" for i in range(10)},
            translation_loc={"key%d" % i: ("game/tl/cn/screens.rpy", i) for i in range(10)})
        translator.strings["english"] = types.SimpleNamespace(translations={"key%d" % i: "Option %d" % i for i in range(10)})
        self.assertEqual(20, bridge._fill_empty_native_templates(translator, "cn", "english"))
        self.assertEqual(["Line %d" % i for i in range(10)], [node.what for node in original_nodes])
        self.assertEqual(links, [node.next for node in original_nodes])
        self.assertEqual("保留原生中文。", translator.language_translates["native", "cn"].block[0].what)
        self.assertEqual(0, bridge._fill_empty_native_templates(translator, "cn", "english"))

    def test_intentional_blank_in_translated_or_small_file_is_preserved(self):
        _, bridge, translator = self.fixture()
        values = {"x%d" % i: "" for i in range(12)}
        values["x0"] = "保留译文"
        translator.strings["cn"] = types.SimpleNamespace(translations=values,
            translation_loc={key: ("game/tl/cn/done.rpy" if i < 10 else "game/tl/cn/short.rpy", i)
                             for i, key in enumerate(values)})
        translator.strings["english"] = types.SimpleNamespace(translations={key: "Visible" for key in values})
        self.assertEqual(0, bridge._fill_empty_native_templates(translator, "cn", "english"))
        self.assertEqual("", values["x1"])

    def test_common_engine_ui_is_not_misidentified_as_game_translation(self):
        _, bridge, translator = self.fixture()
        translator.strings["schinese"] = types.SimpleNamespace(translations={"Start": "开始"},
            translation_loc={"Start": ("renpy/common/00gui.rpy", 1)})
        with mock.patch.dict(os.environ, {}, clear=True):
            bridge._configure_native_chinese()
            self.assertNotIn("RENPY_LANGUAGE", os.environ)

    def test_native_display_wins_over_old_machine_cache(self):
        helper, bridge, _ = self.fixture()
        bridge._current_ast_node = lambda: helper.node("Say", "Original source")
        bridge._cached = lambda *args: "旧缓存"
        _, metadata, cached = bridge._dialogue_plan(None, "游戏自带的中文译文。")
        self.assertEqual("游戏自带的中文译文。", cached)
        self.assertEqual(cached, metadata["text"])
        self.assertFalse(bridge._already_chinese("明日、学校へ行きます。"))
        self.assertFalse(bridge._already_chinese("李 Please translate the entire remaining English sentence."))

    def test_real_game_aliases_keep_case_and_native_menu_strings(self):
        for language in ("Chinese", "SimplifiedChinese", "simpch", "chinacl"):
            with self.subTest(language=language):
                helper, bridge, translator = self.fixture()
                translator.language_translates["a", language] = helper.node("Translate", language=language,
                    filename="game/tl/" + language + "/story.rpy", block=[helper.node("Say", "这是游戏原生中文。")])
                with mock.patch.dict(os.environ, {}, clear=True):
                    bridge._configure_native_chinese()
                    self.assertEqual(language, os.environ["RENPY_LANGUAGE"])
                engine = bridge._configure_native_chinese.__globals__["renpy"]
                engine.game.preferences.language = language
                engine.translation = types.SimpleNamespace(translate_string=lambda text, language: "原生选择项")
                self.assertEqual("原生选择项", bridge._source_layer_menu_text("Choose this"))


if __name__ == "__main__":
    unittest.main()
