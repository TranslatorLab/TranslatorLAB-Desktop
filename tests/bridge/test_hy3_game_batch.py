"""Exercise the numbered UI transport without a model or an external process."""
import importlib.util
from pathlib import Path
import threading
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location('game_batch_test',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class DynamicBatchTests(unittest.TestCase):
    def setUp(self):
        self.texts = ['Gate QX71', 'Ask ZXVA to wait', 'Mira']
        self.contexts = [dict(previous='At the station.', following='', related='', utterance='',
                              native_language='english', speaker='', terms='Mira = 米拉', kind=kind)
                         for kind in ('ui', 'menu', 'name')]
        self.result = '001|QX71号门\n002|让ZXVA等一会儿\n003|米拉'
        self.event = threading.Event()

    def run_batch(self):
        return worker.translate_game_batch(None, self.texts, self.contexts, 'en', 'zh-CN', self.event)

    def test_reject_invalid_chapters_before_inference(self):
        for texts,terms,error in [
                (['x']*100000,'','CHAPTER_LIMIT'),
                (['x'*(256*1024)],'','CHAPTER_LIMIT'),
                (['ok'],'a'*2049,'CHAPTER_LIMIT'),
                (['a\x00b'],'','CHAPTER_MARKERS'),
                (['a\u2028b'],'','CHAPTER_MARKERS'),
                (['a[V12]'],'','CHAPTER_MARKERS'),
                (['a'],'bad\nterms','CHAPTER_MARKERS')]:
            with self.subTest(error=error), patch.object(worker,'chapter_stream') as call:
                with self.assertRaisesRegex(ValueError,error):
                    worker.translate_chapter(None,texts,'zh-CN',terms,self.event,None)
                call.assert_not_called()
        self.assertIn('1000|x', worker.chapter_request(['x']*1000,'zh-CN'))
        self.assertIn('001|[V001]x', worker.chapter_request(['[V001]x'],'zh-CN'))

    def test_one_request_preserves_all_kinds_and_context(self):
        req = {'prompt_profile':'game-batch-v1', 'contexts':self.contexts}
        self.assertEqual(self.contexts, worker.request_contexts(req, 'hy-mt3', len(self.texts)))
        with patch.object(worker, 'chapter_stream', return_value=self.result) as call:
            self.assertEqual(['QX71号门', '让ZXVA等一会儿', '米拉'], self.run_batch())
            self.assertEqual(1,call.call_count)
            prompt = call.call_args.args[1]
            self.assertIn('Mira = 米拉',prompt)
            self.assertIn('At the station.',prompt)
            self.assertIn('001 界面；002 选项；003 姓名',prompt)
            self.assertTrue(prompt.endswith('001|Gate QX71\n002|Ask ZXVA to wait\n003|Mira'))

    def test_bad_response_retries_all_rows_without_mixing_generations(self):
        for damaged in [self.result.replace('002|','001|'), self.result.replace('ZXVA','ZXVB'),
                        self.result.replace('QX71',''), self.result.replace('003|米拉',''),
                        self.result.replace('米拉','{i}米拉'), ValueError('CHAPTER_ALIGNMENT')]:
            with self.subTest(damaged=damaged), patch.object(worker,'chapter_stream',
                    side_effect=[damaged, self.result.replace('号门','号入口')]) as call:
                self.assertEqual('QX71号入口',self.run_batch()[0])
                self.assertEqual(2,call.call_count)
                for invocation in call.call_args_list:
                    self.assertEqual(3, invocation.args[2])
                    self.assertTrue(invocation.args[1].endswith('001|Gate QX71\n002|Ask ZXVA to wait\n003|Mira'))

    def test_no_partial_output_after_failed_retry(self):
        with patch.object(worker, 'chapter_stream', return_value='001|QX71号门') as call:
            with self.assertRaisesRegex(ValueError,'INVALID_OUTPUT'):
                self.run_batch()
            self.assertEqual(2,call.call_count)

    def test_cancellation_skips_the_whole_request(self):
        self.event.set()
        with patch.object(worker, 'chapter_stream') as call:
            with self.assertRaises(worker.TranslationCancelled):
                self.run_batch()
            call.assert_not_called()

    def test_never_split_an_oversize_batch(self):
        with patch.object(worker, 'chapter_stream',side_effect=ValueError('CHAPTER_LIMIT')) as call:
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                self.run_batch()
            self.assertEqual(1,call.call_count)
