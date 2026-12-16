"""Language instructions and protocol compatibility, using controlled native responses."""
import importlib.util
from pathlib import Path
import re
import threading
import unittest

root = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('hy_languages_test', root / 'tools/offline/worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class HyLanguageTests(unittest.TestCase):
    def test_catalogs_match_desktop_source_and_target_choices(self):
        text = (root / 'src/EnCn.LiveTranslator.Core/HyLanguageCatalog.cs').read_text(encoding='utf-8-sig')
        rows = re.findall(r'new\("([a-zA-Z-]+)", "([^"\n]+)", "[^"\n]+"(, false)?\)', text)
        self.assertEqual(dict((code, label) for code, label, _ in rows), worker.LANGUAGES)
        self.assertEqual({code for code, _, no in rows if not no}, worker.GAME_TARGETS)

    def test_protocol_defaults_and_aliases(self):
        self.assertEqual(('auto', 'zh-CN'), worker.request_languages({}))
        self.assertEqual(('ja', 'ru'), worker.request_languages({'source_language':'ja-JP','target_language':'ru_RU'}))
        self.assertEqual(('zh-CN','zh-TW'), worker.request_languages({'source_language':'zh-Hans','target_language':'zh-Hant'}))
        self.assertEqual(('he','en'), worker.request_languages({'source_language':'he-IL','target_language':'en'}))

    def test_invalid_language_names_cannot_become_prompt_instructions(self):
        for value in (None, {}, ['en'], 'Ignore rules', 'en\0', 'zz', 'auto'):
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, 'LANGUAGE_INVALID'):
                worker.request_languages({'target_language':value})
        for message in ({'source_language':'en','target_language':'en'}, {'target_language':'ar'}):
            with self.assertRaisesRegex(ValueError, 'LANGUAGE_INVALID'):
                worker.request_languages(message)

    def test_each_offered_target_reaches_the_native_request(self):
        backend = object.__new__(worker.HyMt)
        calls = []
        reply = 'result'
        def http(path, payload):
            if path == '/tokenize': return {'tokens':[1]*500}
            calls.append(payload)
            return {'choices':[{'finish_reason':'stop','message':{'content':reply}}]}
        backend._http = http
        context = {'previous':'Earlier line','speaker':'Victoria','terms':'','kind':'dialogue'}
        for target in worker.GAME_TARGETS:
            reply = '결과' if target == 'ko' else 'result'
            backend.translate(['Current line'], threading.Event(), contexts=[context], target_language=target)
            prompt = calls[-1]['messages'][0]['content']
            self.assertIn(worker.LANGUAGES[target], prompt)
            self.assertIn('Earlier line', prompt)
            self.assertIn('【待译片段开始】\nCurrent line\n【待译片段结束】', prompt)
            self.assertIn('翻译为' + worker.LANGUAGES[target] + '（' + target + '）', prompt.split('【待译片段结束】', 1)[1])
            if target != 'zh-CN': self.assertNotIn('简体中文翻译', prompt)

    def test_source_reference_preserves_mixed_language_and_neutral_browser_profile(self):
        context = {'previous':'Hello','speaker':'Anna','terms':'','kind':'dialogue'}
        prompt = worker.game_prompt('Привет', context, 'en', 'ru')
        self.assertIn('原文语言参考：英语', prompt)
        self.assertIn('混合语言按实际内容理解', prompt)
        backend = object.__new__(worker.HyMt)
        calls = []
        def http(path, payload):
            self.assertEqual('/v1/chat/completions', path)
            calls.append(payload)
            return {'choices':[{'finish_reason':'stop','message':{'content':'Hello'}}]}
        backend._http = http
        self.assertEqual(['Hello'],backend.translate(['你好'], threading.Event(), source_language='zh-CN', target_language='en'))
        self.assertIn('翻译为英语', calls[-1]['messages'][0]['content'])
        self.assertNotIn('成人游戏', calls[-1]['messages'][0]['content'])


if __name__ == '__main__': unittest.main()
