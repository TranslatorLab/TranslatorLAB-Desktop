"""Production Ren'Py bridge language eligibility without a game or display window."""
import unittest
import test_native_language


class LanguagePairCaptureTests(unittest.TestCase):
    def bridge(self, source, target):
        bridge, _ = test_native_language.NativeLanguageSelectionTests().make_bridge()
        bridge.source_language = source
        bridge.target_language = target
        return bridge

    def test_chinese_source_can_be_captured_for_english_and_chinese_script_conversion(self):
        for target in ('en', 'zh-TW'):
            bridge = self.bridge('zh-CN', target)
            self.assertTrue(bridge._eligible_ui_text('你好吗？'))
        self.assertFalse(self.bridge('en', 'en')._eligible_ui_text('Hello'))

    def test_chinese_dialogue_is_not_bypassed_for_an_explicit_chinese_source(self):
        for target in ('en', 'zh-TW'):
            bridge = self.bridge('zh-CN', target)
            bridge._current_ast_node = lambda: None
            bridge._visible_dialogue_entry = lambda *args: {'text':'这里有车。','context':'story:1'}
            bridge._speaker_display = lambda who: ''
            bridge._cached = lambda *args: None
            _, metadata, cached = bridge._dialogue_plan(None, '这里有车。')
            self.assertIsNone(cached)
            self.assertEqual('这里有车。',metadata['text'])

    def test_native_chinese_still_stays_native_for_english_to_chinese(self):
        bridge = self.bridge('en','zh-CN')
        bridge._current_ast_node = lambda: None
        bridge._visible_dialogue_entry = lambda *args: {'text':'已有中文','context':'story:1'}
        bridge._speaker_display = lambda who: ''
        bridge._cached = lambda *args: 'old cache'
        self.assertEqual('已有中文',bridge._dialogue_plan(None,'已有中文')[2])

    def test_auto_native_japanese_han_is_captured_instead_of_treated_as_target_chinese(self):
        bridge, preferences = test_native_language.NativeLanguageSelectionTests().make_bridge()
        bridge.source_language = 'auto'
        preferences.language = 'japanese'
        bridge._current_ast_node = lambda: None
        bridge._cached = lambda *args: None
        self.assertTrue(bridge._eligible_ui_text('設定'))
        self.assertIsNone(bridge._dialogue_plan(None, '設定')[2])
        self.assertEqual('japanese', preferences.language)

    def test_auto_reliable_chinese_variant_converts_only_when_target_differs(self):
        for native, target, text, matches in (
                ('tchinese', 'zh-CN', '顯示設定', False),
                ('schinese', 'zh-TW', '显示设置', False),
                ('tchinese', 'zh-TW', '顯示設定', True),
                ('schinese', 'zh-CN', '显示设置', True)):
            with self.subTest(native=native, target=target):
                bridge, preferences = test_native_language.NativeLanguageSelectionTests().make_bridge()
                bridge.source_language = 'auto'
                bridge.target_language = target
                preferences.language = native
                bridge._current_ast_node = lambda: None
                bridge._cached = lambda *args: None
                self.assertEqual(matches, bridge._dialogue_plan(None, text)[2] == text)
                self.assertEqual(not matches, bridge._eligible_ui_text(text))
                self.assertEqual(('auto', target), (bridge.source_language, bridge.target_language))

    def test_unknown_han_is_not_assigned_an_invented_japanese_layer(self):
        bridge, preferences = test_native_language.NativeLanguageSelectionTests().make_bridge()
        bridge.source_language = 'auto'
        preferences.language = None
        bridge._current_ast_node = lambda: None
        bridge._cached = lambda *args: None
        self.assertEqual('設定', bridge._dialogue_plan(None, '設定')[2])
        self.assertIsNone(preferences.language)

    def test_managed_pair_layer_uses_destination_before_source_suffix(self):
        for native, text, target, matches in (
                ('live_translator_japanese_from_auto', '無料', 'zh-CN', False),
                ('live_translator_japanese', '無料', 'zh-CN', False),
                ('live_translator_tchinese_from_auto', '這個設置', 'zh-CN', False),
                ('live_translator_tchinese_from_russian', '這個設置', 'zh-CN', False),
                ('live_translator_tchinese', '這個設置', 'zh-CN', False),
                ('live_translator_schinese_from_auto', '这个设置', 'zh-CN', True),
                ('live_translator_tchinese_from_auto', '這個設置', 'zh-TW', True),
                ('live_translator_schinese_from_auto', '这个设置', 'zh-TW', False)):
            with self.subTest(native=native, target=target):
                bridge, preferences = test_native_language.NativeLanguageSelectionTests().make_bridge()
                bridge.source_language = 'auto'
                bridge.target_language = target
                preferences.language = native
                bridge._current_ast_node = lambda: None
                bridge._cached = lambda *args: None
                self.assertEqual(matches, bridge._dialogue_plan(None, text)[2] == text)
                self.assertEqual(not matches, bridge._eligible_ui_text(text))
                self.assertEqual(native, preferences.language)

    def test_known_aliases_normalize_without_guessing_unknown_managed_suffixes(self):
        bridge = self.bridge('auto', 'zh-CN')
        for alias in ('ja', 'ja-JP', 'ja_jp', 'japanese', 'JP', 'jpn'):
            self.assertEqual('ja', bridge._native_language_hint(alias))
        for alias in ('tchinese', 'zh_tw', 'zh-TW', 'traditional_chinese', 'zh_hk', 'zh-Hant'):
            self.assertEqual('zh-TW', bridge._native_language_hint(alias))
        for alias in ('schinese', 'zh_cn', 'zh-CN', 'simplified_chinese', 'zh_hans'):
            self.assertEqual('zh-CN', bridge._native_language_hint(alias))
        for invalid in ('live_translator_unknown_from_japanese',
                        'live_translator_japanese_from_', 'live_translator_japanese_from_auto/path',
                        'live_translator_japanese_from_auto\n', 'live_translator_japanese_from_../auto'):
            self.assertEqual('', bridge._native_language_hint(invalid))


if __name__ == '__main__': unittest.main()
