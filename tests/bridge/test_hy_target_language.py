"""Conservative script checks and one bounded retry; no model or process is loaded."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location('hy_target_language_test',
    Path(__file__).resolve().parents[2] / 'tools/offline/worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class HyTargetLanguageTests(unittest.TestCase):
    def test_latin_targets_reject_only_pure_east_asian_script(self):
        for target in worker.LATIN_TARGETS:
            for text in ('谢谢', 'ありがとう', '감사합니다'):
                with self.subTest(target=target, text=text):
                    self.assertTrue(worker.target_script_mismatch('Thanks', text, target))
            self.assertFalse(worker.target_script_mismatch('Hello', 'éèîó çğ', target))
            self.assertFalse(worker.target_script_mismatch('Hello', 'A 中文 name', target))

    def test_complete_chinese_sentences_cannot_fill_cyrillic_targets(self):
        for target in ('ru', 'uk'):
            self.assertTrue(worker.target_script_mismatch('Full source', '这是完整中文句子。', target))
            self.assertTrue(worker.target_script_mismatch('Full source', 'Anna，这是完整中文句子。', target))
            self.assertFalse(worker.target_script_mismatch('Name', 'Anna', target))
            self.assertFalse(worker.target_script_mismatch('Word', 'Привет', target))

    def test_korean_guard_is_limited_to_obvious_complete_wrong_script(self):
        self.assertTrue(worker.target_script_mismatch('Source', 'This is a sentence.', 'ko'))
        self.assertTrue(worker.target_script_mismatch('Source', '这是一句完整中文。', 'ko'))
        self.assertFalse(worker.target_script_mismatch('Name', 'Anna', 'ko'))
        self.assertFalse(worker.target_script_mismatch('Source', '한국어 문장입니다', 'ko'))

    def test_japanese_han_names_numbers_and_symbols_are_preserved(self):
        for text in ('無料', '名前', '東京都', '這是一句中文句子'):
            self.assertFalse(worker.target_script_mismatch('Source', text, 'ja'))
        for target in worker.GAME_TARGETS:
            self.assertFalse(worker.target_script_mismatch('123', '123 / + $10', target))
            self.assertFalse(worker.target_script_mismatch('Anna', '安娜', target, kind='name'))
            self.assertFalse(worker.target_script_mismatch('小林', '小林', target, kind='name'))

    def test_worker_script_guard_matches_native_conservative_contract(self):
        cases = [('Спасибо', 'en'), ('한국어', 'zh-CN'), ('Русский', 'ja'), ('名前', 'ru'), ('Anna名字', 'uk'), ('Спасибо', 'ko')]
        for translated, target in cases:
            self.assertTrue(worker.target_script_mismatch('source', translated, target))
        for target in worker.GAME_TARGETS:
            self.assertFalse(worker.target_script_mismatch('HP', 'HP', target))
        self.assertFalse(worker.target_script_mismatch('source', '中文', 'ja'))

    def test_joined_and_spaced_korean_conjunction_in_chinese_ui(self):
        for kind in ('ui', 'menu'):
            for target in ('zh-CN', 'zh-TW'):
                for label in ('风景 및여행지 사진', '风景및 여행지 사진', '风景및여행지 사진'):
                    self.assertTrue(worker.target_script_mismatch(
                        'Maps AND photos [V1]', label + ' [V1]', target, kind))
                for source, label in (
                        ('Maps or photos', '风景 및여행지 사진'),
                        ('Maps [and] photos', '风景 및여행지 사진'),
                        ('Maps and 사진', '风景 및여행지 사진'),
                        ('Maps and photos', '风景「및여행지 사진」'),
                        ('Maps and photos', '风景 김및여행지 사진'),
                        ('Maps and photos', '风景 및민 수'),
                        ('Maps and photos', '风景 {font=및여행지 사진.ttf}')):
                    self.assertFalse(worker.target_script_mismatch(source, label, target, kind))
        self.assertFalse(worker.target_script_mismatch('Maps and photos', '风景 및여행지 사진', 'zh-CN', 'name'))

    def test_mixed_ui_retries_before_callback(self):
        backend = object.__new__(worker.HyMt)
        replies = iter(['地图及风景 및여행지 사진', '地图和照片'])
        delivered = []
        def http(path, payload):
            if path == '/tokenize':
                return {'tokens': [1]}
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': next(replies)}}]}
        backend._http = http
        values = backend.translate(['Maps and photos'], threading.Event(), lambda *v: delivered.append(v),
            contexts=[dict(kind='ui', previous='', speaker='', terms='')], target_language='zh-CN')
        self.assertEqual(['地图和照片'], values)
        self.assertEqual([(0, '地图和照片')], delivered)

    def test_wrong_game_output_retries_only_current_fragment_and_publishes_valid_result(self):
        backend = object.__new__(worker.HyMt)
        calls, delivered = [], []
        replies = iter(['这是错误语种的句子。', 'This is the current fragment.'])
        def http(path, payload):
            calls.append((path, payload))
            if path == '/tokenize': return {'tokens': [1] * 800}
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': next(replies)}}]}
        backend._http = http
        context = {'previous': 'Reference from another scene', 'speaker': 'Anna', 'terms': '', 'kind': 'dialogue'}
        current = 'This is the current fragment.'
        result = backend.translate([current], threading.Event(), lambda *item: delivered.append(item),
            contexts=[context], source_language='auto', target_language='en')
        self.assertEqual([current], result)
        self.assertEqual([(0, current)], delivered)
        prompts = [payload['messages'][0]['content'] for path, payload in calls if path == '/v1/chat/completions']
        self.assertEqual(2, len(prompts))
        self.assertIn('Reference from another scene', prompts[0])
        self.assertNotIn('Reference from another scene', prompts[1])
        self.assertNotIn('Anna', prompts[1])
        self.assertTrue(prompts[1].endswith(current))
        self.assertIn('英语（en）', prompts[1])

    def test_two_wrong_outputs_fail_without_publication_and_keep_terminal_error_kind(self):
        backend = object.__new__(worker.HyMt)
        generation, delivered = [], []
        def http(path, payload):
            if path == '/tokenize': return {'tokens': [1] * 800}
            generation.append(payload)
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': '谢谢你一直支持我。'}}]}
        backend._http = http
        with self.assertRaisesRegex(ValueError, '^TARGET_LANGUAGE$'):
            backend.translate(['Thanks for your support'], threading.Event(), lambda *item: delivered.append(item), target_language='tl')
        self.assertEqual(2, len(generation))
        self.assertEqual([], delivered)
        self.assertEqual('TARGET_LANGUAGE', worker.worker_error_code(ValueError('TARGET_LANGUAGE')))
        self.assertEqual('INFERENCE_FAILED', worker.worker_error_code(RuntimeError('private native details')))

    def test_retry_cannot_exceed_1408_input_tokens_or_truncate_source(self):
        backend = object.__new__(worker.HyMt)
        calls = []
        def http(path, payload):
            calls.append((path, payload))
            if path == '/tokenize': return {'tokens': [1] * 1409}
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': '这是完整的中文句子。'}}]}
        backend._http = http
        source = 'Keep the entire current source intact.'
        with self.assertRaisesRegex(ValueError, '^INPUT_LIMIT$'):
            backend.translate([source], threading.Event(), target_language='en')
        self.assertEqual(1, sum(path == '/v1/chat/completions' for path, _ in calls))
        self.assertTrue(calls[-1][1]['content'].endswith(source))

    def test_cancellation_after_wrong_output_suppresses_retry_and_publication(self):
        backend = object.__new__(worker.HyMt)
        cancel, calls, delivered = threading.Event(), [], []
        def http(path, payload):
            calls.append(path); cancel.set()
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': '这是完整的中文句子。'}}]}
        backend._http = http
        self.assertIsNone(backend.translate(['Current source'], cancel, lambda *item: delivered.append(item), target_language='en'))
        self.assertEqual(['/v1/chat/completions'], calls)
        self.assertEqual([], delivered)


if __name__ == '__main__': unittest.main()
