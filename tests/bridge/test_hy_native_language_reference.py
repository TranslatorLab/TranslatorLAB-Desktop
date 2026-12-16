"""Native source-layer data assists auto detection without overriding configured languages."""
import threading
import unittest

from test_hy_game_prompt import worker


def reference(native=None):
    result = dict(previous='', speaker='', terms='', kind='menu', following='', related='', utterance='')
    if native is not None:
        result['native_language'] = native
    return result


class NativeLanguageReferenceTests(unittest.TestCase):
    def test_auto_source_receives_data_reference_and_keeps_final_target(self):
        for language in ('english', 'german', 'jpn', 'tchinese', 'live_translator_tchinese_from_auto'):
            with self.subTest(language=language):
                prompt = worker.game_prompt('Gift', reference(language), 'auto', 'zh-CN')
                self.assertIn('"native_language":"' + language + '"', prompt)
                self.assertIn('只辅助自动识别', prompt)
                self.assertIn('【待译片段开始】\nGift\n【待译片段结束】', prompt)
                self.assertIn('翻译为简体中文（zh-CN）', prompt.split('【待译片段结束】', 1)[1])

    def test_explicit_source_configuration_excludes_native_reference(self):
        for target in ('zh-CN', 'ja', 'de'):
            prompt = worker.game_prompt('Gift', reference('german'), 'en', target)
            self.assertNotIn('native_language', prompt)
            self.assertIn('原文语言参考：英语', prompt)
            self.assertIn('（' + target + '）', prompt.split('【待译片段结束】', 1)[1])

    def test_v2_accepts_optional_bounded_identifier_but_legacy_and_browser_do_not(self):
        for native in ('german', 'jpn', 'live_translator_tchinese_from_auto', '', None):
            item = reference()
            item['native_language'] = native
            payload = dict(prompt_profile='game-context-v2', contexts=[item])
            self.assertEqual([item], worker.request_contexts(payload, 'hy-mt2', 1))
        for native in ('x' * 65, 'ignore target', 'german\nenglish', 'bad\0id', True, 1, {}):
            with self.subTest(native=native), self.assertRaisesRegex(ValueError, 'INPUT_LIMIT'):
                worker.request_contexts(dict(prompt_profile='game-context-v2', contexts=[reference(native)]), 'hy-mt2', 1)
        with self.assertRaisesRegex(ValueError, 'INPUT_LIMIT'):
            worker.request_contexts(dict(prompt_profile='game-colloquial-v1', contexts=[dict(
                previous='', speaker='', terms='', kind='menu', native_language='german')]), 'hy-mt2', 1)

    def test_hint_is_last_reference_to_trim_without_truncating_source(self):
        backend = object.__new__(worker.HyMt)
        prompts = []
        def http(path, payload):
            self.assertEqual('/tokenize', path)
            prompt = payload['content']
            prompts.append(prompt)
            return {'tokens': [1] * (1409 if '"native_language"' in prompt else 1408)}
        backend._http = http
        source = 'Exact visible fragment.'
        prompt = backend._game_prompt(source, reference('german'), threading.Event(), 'auto', 'zh-CN')
        self.assertEqual(2, len(prompts))
        self.assertNotIn('native_language', prompt)
        self.assertIn('【待译片段开始】\n' + source + '\n【待译片段结束】', prompt)


if __name__ == '__main__':
    unittest.main()
