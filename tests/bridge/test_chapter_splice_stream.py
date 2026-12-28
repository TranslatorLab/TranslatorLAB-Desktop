"""Exercise complete-row checks through the same SSE reader used by HY."""
import importlib.util
import json
from pathlib import Path
import threading
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location(
    'chapter_splice_worker', Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class Reply:
    status = 200
    def __init__(self, parts):
        self.parts = parts
        self.consumed = 0

    def __iter__(self):
        for part in self.parts:
            self.consumed += 1
            packet = {'choices': [{'delta': {'content': part}}]}
            yield ('data: ' + json.dumps(packet) + '\n').encode()
        yield b'data: {"choices":[{"finish_reason":"stop"}]}\n'


class ChapterSpliceTests(unittest.TestCase):
    bad = '拿到地图了吗？——当然！——不可能！——好吧。'

    def setUp(self):
        self.prompts = []
        self.replies = []
        self.closed = []
        self.progress = []

    def run_chapter(self, rows, outputs, known=None, target='zh-CN'):
        def stream(backend,prompt,count,event,report):
            self.prompts.append(prompt)
            ids = prompt.ids or list(range(1,count+1))
            parts = outputs(prompt,ids)
            reply = Reply(parts)
            self.replies.append(reply)
            with patch.object(worker.http.client, 'HTTPConnection') as connection:
                wire = connection.return_value
                wire.getresponse.return_value = reply
                self.closed.append(wire.close)
                return worker.chapter_http(backend,prompt,count,event,report,65536,scope=Mock())
        backend = Mock(url='http://127.0.0.1:32100',key='test',compact_slots=True)
        return worker.translate_chapter(backend,rows,target,'',threading.Event(),
                                        self.progress.append,stream,known)

    def test_early_rejection_then_full_retry_preserves_context_and_masks(self):
        rows = ['Cached sentence.', 'Did you get the map, [V001]?', 'Go home.'] + [
            'You have found the key to room %d.' % n for n in range(10)]
        expected = [rows[0], '拿到地图了吗，[V001]？', '回家吧。'] + [
            '你找到了%d号房间的钥匙。' % n for n in range(10)]
        def outputs(prompt,ids):
            self.assertEqual(len(rows),len(ids))
            self.assertIn('Cached sentence.',prompt)
            if not prompt.retry:
                self.assertTrue(prompt.short_slots)
                return ['%03d|#\n%03d|◆%s' % (ids[0],ids[1],self.bad[:-1]),'。\n','ignored']
            self.assertFalse(prompt.short_slots)
            return ['\n'.join('%03d|%s'%(key,v) for key,v in zip(ids,['#']+expected[1:]))]
        self.assertEqual(expected,self.run_chapter(rows,outputs,[0]))
        self.assertEqual([False,True],[p.retry for p in self.prompts])
        self.assertNotEqual(self.prompts[0].ids,self.prompts[1].ids)
        self.assertEqual([2,1],[r.consumed for r in self.replies])
        self.assertTrue(all(c.call_count == 1 for c in self.closed))
        self.assertEqual(self.progress,sorted(set(self.progress)))
        self.assertLess(max(self.progress),len(rows))

    def test_repeated_output_retries_on_fifth_distinct_row_before_reading_tail(self):
        rows = ['You have found the key to room %d.' % n for n in range(12)]
        expected = ['你找到了%d号房间的钥匙。' % n for n in range(12)]
        def outputs(prompt,ids):
            if prompt.retry:
                return ['\n'.join('%03d|%s'%(key,v) for key,v in zip(ids,expected))]
            return ['%03d|我们应该走了。\n'%key for key in ids]
        self.assertEqual(expected,self.run_chapter(rows,outputs))
        self.assertEqual([5,1],[r.consumed for r in self.replies])
        self.assertTrue(all(c.call_count == 1 for c in self.closed))
        self.assertEqual([False,True],[p.retry for p in self.prompts])

    def test_alternating_collapse_with_cached_context_rejects_both_attempts(self):
        rows = ['The traveler has taken path number %d.' % n for n in range(18)]
        def outputs(prompt,ids):
            return ['%03d|%s\n'%(key,'#' if n in (0,3,6) else ('我应该离开了。' if n%2 else '请不要再来了。'))
                    for n,key in enumerate(ids)]
        with self.assertRaises(worker.ChapterRejection) as caught:
            self.run_chapter(rows,outputs,[0,3,6])
        self.assertEqual('CHAPTER_REPEAT',caught.exception.reason)
        self.assertEqual([12,18],[r.consumed for r in self.replies])

    def test_same_prompts_short_cries_and_four_distinct_sources_are_allowed(self):
        rows = ['You entered the room from gate %d.' % (n%4) for n in range(12)]
        rows += ['Heard the door open again at level %d.' % n for n in range(7)]
        values = ['你走进了房间。']*12+['呀！']*7
        self.assertEqual(values,self.run_chapter(rows,lambda p,k:[
            '%03d|%s\n'%(key,v) for key,v in zip(k,values)]))
        self.assertEqual(1,len(self.replies))

    def test_two_failed_attempts_never_accept_the_prefix(self):
        rows = ['Go home.', 'Did you get the map?', 'Wait for me.']
        with self.assertRaises(worker.ChapterRejection) as caught:
            self.run_chapter(rows,lambda p,k:['001|回家吧。\n002|'+self.bad+'\n','003|等我。'],target='zh-TW')
        self.assertEqual('CHAPTER_REPEAT',worker.worker_error_code(caught.exception,True,True))
        self.assertEqual([False,True],[p.retry for p in self.prompts])
        self.assertEqual(1,self.replies[0].consumed)

    def test_source_dashes_and_single_replies_are_preserved(self):
        rows = ['One -- two -- three!', 'Did you get the map?', 'One — two — three!']
        values = [self.bad, '拿到地图了吗？——我想想！——有了！',self.bad]
        self.assertEqual(values,self.run_chapter(rows,lambda p,k:[
            '%03d|%s\n'%(key,v) for key,v in zip(k,values)]))
        self.assertEqual(1,len(self.prompts))
        self.assertEqual(3,self.replies[0].consumed)

    def test_unterminated_final_row_still_checked(self):
        out=self.run_chapter(['Did you get the map?'],lambda p,k:[
            '001|'+('拿到地图了吗？' if p.retry else self.bad)])
        self.assertEqual(['拿到地图了吗？'],out)
        self.assertEqual([False,True],[p.retry for p in self.prompts])

    def test_other_targets_do_not_run_chinese_guard(self):
        with patch.object(worker,'spliced_dialogue',side_effect=AssertionError):
            self.assertEqual(['Avez-vous la carte ?', 'Rentrez vite.'],self.run_chapter(
                ['Did you get the map?', 'Come home soon.'],
                lambda p,k:['001|Avez-vous la carte ?\n002|Rentrez vite.'],target='fr'))


if __name__ == '__main__':
    unittest.main()
