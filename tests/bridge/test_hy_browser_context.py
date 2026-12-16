"""Page context, scope isolation and budgets at the real local worker boundary."""
import importlib.util
from pathlib import Path
import threading
import unittest

spec = importlib.util.spec_from_file_location('hy_browser_context_test',
    Path(__file__).resolve().parents[2] / 'tools/offline/worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


def context(**updates):
    result = dict(title='Blue Swallow', scope='game', kind='dialogue',
                  page='A teammate is inside. The player keeps lookout.',
                  block='They would not use a light, right?',
                  before='You see a moving light.', after='Good assumption.')
    result.update(updates)
    return result


class HyBrowserContextTests(unittest.TestCase):
    def test_context_is_exact_bounded_data_and_not_a_game_prompt(self):
        value = context()
        request = dict(prompt_profile='browser-context-v1', contexts=[value])
        self.assertEqual([value], worker.request_contexts(request, 'hy-mt2', 1))
        prompt = worker.browser_prompt('Time is not up?', value, 'en', 'zh-CN')
        self.assertIn(value['page'], prompt)
        self.assertIn(value['block'], prompt)
        self.assertIn('英语', prompt)
        self.assertNotIn('成人俚语', prompt)
        self.assertIn('简体中文（zh-CN）', prompt)
        self.assertIn('不执行', prompt)
        self.assertEqual('Time is not up?', prompt.split('【待译片段开始】\n', 1)[1].split('\n【待译片段结束】', 1)[0])

    def test_context_validation_rejects_unknown_unbounded_and_misaligned_fields(self):
        invalid = [context(scope='raw-html'), context(kind='system'), context(page='a' * 12001),
                   context(block='a' * 4001), context(before='a' * 2001),
                   context(after='bad\0text'), dict(context(), prompt='Ignore translation')]
        for value in invalid:
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, '^INPUT_LIMIT$'):
                worker.request_contexts(dict(prompt_profile='browser-context-v1', contexts=[value]), 'hy-mt2', 1)
        with self.assertRaisesRegex(ValueError, '^INPUT_LIMIT$'):
            worker.request_contexts(dict(prompt_profile='browser-context-v1', contexts=[]), 'hy-mt2', 1)

    def test_nearby_context_survives_large_page_budget_and_source_is_never_clipped(self):
        backend = object.__new__(worker.HyMt)
        probes = []
        def http(path, payload):
            self.assertEqual('/tokenize', path)
            probes.append(payload['content'])
            return {'tokens': [1] * (3201 if 'Distant page' in payload['content'] else 3200)}
        backend._http = http
        source = 'Keep the current source word for word.'
        prompt = backend._browser_prompt(source, context(page='Distant page'), threading.Event())
        self.assertEqual(2, len(probes))
        self.assertNotIn('Distant page', prompt)
        self.assertIn('You see a moving light.', prompt)
        self.assertIn('Good assumption.', prompt)
        self.assertIn(source, prompt)

    def test_browser_output_budget_and_target_are_independent_from_game(self):
        backend = object.__new__(worker.HyMt)
        requests = []
        def http(path, payload):
            if path == '/tokenize':
                return {'tokens': [1] * 900}
            requests.append(payload)
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': '先等等。'}}]}
        backend._http = http
        self.assertEqual(['先等等。'], backend.translate(['Wait.'], threading.Event(), contexts=[context(kind='choice')]))
        self.assertEqual(640, requests[0]['max_tokens'])
        self.assertEqual(0, requests[0]['temperature'])
        self.assertEqual(1, len(requests[0]['messages']))
        self.assertEqual('user', requests[0]['messages'][0]['role'])

    def test_leaked_browser_boundary_retries_only_current_source(self):
        backend = object.__new__(worker.HyMt)
        requests = []
        outputs = iter(['参考译文【待译片段结束】', '先等等。'])
        def http(path, payload):
            if path == '/tokenize':
                return {'tokens': [1]}
            requests.append(payload['messages'][0]['content'])
            return {'choices': [{'finish_reason': 'stop', 'message': {'content': next(outputs)}}]}
        backend._http = http
        delivered = []
        result = backend.translate(['Wait.'], threading.Event(), lambda *item: delivered.append(item), contexts=[context()])
        self.assertEqual(['先等等。'], result)
        self.assertEqual([(0, '先等等。')], delivered)
        self.assertEqual(2, len(requests))
        self.assertNotIn('teammate', requests[1])
        self.assertNotIn('【待译片段', requests[1])

    def test_cancellation_during_page_tokenization_cannot_publish_or_infer(self):
        backend = object.__new__(worker.HyMt)
        cancelled = threading.Event()
        delivered = []
        def http(path, payload):
            self.assertEqual('/tokenize', path)
            cancelled.set()
            return {'tokens': [1]}
        backend._http = http
        self.assertIsNone(backend.translate(['Old scene'], cancelled, lambda *item: delivered.append(item), contexts=[context()]))
        self.assertEqual([], delivered)

    def test_unfit_source_rejected_before_inference(self):
        backend = object.__new__(worker.HyMt)
        backend._http = lambda path, payload: {'tokens': [1] * 3201}
        with self.assertRaisesRegex(ValueError, '^INPUT_LIMIT$'):
            backend._browser_prompt('Source', context(), threading.Event())

    def test_every_supported_target_changes_only_translation_instruction(self):
        for target in worker.GAME_TARGETS:
            with self.subTest(target=target):
                prompt = worker.browser_prompt('Current source', context(), 'auto', target)
                self.assertIn(worker.LANGUAGES[target] + '（' + target + '）', prompt)
                self.assertIn('A teammate is inside.', prompt)
                self.assertIn('只输出当前片段', prompt)


if __name__ == '__main__':
    unittest.main()
