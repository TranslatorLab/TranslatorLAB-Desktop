"""Stable native-source identity is independent of cancellation generations."""
import unittest

import test_native_language as native_tests


class NativeLanguageCacheScopeTests(unittest.TestCase):
    def make(self):
        bridge, preferences = native_tests.NativeLanguageSelectionTests().make_bridge()
        bridge.source_language = "auto"
        preferences.language = "english"
        bridge._report_native_language_state()
        return bridge, preferences

    def test_same_gift_in_english_and_german_has_distinct_cache_and_switch_back_reuses(self):
        for kind in ("dialogue", "menu", "ui", "script", "name"):
            with self.subTest(kind=kind):
                bridge, preferences = self.make()
                bridge._store_cached(kind, "Gift", "礼物", "same-scene")
                english_key = bridge._cache_key(kind, "Gift", "same-scene")
                english_context = english_key.split("\x1e")[3]
                self.assertEqual("礼物", bridge._cached(kind, "Gift", "same-scene"))
                if kind == "ui":
                    self.assertEqual("礼物", bridge._cached_ui("Gift"))
                preferences.language = "german"
                self.assertIsNone(bridge._cached(kind, "Gift", "same-scene"))
                self.assertIsNone(bridge._cached(kind, "Gift", english_context))
                if kind == "ui":
                    self.assertIsNone(bridge._cached_ui("Gift"))
                bridge._store_cached(kind, "Gift", "毒药", "same-scene")
                german_key = bridge._cache_key(kind, "Gift", "same-scene")
                self.assertNotEqual(english_key, german_key)
                self.assertEqual("毒药", bridge._cached(kind, "Gift", "same-scene"))
                preferences.language = "english"
                self.assertEqual("礼物", bridge._cached(kind, "Gift", "same-scene"))
                self.assertEqual(english_key, bridge._cache_key(kind, "Gift", "same-scene"))
                self.assertEqual(("auto", "zh-CN"), (bridge.source_language, bridge.target_language))

    def test_names_are_global_within_native_layer_but_not_across_native_languages(self):
        bridge, preferences = self.make()
        bridge._store_cached("name", "Gift", "礼物", "scene-one")
        self.assertEqual(bridge._cache_key("name", "Gift", "scene-one"),
                         bridge._cache_key("name", "Gift", "scene-two"))
        preferences.language = "german"
        self.assertIsNone(bridge._cached("name", "Gift", "scene-two"))

    def test_unscoped_legacy_model_cache_is_not_assumed_to_belong_to_selected_layer(self):
        bridge, preferences = self.make()
        bridge.cache.update({"auto\x1ezh-CN\x1emenu\x1eGift": "旧英语礼物",
                             "auto\x1ezh-CN\x1eui\x1eGift": "旧英语礼物"})
        preferences.language = "german"
        self.assertIsNone(bridge._cached("menu", "Gift", "same-scene"))
        self.assertIsNone(bridge._cached_ui("Gift"))
        self.assertEqual(2, len(bridge.cache))

    def test_ui_numeric_templates_and_literal_aliases_are_rebuilt_for_current_layer(self):
        bridge, preferences = self.make()
        bridge._store_cached("ui", "Gold: {0}", "金币：{0}")
        bridge._store_cached("ui", '"Gift"', '"礼物"')
        self.assertEqual("金币：7", bridge._cached_ui("Gold: 7"))
        self.assertEqual("礼物", bridge._cached_ui("Gift"))
        preferences.language = "german"
        self.assertIsNone(bridge._cached_ui("Gold: 7"))
        self.assertIsNone(bridge._cached_ui("Gift"))
        preferences.language = "english"
        self.assertEqual("金币：7", bridge._cached_ui("Gold: 7"))
        self.assertEqual("礼物", bridge._cached_ui("Gift"))

    def test_trusted_shared_ui_keeps_existing_scope_and_cannot_be_learned_from_model(self):
        bridge, preferences = self.make()
        key = bridge._cache_key("shared_ui", "continue")
        self.assertEqual("auto\x1ezh-CN\x1eshared_ui\x1econtinue", key)
        bridge.shared_ui_cache[key] = "继续"
        bridge._store_cached("shared_ui", "gift", "礼物")
        bridge.cache["auto\x1ezh-CN\x1eshared_ui\x1egift"] = "污染"
        for language in ("english", "german"):
            preferences.language = language
            self.assertIsNone(bridge._cached_ui("Continue"))
            self.assertEqual("继续", bridge._cached_ui("Continue", True))
            self.assertIsNone(bridge._cached_ui("Gift"))
        self.assertNotIn(bridge._cache_key("shared_ui", "gift"), bridge.shared_ui_cache)

    def test_wire_context_uses_same_scope_as_cache_and_preserves_scene_locator(self):
        bridge, preferences = self.make()
        bridge.directory_mode = False
        expected = bridge._native_context("renpy:game/story.rpy:42#menu:0")
        while not bridge.outbound.empty():
            bridge.outbound.get_nowait()
        bridge._report_capture("menu", "Gift", "renpy:game/story.rpy:42#menu:0", node_id="game/story.rpy:42#menu:0")
        bridge._request("menu", "Gift", "renpy:game/story.rpy:42#menu:0")
        for unused in range(2):
            message = bridge.outbound.get_nowait()
            self.assertEqual(expected, message["context"])
            self.assertEqual(("english", "renpy:game/story.rpy:42#menu:0"),
                             bridge._decode_native_context(message["context"]))
        self.assertEqual(expected, bridge._cache_key("menu", "Gift", "renpy:game/story.rpy:42#menu:0").split("\x1e")[3])
        preferences.language = "german"
        self.assertNotEqual(expected, bridge._native_context("renpy:game/story.rpy:42#menu:0"))

    def test_default_language_and_other_process_same_layer_have_stable_scope(self):
        first, preferences = self.make()
        second, other_preferences = self.make()
        self.assertNotEqual(first.language_session_id, second.language_session_id)
        self.assertEqual(first._native_context("scene"), second._native_context("scene"))
        preferences.language = other_preferences.language = None
        scope = first._native_context("scene")
        self.assertEqual(("", "scene"), first._decode_native_context(scope))
        self.assertEqual(scope, second._native_context("scene"))


if __name__ == "__main__":
    unittest.main()
