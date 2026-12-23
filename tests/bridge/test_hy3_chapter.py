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

    def test_language_tag_only_no_instructions_or_glossary(self):
        body = '001|Hello [V001]!\n002|Wait here.\n003|[V002]Good night.[V003]'
        self.assertEqual('简体中文：\n'+body,
                         worker.chapter_request(self.rows, 'zh-CN', 'injected instructions', [0,2]))
        with patch.object(worker, 'chapter_stream', side_effect=[body, self.good]) as stream:
            self.translate()
            self.assertEqual(2, stream.call_count)
            self.assertEqual(body, stream.call_args_list[1].args[1].split('\n',1)[1])

    def test_english_echo_is_not_a_chinese_translation(self):
        with patch.object(worker, 'chapter_stream', return_value='001|Wait for the signal.'):
            with self.assertRaises(ValueError):
                worker.translate_chapter(None, ['Wait for the signal.'], 'zh-CN', '', self.event, self.fail)

    @staticmethod
    def canonical(text):
        return worker.re.sub(r'ZXQ([0-9]{3,7})',r'[V\1]',text)

    def test_compact_marker_round_trip_does_not_alias_script_literals(self):
        for source,wire,answer,target in [
            ('Wait [V001]!', 'Wait ZXQ001!', '等等ZXQ001！', '等等[V001]！'),
            ('ZXQ123 [V001]','ZXQ123 [V001]','ZXQ123 [V001]好','ZXQ123 [V001]好'),
            ('Wait [V001]123','Wait [V001]123','等待[V001]123','等待[V001]123')]:
            with patch.object(worker, 'chapter_stream', return_value='001|'+answer) as stream:
                self.assertEqual([target],worker.translate_chapter(None,[source],'zh-CN','',self.event,None))
                self.assertTrue(stream.call_args.args[1].endswith('001|'+wire))

    def test_repair_uses_identical_full_source_and_order(self):
        swapped = self.good.replace('[V002]晚安。[V003]', '[V003]晚安。[V002]')
        for malformed in [swapped, self.good.replace('002|', '003|'), self.good.split('\n', 1)[1]]:
            with patch.object(worker, 'chapter_stream', side_effect=[malformed, self.good]) as stream:
                self.assertEqual(['你好[V001]！', '在这里等。', '[V002]晚安。[V003]'], self.translate())
                self.assertEqual(2, stream.call_count)
                self.assertEqual('→ zh-CN',stream.call_args_list[1].args[1].splitlines()[0])
                for i,call in enumerate(stream.call_args_list):
                    self.assertEqual(3, call.args[2])
                    self.assertEqual(['001|' + self.rows[0], '002|' + self.rows[1], '003|' + self.rows[2]],
                                     [self.canonical(t) if i == 0 else t for t in call.args[1].splitlines()[-3:]])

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
