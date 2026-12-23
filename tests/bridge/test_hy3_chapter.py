"""Chapter numbering, alignment, placeholder order and whole-request retry."""
import importlib.util
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('story_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class ChapterTransportTests(unittest.TestCase):
    def setUp(self):
        self.rows = ['Hello [V001]!', 'Wait here.', '[V002]Good night.[V003]']
        self.good = '001|你好[V001]！\n002|在这里等。\n003|[V002]晚安。[V003]'
        self.event = threading.Event()

    def translate(self):
        return worker.translate_chapter(None, self.rows, 'zh-CN', '', self.event, lambda n: None)

    def test_repair_uses_identical_full_source_and_order(self):
        swapped = self.good.replace('[V002]晚安。[V003]', '[V003]晚安。[V002]')
        for malformed in [swapped, self.good.replace('002|', '003|'), self.good.split('\n', 1)[1]]:
            with patch.object(worker, 'chapter_stream', side_effect=[malformed, self.good]) as stream:
                self.assertEqual(['你好[V001]！', '在这里等。', '[V002]晚安。[V003]'], self.translate())
                self.assertEqual(2, stream.call_count)
                for call in stream.call_args_list:
                    self.assertEqual(3, call.args[2])
                    self.assertEqual(['001|' + self.rows[0], '002|' + self.rows[1], '003|' + self.rows[2]],
                                     call.args[1].splitlines()[-3:])

    def test_two_invalid_generations_never_return_partial_text(self):
        for result, code in [(self.good[:-6], 'CHAPTER_MARKERS'), ('001|你好[V001]！', 'CHAPTER_ALIGNMENT')]:
            with patch.object(worker, 'chapter_stream', return_value=result) as stream:
                with self.assertRaisesRegex(ValueError, code):
                    self.translate()
                self.assertEqual(2, stream.call_count)

    def test_context_overflow_does_not_start_another_window_or_slice_input(self):
        backend = Mock()
        backend._http.return_value = {'tokens': range(40000)}
        with self.assertRaisesRegex(ValueError, 'CHAPTER_LIMIT'):
            worker.translate_chapter(backend, self.rows, 'zh-CN', '', self.event, self.fail)
        backend._http.assert_called_once()
        backend._start.assert_not_called()

    def test_cancelled_before_prompt(self):
        self.event.set()
        with patch.object(worker, 'chapter_stream') as stream:
            with self.assertRaises(worker.TranslationCancelled):
                self.translate()
            stream.assert_not_called()
