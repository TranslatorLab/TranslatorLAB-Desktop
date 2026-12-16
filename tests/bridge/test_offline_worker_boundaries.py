"""Prompt-artifact rejection at the real worker delivery boundary; no model."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location('worker_boundary_test',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class WorkerBoundaryTests(unittest.TestCase):
    def run_outputs(self, source, outputs, contexts=None):
        backend = object.__new__(worker.HyMt)
        prompts, delivered = [], []
        replies = iter(outputs)
        backend._game_prompt = lambda text, context, *rest: worker.game_prompt(text, context)

        def http(path, payload):
            if path == '/tokenize':
                return {'tokens': [1, 2]}
            prompts.append(payload['messages'][0]['content'])
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': next(replies)}}]}

        backend._http = http
        result = backend.translate([source], threading.Event(),
            lambda *item: delivered.append(item), contexts=contexts)
        return result, delivered, prompts

    def test_actual_menu_artifact_retries_without_delimiter_then_publishes_only_clean_result(self):
        result, delivered, prompts = self.run_outputs('🔍 View Pending Scenes (Quest-based)',
            ['🔍 查看待看场景（基于任务）\n【待译片段结束】', '🔍 查看待触发场景（按任务）'],
            contexts=[{'kind': 'menu'}])
        self.assertEqual(['🔍 查看待触发场景（按任务）'], result)
        self.assertEqual([(0, result[0])], delivered)
        self.assertEqual(2, len(prompts))
        self.assertIn('【待译片段结束】', prompts[0])
        self.assertNotIn('【待译片段', prompts[1])

    def test_repeated_artifact_never_publishes(self):
        delivered = []
        backend = object.__new__(worker.HyMt)
        backend._game_prompt = lambda text, *rest: text
        backend._http = lambda path, payload: ({'tokens': [1]} if path == '/tokenize' else
            {'choices': [{'finish_reason': 'stop', 'message': {'content': '菜单【待译片段结束】'}}]})
        with self.assertRaisesRegex(ValueError, '^INVALID_OUTPUT$'):
            backend.translate(['Menu'], threading.Event(), lambda *item: delivered.append(item))
        self.assertEqual([], delivered)

    def test_normal_response_publishes_on_first_attempt(self):
        result, delivered, prompts = self.run_outputs('Not now.', ['现在不行。'])
        self.assertEqual(['现在不行。'], result)
        self.assertEqual([(0, '现在不行。')], delivered)
        self.assertEqual(1, len(prompts))

    def test_literal_source_delimiter_can_be_preserved_or_translated(self):
        self.assertFalse(worker.prompt_boundary_mismatch('Quote 【待译片段结束】', '引用【待譯片段結束】'))
        self.assertFalse(worker.prompt_boundary_mismatch('【待譯片段開始】', '【待译片段开始】'))
        self.assertTrue(worker.prompt_boundary_mismatch('Quote 【待译片段结束】',
            '引用【待译片段结束】【待譯片段結束】'))
        self.assertTrue(worker.prompt_boundary_mismatch('Quote 【待译片段结束】', '【待译片段开始】'))

    def test_simplified_traditional_mixed_and_nested_leaks_are_rejected(self):
        for marker in ['【待译片段开始】', '【待譯片段開始】', '【待译片段結束】',
                       '【待譯片段结束】', '【【待译片段结束】']:
            with self.subTest(marker=marker):
                self.assertTrue(worker.prompt_boundary_mismatch('Original', '译文' + marker))

    def test_target_language_error_keeps_its_original_classification(self):
        backend = object.__new__(worker.HyMt)
        backend._http = lambda path, payload: ({'tokens': [1]} if path == '/tokenize' else
            {'choices': [{'finish_reason': 'stop', 'message': {'content': '中文'}}]})
        with self.assertRaisesRegex(ValueError, '^TARGET_LANGUAGE$'):
            backend.translate(['Original'], threading.Event(), target_language='ru')


if __name__ == '__main__':
    unittest.main()
