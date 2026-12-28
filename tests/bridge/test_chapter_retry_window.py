"""Retry a complete numbered chapter without expanding it past the KV limit."""
import importlib.util
from pathlib import Path
import re
import threading
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location('retry_window_worker',
    Path(__file__).resolve().parents[2] / 'tools' / 'offline' / 'worker.py')
w = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w)


class Model:
    usage, device, slots, compact_slots = 'game', 'cpu', 1, True
    chapter_window = window_limit = 32768

    def __init__(self):
        self.prompts, self.sent = [], []
        self.event = threading.Event()
        self.expanded = self.short_retry = None
        self.cancel_expanded = False

    def _http(self, path, body):
        assert path == '/tokenize'
        text = body['content']
        size = len(re.findall('[A-Za-z]+|[0-9]{1,3}|[^ a-zA-Z0-9]', text))
        if isinstance(text, w.ChapterPrompt):
            self.prompts.append(text)
            if text.retry:
                if not text.short_slots and self.cancel_expanded:
                    self.event.set()
                size = (self.short_retry if text.short_slots else self.expanded) or size
        return {'tokens':range(size)}


class RetryWindowTests(unittest.TestCase):
    def run_job(self, model, size, grouped=False, first='missing', last=None):
        rows = ['[V%03d]Go[V%03d]' % (2*i+1, 2*i+2) for i in range(size)]
        known = [0, 8, 997] if grouped else []
        expected = [s if i in known else s.replace('Go','走吧') for i,s in enumerate(rows)]
        slots = w.ChapterSlots.create(rows)

        def send(backend, prompt, count, event, report, available, *args, **kwargs):
            model.sent.append(prompt)
            self.assertEqual(size, count)
            self.assertEqual(size, len(prompt.splitlines())-1)
            self.assertEqual(size, len(set(prompt.ids)))
            self.assertEqual(size, len(prompt.sources))
            self.assertGreater(available, 0)
            if not prompt.retry:
                if first == 'unsupported':
                    prompt.keep_short_slots = False  # grammar-specific HTTP 400
                    raise ValueError('CHAPTER_ALIGNMENT')
                if first == 'length':
                    raise w.ChapterTruncated(size-2)
            elif last == 'limit':
                raise ValueError('CHAPTER_LIMIT')
            values = ['#' if i in known else s for i,s in enumerate(expected)]
            if not prompt.retry:
                values[-2] = values[-2].replace('走吧','')
            raw = '\n'.join('%03d|%s' % (k,v) for k,v in zip(prompt.ids,values))
            if prompt.short_slots:
                raw = slots.encode(raw)
                if prompt.retry and last == 'bad_slots':
                    raw = raw.replace('◆','◇',1)
            return raw

        with patch.object(w,'chapter_http',side_effect=send):
            if grouped:
                job = dict(texts=rows,known=known)
                request = dict(id='retry',prompt_profile='game-rolling-v1',chapters=[job])
                group = w.GameGroup(model,'hy-mt3',request,model.event)
                try:
                    result = group._translate(0,job)
                finally:
                    self.assertEqual((0,0,0),(group.active,group.reserved,group.tokenizers))
                    self.assertFalse(group.waiters)
            else:
                result = w.translate_chapter(model,rows,'zh-CN','',model.event,None)
        self.assertEqual(expected,result)
        self.assertEqual([False,True],[p.retry for p in model.sent])
        return slots

    def test_only_one_retry_with_same_slots_context_and_numbered_grammar(self):
        for size,grouped in ((1412,False),(1103,True)):
            with self.subTest(size=size):
                model = Model()
                slots = self.run_job(model,size,grouped)
                self.assertEqual([True,False,True],[p.short_slots for p in model.prompts])
                first,expanded,retry = model.prompts
                self.assertIs(first,model.sent[0])
                self.assertIs(retry,model.sent[1])
                self.assertNotEqual(first.ids,retry.ids)
                self.assertEqual(expanded.ids,retry.ids)
                self.assertEqual(slots.encode(expanded),retry)
                self.assertEqual(slots.grammar(expanded.grammar),retry.grammar)
                self.assertEqual(expanded.sources,retry.sources)
                if grouped:
                    self.assertEqual(slots.encode(expanded.output_source),retry.output_source)
                    self.assertEqual(3,retry.sources.count('#'))

    def test_input_hard_limit_does_not_consume_second_decode_or_lose_length_estimate(self):
        for grouped in (False,True):
            model = Model()
            model.expanded = 66000
            self.run_job(model,1103,grouped,first='length')
            self.assertTrue(model.sent[1].short_slots)
            if not grouped:
                self.assertEqual(1101,model.sent[1].serial_limit[1])

    def test_no_third_decode_or_weaker_check_for_corrupt_short_slots(self):
        model = Model()
        with self.assertRaisesRegex(ValueError,'CHAPTER_ALIGNMENT'):
            self.run_job(model,1103,last='bad_slots')
        self.assertEqual(2,len(model.sent))

    def test_cancel_during_expanded_measurement_does_not_start_another_request(self):
        model = Model()
        model.cancel_expanded = True
        with self.assertRaises(w.TranslationCancelled):
            self.run_job(model,1103)
        self.assertEqual((2,1),(len(model.prompts),len(model.sent)))

    def test_two_overflows_keep_limit_and_unsupported_compact_grammar_stays_disabled(self):
        for first,measurements in (('missing',3),('unsupported',2)):
            model = Model()
            model.short_retry = 30000
            with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                self.run_job(model,1103,first=first)
            self.assertEqual((measurements,1),(len(model.prompts),len(model.sent)))

    def test_expanded_retry_still_preferred_when_it_fits_even_if_server_then_rejects(self):
        for last in (None,'limit'):
            model = Model()
            model.chapter_window = model.window_limit = 65536
            if last:
                with self.assertRaisesRegex(ValueError,'CHAPTER_LIMIT'):
                    self.run_job(model,1103,last=last)
            else:
                self.run_job(model,1103)
            self.assertEqual([True,False],[p.short_slots for p in model.sent])
            self.assertEqual(2,len(model.prompts))


if __name__ == '__main__':
    unittest.main()
